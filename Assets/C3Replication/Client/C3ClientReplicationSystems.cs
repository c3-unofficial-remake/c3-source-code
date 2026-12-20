// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using C3World;

namespace C3Replication
{
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(C3ClientContentStreamingSystem))]
    public partial class C3ClientReplicationReceiveSystem : SystemBase
    {
        private const ushort PresentationDelayTicks = 4;
        private static readonly ProfilerMarker MaterializeSnapshotMarker = new(
            "C3.ClientReplication.MaterializeSnapshot");
        private static readonly ProfilerMarker OrderInboundMarker = new(
            "C3.ClientReplication.OrderInbound");
        private static readonly ProfilerMarker ProcessInboundMarker = new(
            "C3.ClientReplication.ProcessInbound");
        private static readonly ProfilerMarker[] DecodeMarkers = DecodeMarkersByKind();
        private static readonly ProfilerMarker ApplyPendingMarker = new(
            "C3.ClientReplication.ApplyPending");

        private readonly Dictionary<ulong, Entity> entitiesById = new();
        private readonly List<C3ReplicaStateRecord> pendingSnapshotRecords =
            new();
        private readonly HashSet<ulong> pendingSnapshotEntityIds = new();
        private readonly Queue<C3TimedReplicaStateRecord> pendingStateRecords =
            new();
        private readonly Dictionary<ulong, (ulong First, Queue<ulong>? Later)> pendingSpawnTicks = new();
        private readonly Dictionary<ulong, ulong> materializedSpawnTicks = new();
        // Movement keys of walkers whose spawn is still ahead on the view
        // timeline.
        private readonly List<PendingMovementKey> pendingMovementKeys = new();
        // The last combat record received for each entity, whole: a change
        // carries only the groups that changed.
        private readonly Dictionary<ulong, C3ReplicatedCombatState> receivedCombat = new();
        private readonly List<float2> movementPath = new();
        private readonly C3ReplicaRecovery recovery = new();
        private readonly List<ulong> resyncRequest = new();
        private int pendingSnapshotMaterializationIndex;
        private EntityQuery inboundPackets;
        private EntityQuery localPlayers;
        private Entity eventTrackEntity;
        private Entity clockEntity;
        private Entity replicationStateEntity;
        private Entity resourceStateEntity;
        private C3ClientReplicaStateApplier? stateApplier;
        private Entity replicationConnection;

        private C3ClientReplicaStateApplier StateApplier => stateApplier ??
            throw new InvalidOperationException(
                "The client replica state applier is not initialized.");

        internal bool IsReady { get; private set; }
        // A seek's snapshot is in, but the replicas from before it are not
        // yet dropped or redrawn (C3ClientReplicaStateApplier.Settle).
        internal bool Settling => stateApplier?.Settling == true;
        internal event Action<C3SideControl>? SideControlled;
        internal event Action? TimelineRestarted;
        internal event Action<Entity>? ReplicaRespawningInPlace;
        internal string? ProtocolFailure { get; private set; }

        // Production recovers from an invalid record that touches a single
        // replica (C3ReplicaRecovery); development builds and tests stop on
        // any, so a bug surfaces.
        internal bool RelaxedRecords { get; set; } = C3Runtime.C3Build.Kind == C3Runtime.C3BuildKind.Production;

        // False for a replay or delayed stream, which has no server to ask.
        internal bool CanRequestResync
        {
            get => recovery.CanAsk;
            set => recovery.CanAsk = value;
        }

        internal C3ReplicaRecovery Recovery => recovery;

        // Set by the fog's presentation while it draws fog
        // (C3ClientReplicaStateApplier.KeepsBuildingsOutOfInterest).
        public bool KeepsBuildingsOutOfInterest
        {
            get => StateApplier.KeepsBuildingsOutOfInterest;
            set => StateApplier.KeepsBuildingsOutOfInterest = value;
        }

        internal bool TryGetEntity(ulong id, out Entity entity) =>
            entitiesById.TryGetValue(id, out entity);

        protected override void OnCreate()
        {
            localPlayers = GetEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
            inboundPackets = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3InboundNetworkPacket, C3NetworkByte>()
                .Build(this);
            eventTrackEntity = EntityManager.CreateEntity(
                typeof(C3ClientEventTrackState));
            EntityManager.SetComponentData(eventTrackEntity, default(
                C3ClientEventTrackState));
            EntityManager.AddBuffer<C3ReplicatedEvent>(eventTrackEntity);
            EntityManager.AddBuffer<C3VisualEvent>(eventTrackEntity);
            EntityManager.SetName(eventTrackEntity, "C3 Client Event Track");

            clockEntity = EntityManager.CreateEntity(typeof(C3ReplicaClock));
            EntityManager.SetComponentData(clockEntity, new C3ReplicaClock
            {
                PresentationDelayTicks = PresentationDelayTicks
            });
            EntityManager.SetName(clockEntity, "C3 Replica Clock");

            replicationStateEntity = EntityManager.CreateEntity(
                typeof(C3ClientReplicationState));
            EntityManager.SetComponentData(
                replicationStateEntity,
                new C3ClientReplicationState
                {
                    Phase = C3ClientReplicationPhase.AwaitingEntitySnapshot
                });
            EntityManager.SetName(
                replicationStateEntity,
                "C3 Client Replication State");

            stateApplier = new C3ClientReplicaStateApplier(
                World,
                EntityManager,
                entitiesById);
            RequireForUpdate<C3ReplicaBootstrapReady>();
        }

        protected override void OnDestroy()
        {
            entitiesById.Clear();
            pendingSnapshotRecords.Clear();
            pendingSnapshotEntityIds.Clear();
            pendingStateRecords.Clear();
            pendingSpawnTicks.Clear();
            pendingMovementKeys.Clear();
            receivedCombat.Clear();
            ForgetDatagrams();
            stateApplier?.Dispose();
            batchedKeys.Dispose();
            batchedPath.Dispose();
            pendingSnapshotMaterializationIndex = 0;
            IsReady = false;
        }

        // Main-thread time per frame for the initial snapshot; a loading
        // screen raises it to its loading budget.
        internal double SnapshotMilliseconds { get; set; } = 2d;

        protected override void OnUpdate()
        {
            if (ProtocolFailure != null) return;
            RefreshLocalResources();
            try
            {
                using (MaterializeSnapshotMarker.Auto())
                {
                    MaterializePendingSnapshotRecords(SnapshotMilliseconds);
                }
                ResolvePendingMovementKeys();
            }
            catch (C3WireFormatException exception)
            {
                RejectPacket("deferred replication", exception, replicationConnection);
                return;
            }
            if (!inboundPackets.IsEmpty)
            {
                NativeArray<C3OrderedNetworkPacket> packets;
                using (OrderInboundMarker.Auto())
                {
                    packets = C3NetworkPacketOrdering.Inbound(
                        inboundPackets,
                        Allocator.Temp);
                }
                using var packetLifetime = packets;
                using (ProcessInboundMarker.Auto())
                {
                    foreach (C3OrderedNetworkPacket queuedPacket in packets)
                    {
                        Entity packet = queuedPacket.Entity;
                        C3InboundNetworkPacket envelope = EntityManager
                            .GetComponentData<C3InboundNetworkPacket>(packet);
                        C3WireReader reader = new(
                            EntityManager.GetBuffer<C3NetworkByte>(packet));
                        replicationConnection = envelope.SourceConnection;
                        using var decodeScope = DecodeMarkers[(int)envelope.Kind].Auto();
                        try
                        {
                            switch (envelope.Kind)
                            {
                                case C3NetworkPacketKind.SideControlled:
                                    SideControlled?.Invoke(C3SideControlCodec.ReadReply(ref reader));
                                    break;
                                case C3NetworkPacketKind.EntitySnapshotBegin:
                                    ApplySnapshotBegin(ref reader);
                                    break;
                                case C3NetworkPacketKind.EntitySnapshotBatch:
                                    ApplySnapshotBatch(ref reader);
                                    break;
                                case C3NetworkPacketKind.EntitySnapshotEnd:
                                    ApplySnapshotEnd(ref reader);
                                    break;
                                case C3NetworkPacketKind.ReplicationFrame:
                                    ApplyReplicationFrame(ref reader);
                                    break;
                                case C3NetworkPacketKind.MovementFrame:
                                    ApplyMovementFrame(ref reader);
                                    break;
                                case C3NetworkPacketKind.StateDatagram:
                                    ApplyStateDatagram(ref reader);
                                    break;
                                case C3NetworkPacketKind.EventBatch:
                                    ApplyEventBatch(ref reader);
                                    break;
                                case C3NetworkPacketKind.SquadCommandResult:
                                    ApplySquadResult(ref reader);
                                    break;
                                case C3NetworkPacketKind.EconomyCommandResult:
                                    ApplyEconomyResult(ref reader);
                                    break;
                                case C3NetworkPacketKind.CommandRejected:
                                    ApplyCommandRejected(ref reader);
                                    break;
                                case C3NetworkPacketKind.Notification:
                                    ApplyNotification(ref reader);
                                    break;
                                case C3NetworkPacketKind.FogRevealed:
                                    ApplyFogRevealed(ref reader);
                                    break;
                                case C3NetworkPacketKind.MarketRates:
                                    ApplyMarketRates(ref reader);
                                    break;
                                case C3NetworkPacketKind.Diplomacy:
                                    ApplyDiplomacy(ref reader);
                                    break;
                                case C3NetworkPacketKind.EconomyState:
                                    ApplyEconomyState(EntityManager.GetBuffer<C3NetworkByte>(packet));
                                    break;
                                case C3NetworkPacketKind.StatisticsState:
                                    ApplyStatistics(ref reader);
                                    break;
                                case C3NetworkPacketKind.PlayerScores:
                                    ApplyPlayerScores(ref reader);
                                    break;
                                case C3NetworkPacketKind.ResourceState:
                                    ApplyResourceState(EntityManager.GetBuffer<
                                        C3NetworkByte>(packet));
                                    break;
                                default:
                                    throw new ArgumentOutOfRangeException();
                            }
                        }
                        catch (C3WireFormatException exception) when (envelope.Kind == C3NetworkPacketKind.EventBatch)
                        {
                            // Events only present the match: a batch that
                            // does not decode is lost, the connection is not.
                            UnityEngine.Debug.LogError($"C3 drops an invalid EventBatch packet: {exception.Message}");
                        }
                        catch (C3WireFormatException exception)
                        {
                            RejectPacket(envelope.Kind.ToString(), exception, envelope.SourceConnection);
                            return;
                        }
                    }
                }
            }

            ReleaseWaitingRecords();
            SendAck();
            RequestResyncs();
        }

        private void RequestResyncs()
        {
            if (recovery.TakeRequest(World.Time.ElapsedTime, resyncRequest))
                C3ReplicaResync.Send(EntityManager, resyncRequest);
        }

        // A record that touches one replica and cannot apply: strict, it
        // ends the session; relaxed, it is dropped and the replica resyncs.
        private void DropRecord(ulong entityId, C3ReplicaTracks tracks, string reason)
        {
            if (!RelaxedRecords) throw new C3WireFormatException(reason);
            bool recovers = recovery.Fail(entityId, tracks, reason, World.Time.ElapsedTime, out string? warn);
            if (warn != null) UnityEngine.Debug.LogWarning(warn);
            if (!recovers)
                throw new C3WireFormatException($"Replicas keep failing after every entity was resynced: {reason}");
        }

        private static ProfilerMarker[] DecodeMarkersByKind()
        {
            var markers = new ProfilerMarker[256];
            for (int kind = 0; kind < markers.Length; kind++)
                markers[kind] = new ProfilerMarker("C3.ClientReplication.Decode." + (C3NetworkPacketKind)kind);
            return markers;
        }

        // Every record due at the view tick is applied this frame. A time
        // budget here hid the cost of a battle and let replicas fall behind.
        internal void ApplyPendingStateRecords(double viewTick)
        {
            if (ProtocolFailure != null) return;
            using var profile = ApplyPendingMarker.Auto();
            bool editing = SystemAPI.TryGetSingleton(out C3MatchTime time) && time.IsEditing != 0;
            try
            {
                while (true)
                {
                    C3TimedReplicaStateRecord timed;
                    if (TryTakeDatagramRecord(viewTick, out timed))
                    {
                        // Its entity may have gone meanwhile.
                        if (!TryGetReplicaEntity(timed.Record.EntityId, out _)) continue;
                    }
                    else if (pendingStateRecords.Count != 0 && pendingStateRecords.Peek().Tick <= viewTick)
                    {
                        timed = pendingStateRecords.Dequeue();
                    }
                    else
                    {
                        break;
                    }

                    C3ReplicaStateRecord record = timed.Record;
                    if (record.Kind == C3ReplicaStateRecordKind.CombatState)
                    {
                        StateApplier.QueueCombatState(record);
                        continue;
                    }

                    if (record.Kind == C3ReplicaStateRecordKind.UnitActivity && StateApplier.TryQueueActivity(record))
                        continue;

                    StateApplier.FlushBatches(this);
                    if (editing && record.Kind == C3ReplicaStateRecordKind.Despawn &&
                        pendingStateRecords.TryPeek(out C3TimedReplicaStateRecord next) && next.Tick == timed.Tick &&
                        StateApplier.RetainMovingBalloon(record, next.Record) is var retained && retained != Entity.Null)
                    {
                        ReplicaRespawningInPlace?.Invoke(retained);
                        continue;
                    }
                    StateApplier.ApplyStateRecord(record, timed.Tick);
                    if (record.Kind == C3ReplicaStateRecordKind.Spawn)
                    {
                        if (pendingSpawnTicks[record.EntityId].Later is { Count: > 0 } later)
                            pendingSpawnTicks[record.EntityId] = (later.Dequeue(), later);
                        else
                            pendingSpawnTicks.Remove(record.EntityId);
                        if (pendingMovementKeys.Count != 0)
                            materializedSpawnTicks[record.EntityId] = timed.Tick;
                    }
                }

                StateApplier.FlushBatches(this);
                // Apply keys in arrival order as soon as queued spawns exist,
                // before settling or sampling the seek target.
                ResolvePendingMovementKeys();
                // The first records after a seek's snapshot bring the target.
                if (StateApplier.Settling) StateApplier.Settle();
                StateApplier.ClaimDeposits();
            }
            catch (C3WireFormatException exception)
            {
                RejectPacket("deferred replication", exception, replicationConnection);
            }
            finally
            {
                materializedSpawnTicks.Clear();
            }
        }

        internal bool TryGetReplicaEntity(ulong entityId, out Entity entity) =>
            entitiesById.TryGetValue(entityId, out entity) &&
            EntityManager.Exists(entity);

        private Entity squadResults;

        private void ApplySquadResult(ref C3WireReader reader)
        {
            ulong requestId = reader.ReadVarUInt64();
            ulong officer = reader.ReadVarUInt64();
            byte result = reader.ReadByte();
            ulong squad = reader.ReadVarUInt64();
            uint count = reader.ReadVarUInt32();
            if (count > reader.RemainingBytes) throw new C3WireFormatException("Invalid squad member count.");
            var members = new List<Entity>((int)count);
            for (uint index = 0; index < count; index++)
                if (TryGetReplicaEntity(reader.ReadVarUInt64(), out Entity member)) members.Add(member);
            reader.EnsureComplete();
            bool disband = (C3SquadCreationResult)result is C3SquadCreationResult.Disbanded or
                C3SquadCreationResult.NotDisbanded;
            if (requestId == 0 || officer == 0 && !disband || !C3Enums.IsDefined((C3SquadCreationResult)result))
                throw new C3WireFormatException("Invalid squad command result.");
            if (squadResults == Entity.Null || !EntityManager.Exists(squadResults))
            {
                squadResults = EntityManager.CreateEntity();
                EntityManager.AddBuffer<C3SquadCommandResult>(squadResults);
            }
            var results = EntityManager.GetBuffer<C3SquadCommandResult>(squadResults);
            if (results.Length == 128) results.RemoveAt(0);
            results.Add(new C3SquadCommandResult
                { RequestId = requestId, OfficerId = officer, Result = (C3SquadCreationResult)result });
            World.GetExistingSystemManaged<C3CommandPredictionSystem>()?
                .SquadAnswered(requestId, (C3SquadCreationResult)result, squad, members);
            SquadResultReceived?.Invoke((C3SquadCreationResult)result);
        }

        // The server's answer to this client's own squad command.
        public event Action<C3SquadCreationResult>? SquadResultReceived;

        private Entity economyResults;

        private void ApplyEconomyResult(ref C3WireReader reader)
        {
            C3EconomyCommandResult result = C3EconomyReplies.Read(ref reader);
            if (economyResults == Entity.Null || !EntityManager.Exists(economyResults))
            {
                economyResults = EntityManager.CreateEntity();
                EntityManager.AddBuffer<C3EconomyCommandResult>(economyResults);
            }
            var results = EntityManager.GetBuffer<C3EconomyCommandResult>(economyResults);
            // Results are consumed by presentation. Bound retained history for a
            // headless client that deliberately has no presenter.
            if (results.Length == 128) results.RemoveAt(0);
            results.Add(result);
            World.GetExistingSystemManaged<C3CommandPredictionSystem>()?.Settle(result);
        }

        private Entity commandRejections;
        private Entity notifications;

        private void ApplyNotification(ref C3WireReader reader)
        {
            C3NotificationMessage message = C3NotificationCodec.Unmarshal(ref reader, C3WorldCatalogAccess.Get(EntityManager));
            if (notifications == Entity.Null || !EntityManager.Exists(notifications))
            {
                notifications = EntityManager.CreateEntity();
                EntityManager.AddBuffer<C3Notification>(notifications);
                EntityManager.SetName(notifications, "C3 Notifications");
            }

            var received = EntityManager.GetBuffer<C3Notification>(notifications);
            C3MatchCatalog match = C3WorldCatalogAccess.Get(EntityManager).Match;
            // Bounded like economy results for a client without a presenter.
            if (received.Length == 128) received.RemoveAt(0);
            received.Add(new C3Notification
            {
                Tick = message.Tick,
                Message = message.Message,
                Subject = message.Subject,
                Object = match.IndexOrNone(message.Object),
                Research = match.ResearchIndexOrNone(message.Research),
                OtherObject = match.IndexOrNone(message.OtherObject),
                PlayerSlot = message.PlayerSlot,
                Resource = message.Resource,
                Amount = message.Amount,
                Position = message.Position,
                HasPlace = message.HasPlace,
                EntityId = message.EntityId
            });
        }

        private void ApplyFogRevealed(ref C3WireReader reader)
        {
            bool revealed = reader.ReadBoolean();
            reader.EnsureComplete();
            if (!revealed)
            {
                using var query = EntityManager.CreateEntityQuery(typeof(C3ClientFogRevealed));
                EntityManager.DestroyEntity(query);
            }
            else if (!SystemAPI.HasSingleton<C3ClientFogRevealed>())
            {
                EntityManager.SetName(EntityManager.CreateEntity(typeof(C3ClientFogRevealed)), "C3 Fog Revealed");
            }
        }

        // The replica's masks are the authority's: the one place a client
        // learns who is hostile to whom.
        private void ApplyDiplomacy(ref C3WireReader reader)
        {
            C3DiplomacyState state = C3DiplomacyState.Unmarshal(ref reader);
            reader.EnsureComplete();
            using EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadWrite<C3DiplomacyMask>());
            Entity entity;
            if (query.IsEmpty)
            {
                entity = EntityManager.CreateEntity();
                EntityManager.AddBuffer<C3DiplomacyMask>(entity);
                EntityManager.SetName(entity, "C3 Diplomacy");
            }
            else entity = query.GetSingletonEntity();
            state.ApplyTo(EntityManager.GetBuffer<C3DiplomacyMask>(entity));
        }

        private void ApplyMarketRates(ref C3WireReader reader)
        {
            C3MarketRatesState state = C3MarketRatesState.Unmarshal(ref reader);
            reader.EnsureComplete();
            C3MarketRates rates = state.Value();
            ulong tick = state.Tick;
            if (!SystemAPI.TryGetSingletonEntity<C3MarketRates>(out Entity entity))
            {
                entity = EntityManager.CreateEntity(typeof(C3MarketRates), typeof(C3MarketReplicaState));
                EntityManager.SetName(entity, "C3 Market Rates");
            }

            EntityManager.SetComponentData(entity, rates);
            EntityManager.SetComponentData(entity, new C3MarketReplicaState { ServerTick = tick });
        }

        // A notice a followed replay player was sent, down the path it took live.
        public void ReceiveRecorded(C3RecordedPlayerNotice notice)
        {
            C3WireReader reader = new(notice.Payload.Span);
            try
            {
                switch (notice.Kind)
                {
                    case C3PlayerNoticeKind.Notification: ApplyNotification(ref reader); break;
                    case C3PlayerNoticeKind.CommandRejected: ApplyCommandRejected(ref reader); break;
                    case C3PlayerNoticeKind.EconomyResult: ApplyEconomyResult(ref reader); break;
                }
            }
            catch (C3WireFormatException)
            {
                // A notice this build cannot read is not shown.
            }
        }

        private void ApplyCommandRejected(ref C3WireReader reader)
        {
            C3CommandRejected rejected = C3CommandRejectedCodec.Unmarshal(ref reader);
            if (commandRejections == Entity.Null || !EntityManager.Exists(commandRejections))
            {
                commandRejections = EntityManager.CreateEntity();
                EntityManager.AddBuffer<C3CommandRejection>(commandRejections);
            }

            var rejections = EntityManager.GetBuffer<C3CommandRejection>(commandRejections);
            // Bounded like economy results for a client without a presenter.
            if (rejections.Length == 128) rejections.RemoveAt(0);
            rejections.Add(new C3CommandRejection
            {
                RequestId = rejected.RequestId,
                Reason = rejected.Reason,
                RejectedCount = rejected.RejectedCount
            });
            World.GetExistingSystemManaged<C3CommandPredictionSystem>()?
                .SquadRejected(rejected.RequestId, rejected.Reason, rejected.RejectedCount);
        }

        // Statistics this viewer may see; a perspective switch or seek drops them.
        public C3MatchStatistics? Statistics { get; private set; }
        // A player's statistics arrived.
        public event Action? StatisticsChanged;

        public static C3MatchStatistics? StatisticsOf(EntityManager entityManager) =>
            entityManager.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()?.Statistics;

        private readonly C3StatisticsChunks statisticsChunks = new();

        private void ApplyStatistics(ref C3WireReader reader)
        {
            if (!statisticsChunks.Accept(reader.ReadSpan(reader.RemainingBytes), out ReadOnlySpan<byte> payload)) return;
            C3MatchStatistics state = Statistics ??= new C3MatchStatistics();
            uint slot = C3StatisticsCodec.Slot(payload);
            state.Players.TryGetValue(slot, out var previous);
            var decoded = new C3WireReader(payload);
            var next = C3StatisticsCodec.Unmarshal(ref decoded, C3WorldCatalogAccess.Get(EntityManager), previous);
            state.Players[next.Slot] = next.Statistics;
            state.TicksPerSecond = next.TicksPerSecond;
            state.Revision = checked(state.Revision + 1);
            StatisticsChanged?.Invoke();
        }

        internal void ForgetStatistics()
        {
            Statistics = null;
            statisticsChunks.Clear();
            // A perspective switch also retires queued statistics from the
            // previous perspective before restoring its filtered baseline.
            using var packets = inboundPackets.ToEntityArray(Allocator.Temp);
            foreach (Entity packet in packets)
                if (EntityManager.GetComponentData<C3InboundNetworkPacket>(packet).Kind == C3NetworkPacketKind.StatisticsState)
                    EntityManager.DestroyEntity(packet);
        }

        // The latest public scores; a replay seek drops them until the feed sends them again.
        public C3PlayerScores? PlayerScores { get; private set; }

        // The local player's own economy, absent until the server first sends it.
        private readonly Dictionary<uint, C3LocalEconomyState> economies = new();
        // Each owner's last decoded state, the baseline of its next update.
        private readonly Dictionary<uint, C3LocalEconomyState> economyBaselines = new();
        private readonly Dictionary<uint, C3LocalPlayerResourceState> inspectionResources = new();
        public C3LocalEconomyState? LocalEconomy
        {
            get => localPlayers.TryGetSingleton(out C3LocalPlayer local) ? Economy(local.PrimarySlot.Value) : null;
            internal set { if (value != null) ApplyEconomy(value); }
        }

        public C3LocalEconomyState? Economy(uint slot) =>
            economies.TryGetValue(slot, out C3LocalEconomyState state) && state.Visible ? state : null;

        public static C3LocalEconomyState? EconomyOf(EntityManager entities, uint slot) =>
            entities.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()?.Economy(slot);

        public static C3PlayerScores? PlayerScoresOf(EntityManager entityManager) =>
            entityManager.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()?.PlayerScores;

        public static C3LocalEconomyState? LocalEconomyOf(EntityManager entityManager) =>
            entityManager.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()?.LocalEconomy;

        private void ApplyPlayerScores(ref C3WireReader reader)
        {
            C3PlayerScores next = C3PlayerScoresState.Read(ref reader);
            if (PlayerScores == null || next.Tick >= PlayerScores.Tick)
                PlayerScores = next;
        }

        // An update carries the parts that changed; the rest come from the
        // state held before it.
        private void ApplyEconomyState(DynamicBuffer<C3NetworkByte> payload)
        {
            C3WireReader reader = new(payload);
            C3EconomyState state = C3EconomyState.Unmarshal(ref reader);
            reader.EnsureComplete();
            economyBaselines.TryGetValue(state.Slot, out C3LocalEconomyState? held);
            var next = C3EconomyStateCodec.Apply(state, C3WorldCatalogAccess.Get(EntityManager), held);
            if (next.Visible) economyBaselines[state.Slot] = next;
            else economyBaselines.Remove(state.Slot);
            ApplyEconomy(next);
        }

        internal void ApplyEconomy(C3LocalEconomyState next)
        {
            uint owner = next.Player.PlayerSlot;
            if (economies.TryGetValue(owner, out var current) && next.Tick < current.Tick) return;
            if (!next.Visible) inspectionResources.Remove(owner);
            else if (inspectionResources.TryGetValue(owner, out var resources)) next.Resources = resources.Ledger;
            // Retain tombstone ticks so older packets cannot restore a revoked grant.
            economies[owner] = next;
        }

        private void ApplyResourceState(
            DynamicBuffer<C3NetworkByte> payload)
        {
            ApplyResources(C3ResourceStateCodec.Unmarshal(payload));
        }

        internal void ApplyResources(C3LocalPlayerResourceState next)
        {
            // A revoke only rejects older packets: control can come back to
            // that side later, and its next state is sent once. Both travel
            // in order on one channel, so a state of the revoke's own tick
            // came after it: a paused match hands a side back on that tick.
            if (economies.TryGetValue(next.PlayerSlot, out var economy) && !economy.Visible &&
                next.ServerTick < economy.Tick) return;
            if (inspectionResources.TryGetValue(next.PlayerSlot, out var previous) && next.Revision < previous.Revision) return;
            inspectionResources[next.PlayerSlot] = next;
            if (economy != null) economy.Resources = next.Ledger;
            RefreshLocalResources();
        }

        internal void RefreshLocalResources()
        {
            // Resource packets may precede the local-player entity during join.
            // Retain each owner's latest state and bind the local bar once it exists.
            if (!localPlayers.TryGetSingleton(out C3LocalPlayer local) ||
                !inspectionResources.TryGetValue(local.PrimarySlot.Value, out var next)) return;
            if (resourceStateEntity != Entity.Null && EntityManager.Exists(resourceStateEntity))
            {
                C3LocalPlayerResourceState current = EntityManager.GetComponentData<C3LocalPlayerResourceState>(resourceStateEntity);
                if (next.PlayerSlot == current.PlayerSlot && next.Revision <= current.Revision) return;
                EntityManager.SetComponentData(resourceStateEntity, next);
                return;
            }

            resourceStateEntity = EntityManager.CreateEntity(
                typeof(C3LocalPlayerResourceState));
            EntityManager.SetComponentData(resourceStateEntity, next);
            EntityManager.SetName(resourceStateEntity, "C3 Local Player Resources");
        }

        internal void ChangeResourceOwner()
        {
            ForgetLocalResources();
            LocalEconomy = null;
        }

        // A replay seeks: the replica waits for a snapshot, as a fresh client
        // does, and the event track and clock start over. Its replicas stay
        // drawn meanwhile; the snapshot keeps those it still holds
        // (C3ClientReplicaStateApplier.Retire).
        internal void ResetReplica()
        {
            ClearTimelineBuffer<C3Notification>();
            ClearTimelineBuffer<C3EconomyCommandResult>();
            ClearTimelineBuffer<C3CommandRejection>();
            ClearTimelineBuffer<C3SquadCommandResult>();
            ForgetStatistics();
            PlayerScores = null;
            economies.Clear();
            economyBaselines.Clear();
            inspectionResources.Clear();
            StateApplier.Retire();
            pendingSnapshotRecords.Clear();
            pendingSnapshotEntityIds.Clear();
            pendingStateRecords.Clear();
            pendingSpawnTicks.Clear();
            pendingMovementKeys.Clear();
            receivedCombat.Clear();
            recovery.Reset();
            ForgetDatagrams();
            pendingSnapshotMaterializationIndex = 0;
            IsReady = false;
            ProtocolFailure = null;
            EntityManager.SetComponentData(replicationStateEntity, new C3ClientReplicationState
            {
                Phase = C3ClientReplicationPhase.AwaitingEntitySnapshot
            });
            C3ReplicaClock clock = EntityManager.GetComponentData<C3ReplicaClock>(clockEntity);
            EntityManager.SetComponentData(clockEntity, new C3ReplicaClock
            {
                PresentationDelayTicks = clock.PresentationDelayTicks
            });
            EntityManager.GetBuffer<C3ReplicatedEvent>(eventTrackEntity).Clear();
            EntityManager.GetBuffer<C3VisualEvent>(eventTrackEntity).Clear();
            EntityManager.SetComponentData(eventTrackEntity, new C3ClientEventTrackState
            {
                Restarts = EntityManager.GetComponentData<C3ClientEventTrackState>(eventTrackEntity).Restarts + 1
            });
            ForgetLocalResources();
            World.GetExistingSystemManaged<C3ClientTemporalSamplingSystem>()?.ResetClock();
            World.GetExistingSystemManaged<C3CommandPredictionSystem>()?.DropAll();
            TimelineRestarted?.Invoke();
        }

        private void ClearTimelineBuffer<T>() where T : unmanaged, IBufferElementData
        {
            using EntityQuery buffers = EntityManager.CreateEntityQuery(ComponentType.ReadWrite<T>());
            using NativeArray<Entity> entities = buffers.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities) EntityManager.GetBuffer<T>(entity).Clear();
        }

        // A viewer watching another side shows that side's held resources at
        // once: while the match or replay is paused, this system does not
        // run and no new packet comes to rebind them.
        internal void WatchLocalResources()
        {
            ForgetLocalResources();
            RefreshLocalResources();
        }

        // A replay watched through another player's eyes takes that
        // player's resources from now on.
        internal void ForgetLocalResources()
        {
            if (resourceStateEntity != Entity.Null && EntityManager.Exists(resourceStateEntity))
            {
                EntityManager.DestroyEntity(resourceStateEntity);
            }

            resourceStateEntity = Entity.Null;
        }

        internal void SampleActivity(
            Entity entity,
            DynamicBuffer<C3UnitActivityHistoryElement> history,
            double viewTick) => StateApplier.SampleActivity(
                entity,
                history,
                viewTick);

        internal void ApplyPresentationCue(
            Entity entity,
            C3ReplicatedEvent value) => StateApplier.ApplyPresentationCue(
                entity,
                value);

        private void ApplySnapshotBegin(ref C3WireReader reader)
        {
            C3ClientReplicationState state = ReplicationState();
            C3SnapshotBeginHeader header = C3SnapshotBeginHeader.Unmarshal(ref reader);
            reader.EnsureComplete();
            (ulong snapshotId, ulong snapshotTick, uint ticksPerSecond, uint entityCount, uint batchCount) =
                (header.SnapshotId, header.Tick, header.TicksPerSecond, header.Entities, header.Batches);
            if (snapshotId == 0 ||
                ticksPerSecond == 0 ||
                ticksPerSecond > ushort.MaxValue ||
                entityCount > C3ReplicationProtocol.MaximumSnapshotEntities ||
                // Batches split by bytes as well as records.
                batchCount < BatchCount(entityCount) || batchCount > entityCount)
            {
                throw new C3WireFormatException(
                    "The entity snapshot header is invalid.");
            }

            if (snapshotId <= state.SnapshotId)
            {
                return;
            }

            recovery.Reset();

            bool initialSnapshot = state.Phase ==
                C3ClientReplicationPhase.AwaitingEntitySnapshot &&
                entitiesById.Count == 0;
            bool replacementSnapshot = state.Phase ==
                C3ClientReplicationPhase.ReceivingEntitySnapshot &&
                entitiesById.Count == 0;
            if (!initialSnapshot && !replacementSnapshot)
            {
                throw new C3WireFormatException(
                    "The entity snapshot began in an invalid client state.");
            }

            state.Phase = C3ClientReplicationPhase.ReceivingEntitySnapshot;
            state.SnapshotId = snapshotId;
            state.SnapshotTick = snapshotTick;
            state.SnapshotTicksPerSecond = checked((ushort)ticksPerSecond);
            state.ExpectedSnapshotEntities = entityCount;
            state.ReceivedSnapshotEntities = 0;
            state.ExpectedSnapshotBatches = batchCount;
            state.NextSnapshotBatch = 0;
            pendingSnapshotMaterializationIndex = 0;
            pendingSnapshotRecords.Clear();
            pendingSnapshotEntityIds.Clear();
            EntityManager.SetComponentData(replicationStateEntity, state);
        }

        private void ApplySnapshotBatch(ref C3WireReader reader)
        {
            C3ClientReplicationState state = ReplicationState();
            C3SnapshotBatchHeader header = C3SnapshotBatchHeader.Unmarshal(ref reader);
            (ulong snapshotId, uint batchIndex, uint recordCount) = (header.SnapshotId, header.BatchIndex, header.Records);
            if (recordCount == 0 ||
                recordCount > C3ReplicationProtocol.MaximumRecordsPerBatch)
            {
                throw new C3WireFormatException(
                    "The entity snapshot batch is invalid.");
            }

            if (snapshotId < state.SnapshotId)
            {
                for (uint index = 0; index < recordCount; index++)
                {
                    C3ReplicaStateRecord.Unmarshal(ref reader);
                }

                reader.EnsureComplete();
                return;
            }

            if (state.Phase !=
                    C3ClientReplicationPhase.ReceivingEntitySnapshot ||
                snapshotId != state.SnapshotId ||
                batchIndex != state.NextSnapshotBatch ||
                batchIndex >= state.ExpectedSnapshotBatches ||
                recordCount > state.ExpectedSnapshotEntities -
                    state.ReceivedSnapshotEntities)
            {
                throw new C3WireFormatException(
                    "The entity snapshot batch is invalid.");
            }

            for (uint index = 0; index < recordCount; index++)
            {
                C3ReplicaStateRecord record =
                    C3ReplicaStateRecord.Unmarshal(ref reader);
                if (record.Kind is not (
                        C3ReplicaStateRecordKind.Spawn or
                        C3ReplicaStateRecordKind.ProjectileSpawn))
                {
                    throw new C3WireFormatException(
                        "An entity snapshot contains an invalid record.");
                }

                if (record.Kind == C3ReplicaStateRecordKind.Spawn)
                {
                    StateApplier.ValidateCatalogIds(record.Baseline);
                }
                if (!pendingSnapshotEntityIds.Add(record.EntityId))
                {
                    throw new C3WireFormatException(
                        $"Replica entity {record.EntityId} is duplicated.");
                }

                if (TryReceiveCombat(ref record)) pendingSnapshotRecords.Add(record);
            }

            reader.EnsureComplete();
            state.ReceivedSnapshotEntities += recordCount;
            state.NextSnapshotBatch++;
            EntityManager.SetComponentData(replicationStateEntity, state);
        }

        private void ApplySnapshotEnd(ref C3WireReader reader)
        {
            C3ClientReplicationState state = ReplicationState();
            ulong snapshotId = C3SnapshotEndHeader.Unmarshal(ref reader).SnapshotId;
            reader.EnsureComplete();
            if (snapshotId < state.SnapshotId)
            {
                return;
            }

            if (state.Phase !=
                    C3ClientReplicationPhase.ReceivingEntitySnapshot ||
                snapshotId != state.SnapshotId ||
                state.ReceivedSnapshotEntities !=
                    state.ExpectedSnapshotEntities ||
                pendingSnapshotRecords.Count !=
                    state.ExpectedSnapshotEntities ||
                state.NextSnapshotBatch != state.ExpectedSnapshotBatches)
            {
                throw new C3WireFormatException(
                    "The entity snapshot ended before it was complete.");
            }

            state.Phase = C3ClientReplicationPhase.MaterializingEntitySnapshot;
            state.LastCompletedFrameTick = state.SnapshotTick;
            EntityManager.SetComponentData(replicationStateEntity, state);
        }

        private void MaterializePendingSnapshotRecords(
            double maximumMilliseconds)
        {
            C3ClientReplicationState state = ReplicationState();
            if (state.Phase !=
                C3ClientReplicationPhase.MaterializingEntitySnapshot)
            {
                return;
            }

            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            long maximumTicks = Math.Max(
                1L,
                (long)Math.Ceiling(
                    maximumMilliseconds *
                    System.Diagnostics.Stopwatch.Frequency /
                    1000d));
            while (pendingSnapshotMaterializationIndex <
                   pendingSnapshotRecords.Count)
            {
                StateApplier.ApplyStateRecord(
                    pendingSnapshotRecords[pendingSnapshotMaterializationIndex], state.SnapshotTick);
                pendingSnapshotMaterializationIndex++;
                if (System.Diagnostics.Stopwatch.GetTimestamp() - startedAt >=
                    maximumTicks)
                {
                    return;
                }
            }

            pendingSnapshotRecords.Clear();
            pendingSnapshotEntityIds.Clear();
            pendingSnapshotMaterializationIndex = 0;
            StateApplier.ClaimDeposits();
            // Keys that came while the walkers materialized go to them now,
            // before the clock moves the view past them: a replay seek
            // delivers a stretch of the feed with its snapshot.
            ResolvePendingMovementKeys();
            state = ReplicationState();
            state.Phase = C3ClientReplicationPhase.Active;
            EntityManager.SetComponentData(replicationStateEntity, state);
            ApplyClock(
                state.LastCompletedFrameTick,
                state.SnapshotTicksPerSecond);
            IsReady = true;
        }

        private void ApplyReplicationFrame(ref C3WireReader reader)
        {
            C3ClientReplicationState state = ReplicationState();
            C3FrameHeader header = C3FrameHeader.Unmarshal(ref reader);
            (ulong tick, uint ticksPerSecond, uint batchIndex, uint batchCount, uint recordCount) =
                (header.Tick, header.TicksPerSecond, header.BatchIndex, header.BatchCount, header.Records);
            if (state.Phase is not (
                    C3ClientReplicationPhase.Active or
                    C3ClientReplicationPhase.MaterializingEntitySnapshot) ||
                ticksPerSecond == 0 ||
                ticksPerSecond > ushort.MaxValue ||
                batchCount == 0 ||
                batchIndex >= batchCount ||
                recordCount > C3ReplicationProtocol.MaximumRecordsPerBatch)
            {
                throw new C3WireFormatException(
                    "The replication frame header is invalid.");
            }

            if (batchIndex == 0)
            {
                if (state.NextFrameBatch != 0 ||
                    tick < state.LastCompletedFrameTick)
                {
                    throw new C3WireFormatException(
                        "The replication frame tick is out of order.");
                }

                state.ActiveFrameTick = tick;
                state.ActiveFrameBatchCount = batchCount;
            }
            else if (tick != state.ActiveFrameTick ||
                batchCount != state.ActiveFrameBatchCount ||
                batchIndex != state.NextFrameBatch)
            {
                throw new C3WireFormatException(
                    "The replication frame batch is out of order.");
            }

            for (uint index = 0; index < recordCount; index++)
            {
                C3ReplicaStateRecord record =
                    C3ReplicaStateRecord.Unmarshal(ref reader);
                if (record.Kind == C3ReplicaStateRecordKind.Spawn)
                {
                    if (pendingSpawnTicks.TryGetValue(record.EntityId, out var spawns))
                    {
                        spawns.Later ??= new Queue<ulong>();
                        spawns.Later.Enqueue(tick);
                        pendingSpawnTicks[record.EntityId] = spawns;
                    }
                    else
                        pendingSpawnTicks.Add(record.EntityId, (tick, null));
                }
                FloorRecords(record, tick);
                if (TryReceiveCombat(ref record))
                    pendingStateRecords.Enqueue(new C3TimedReplicaStateRecord(tick, record));
            }

            reader.EnsureComplete();
            state.NextFrameBatch++;
            if (state.NextFrameBatch == state.ActiveFrameBatchCount)
            {
                state.LastCompletedFrameTick = state.ActiveFrameTick;
                state.ActiveFrameTick = 0;
                state.ActiveFrameBatchCount = 0;
                state.NextFrameBatch = 0;
                if (state.Phase == C3ClientReplicationPhase.Active)
                {
                    ApplyClock(tick, checked((ushort)ticksPerSecond));
                }
            }

            EntityManager.SetComponentData(replicationStateEntity, state);
        }

        // Completes a combat change over the entity's last record, in the
        // order the server sent them. False for a change that cannot be
        // completed, which a relaxed client drops (DropRecord).
        private bool TryReceiveCombat(ref C3ReplicaStateRecord record)
        {
            switch (record.Kind)
            {
                case C3ReplicaStateRecordKind.Spawn when record.HasCombat:
                    receivedCombat[record.EntityId] = record.Combat;
                    return true;
                case C3ReplicaStateRecordKind.CombatState:
                    C3ReplicatedCombatState combat = record.Combat;
                    if (record.CombatFields != C3CombatFields.All)
                    {
                        // It builds on a state already dropped.
                        if (recovery.Waiting && recovery.Awaits(record.EntityId, C3ReplicaTracks.Combat)) return false;
                        if (!receivedCombat.TryGetValue(record.EntityId, out C3ReplicatedCombatState previous))
                        {
                            DropRecord(record.EntityId, C3ReplicaTracks.Combat, $"A combat change for {record.EntityId} has no previous record.");
                            return false;
                        }

                        combat = C3ReplicatedCombatState.Merge(previous, combat, record.CombatFields);
                        if (!combat.IsValid)
                        {
                            DropRecord(record.EntityId, C3ReplicaTracks.Combat, "The replicated combat state is invalid.");
                            return false;
                        }
                    }
                    else
                    {
                        recovery.Recovered(record.EntityId, C3ReplicaTracks.Combat);
                    }

                    receivedCombat[record.EntityId] = combat;
                    record = C3ReplicaStateRecord.CombatStateTrack(record.EntityId, combat);
                    return true;
                case C3ReplicaStateRecordKind.CombatStateRemoved:
                    receivedCombat.Remove(record.EntityId);
                    recovery.Recovered(record.EntityId, C3ReplicaTracks.Combat);
                    return true;
                case C3ReplicaStateRecordKind.Despawn:
                case C3ReplicaStateRecordKind.LeaveInterest:
                    receivedCombat.Remove(record.EntityId);
                    recovery.Forget(record.EntityId);
                    return true;
                default:
                    return true;
            }
        }

        private void ApplyMovementFrame(ref C3WireReader reader)
        {
            C3ClientReplicationState state = ReplicationState();
            C3FrameHeader header = C3FrameHeader.Unmarshal(ref reader);
            (ulong tick, uint ticksPerSecond, uint batchIndex, uint batchCount, uint count) =
                (header.Tick, header.TicksPerSecond, header.BatchIndex, header.BatchCount, header.Records);
            if (state.Phase is not (
                    C3ClientReplicationPhase.Active or
                    C3ClientReplicationPhase.MaterializingEntitySnapshot) ||
                ticksPerSecond == 0 ||
                ticksPerSecond > ushort.MaxValue ||
                batchCount == 0 ||
                batchIndex >= batchCount ||
                count == 0 ||
                count > C3ReplicationProtocol.MaximumMovementKeysPerBatch)
            {
                throw new C3WireFormatException(
                    "The movement frame header is invalid.");
            }

            // The frame's keys go into the replicas in one Burst pass: an order
            // gives thousands of units a new path in the same tick.
            batchedKeys.Clear();
            batchedPath.Clear();
            for (uint index = 0; index < count; index++)
            {
                ulong entityId = reader.ReadVarUInt64();
                if (entityId == 0)
                {
                    throw new C3WireFormatException("The movement key entity ID is invalid.");
                }

                movementPath.Clear();
                C3MovementKey key = C3MovementKey.Unmarshal(ref reader, tick, movementPath);
                // A replica that dropped a key waits for one that stands on
                // its own.
                if (recovery.Waiting && recovery.Awaits(entityId, C3ReplicaTracks.Movement) &&
                    !key.Has(C3MovementKeyFlags.NewPath)) continue;
                if (!TryFindMovementKeyEntity(entityId, key, out Entity entity))
                {
                    pendingMovementKeys.Add(new PendingMovementKey(entityId, key, movementPath.ToArray()));
                    continue;
                }

                batchedKeys.Add(new BatchedMovementKey
                {
                    EntityId = entityId, Entity = entity, Key = key, PathStart = batchedPath.Length,
                    PathCount = movementPath.Count
                });
                foreach (float2 point in movementPath) batchedPath.Add(point);
            }

            reader.EnsureComplete();
            if (batchedKeys.Length != 0)
            {
                using var failed = new NativeList<int>(Allocator.TempJob);
                using var newPaths = new NativeList<int>(Allocator.TempJob);
                EntityManager.CompleteDependencyBeforeRW<C3MovementKeyElement>();
                EntityManager.CompleteDependencyBeforeRW<C3MovementPathPoint>();
                EntityManager.CompleteDependencyBeforeRW<C3MovementSamplingActive>();
                EntityManager.CompleteDependencyBeforeRO<C3UnitLocomotion>();
                EntityManager.CompleteDependencyBeforeRO<LocalTransform>();
                new AddMovementKeysJob
                {
                    Keys = batchedKeys.AsArray(),
                    Path = batchedPath.AsArray(),
                    KeyBuffers = GetBufferLookup<C3MovementKeyElement>(),
                    PathBuffers = GetBufferLookup<C3MovementPathPoint>(),
                    Locomotions = GetComponentLookup<C3UnitLocomotion>(true),
                    Transforms = GetComponentLookup<LocalTransform>(true),
                    Sampling = GetComponentLookup<C3MovementSamplingActive>(),
                    Failed = failed,
                    NewPaths = newPaths
                }.Run();
                if (recovery.Waiting)
                {
                    foreach (int index in newPaths) recovery.Recovered(batchedKeys[index].EntityId, C3ReplicaTracks.Movement);
                }

                foreach (int index in failed)
                    DropRecord(batchedKeys[index].EntityId, C3ReplicaTracks.Movement, MovementKeyPastPath);
            }
            // A tick's movement frame follows its state frame: the server
            // completed the tick.
            if (state.Phase == C3ClientReplicationPhase.Active && batchIndex + 1 == batchCount)
            {
                ApplyClock(tick, checked((ushort)ticksPerSecond));
            }
        }

        // TryAddMovementKey's first half: where a key would go now, if anywhere.
        private bool TryFindMovementKeyEntity(ulong entityId, C3MovementKey key, out Entity entity)
        {
            entity = Entity.Null;
            if (pendingSpawnTicks.TryGetValue(entityId, out var spawns) && spawns.First <= key.Tick)
                return false;
            return entitiesById.TryGetValue(entityId, out entity) && EntityManager.Exists(entity);
        }

        private const string MovementKeyPastPath = "The movement key cursor is past its path.";

        private struct BatchedMovementKey
        {
            public ulong EntityId;
            public Entity Entity;
            public C3MovementKey Key;
            public int PathStart;
            public int PathCount;
        }

        private NativeList<BatchedMovementKey> batchedKeys = new(256, Allocator.Persistent);
        private NativeList<float2> batchedPath = new(1024, Allocator.Persistent);

        private struct LookupWalker : C3ClientMovement.IWalker
        {
            public ComponentLookup<C3UnitLocomotion> Locomotions;
            public ComponentLookup<LocalTransform> Transforms;
            public Entity Entity;
            public C3UnitLocomotion Locomotion => Locomotions[Entity];
            public float Height => Transforms[Entity].Position.y;
        }

        // TryAddMovementKey's second half for a frame's keys, in their order.
        [BurstCompile]
        private struct AddMovementKeysJob : IJob
        {
            [ReadOnly] public NativeArray<BatchedMovementKey> Keys;
            [ReadOnly] public NativeArray<float2> Path;
            public BufferLookup<C3MovementKeyElement> KeyBuffers;
            public BufferLookup<C3MovementPathPoint> PathBuffers;
            [ReadOnly] public ComponentLookup<C3UnitLocomotion> Locomotions;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            public ComponentLookup<C3MovementSamplingActive> Sampling;
            // The keys past the path they walk, which go no further.
            public NativeList<int> Failed;
            // The keys with a new path that went into their buffer.
            public NativeList<int> NewPaths;

            public void Execute()
            {
                for (int index = 0; index < Keys.Length; index++)
                {
                    BatchedMovementKey item = Keys[index];
                    if (!KeyBuffers.HasBuffer(item.Entity)) continue;
                    var walker = new LookupWalker { Locomotions = Locomotions, Transforms = Transforms, Entity = item.Entity };
                    if (!C3ClientMovement.AddKey(ref walker, KeyBuffers[item.Entity], PathBuffers[item.Entity], item.Key,
                            Path.GetSubArray(item.PathStart, item.PathCount), out bool added))
                    {
                        Failed.Add(index);
                        continue;
                    }
                    if (!added) continue;
                    Sampling.SetComponentEnabled(item.Entity, true);
                    if (item.Key.Has(C3MovementKeyFlags.NewPath)) NewPaths.Add(index);
                }
            }
        }

        // A key past the path it walks fails the replica, unless it came in
        // a datagram: it builds on one that was lost, and the server, which
        // saw the loss, sends an exact key. True once the key is placed or
        // dropped.
        private bool TryAddMovementKey(ulong entityId, C3MovementKey key, IReadOnlyList<float2> path,
            bool datagram = false)
        {
            bool newPath = key.Has(C3MovementKeyFlags.NewPath);
            if (recovery.Waiting && recovery.Awaits(entityId, C3ReplicaTracks.Movement) && !newPath) return true;

            // A replacement may be waiting on the view tick while the old replica still exists.
            if (pendingSpawnTicks.TryGetValue(entityId, out var spawns) && spawns.First <= key.Tick)
                return false;

            if (!entitiesById.TryGetValue(entityId, out Entity entity) || !EntityManager.Exists(entity))
            {
                return false;
            }

            if (!EntityManager.HasBuffer<C3MovementKeyElement>(entity)) return true;
            if (!C3ClientMovement.AddKey(EntityManager, entity, key, path, out bool added))
            {
                if (!datagram) DropRecord(entityId, C3ReplicaTracks.Movement, MovementKeyPastPath);
                return true;
            }

            if (newPath && added) recovery.Recovered(entityId, C3ReplicaTracks.Movement);
            return true;
        }

        // Age only expires orphan keys. A queued spawn still needs every
        // preceding path revision, even when a seek jumps the view clock.
        private void ResolvePendingMovementKeys()
        {
            if (pendingMovementKeys.Count == 0)
            {
                return;
            }

            C3ReplicaClock clock = EntityManager.GetComponentData<C3ReplicaClock>(clockEntity);
            int kept = 0;
            for (int index = 0; index < pendingMovementKeys.Count; index++)
            {
                PendingMovementKey pending = pendingMovementKeys[index];
                if (materializedSpawnTicks.TryGetValue(pending.EntityId, out ulong spawnTick) &&
                    pending.Key.Tick < spawnTick)
                {
                    continue;
                }

                if (TryAddMovementKey(pending.EntityId, pending.Key, pending.Path, pending.Datagram) ||
                    !pendingSpawnTicks.ContainsKey(pending.EntityId) &&
                    !pendingSnapshotEntityIds.Contains(pending.EntityId) &&
                    pending.Key.Tick + 4u * clock.PresentationDelayTicks < clock.ViewTick)
                {
                    continue;
                }

                pendingMovementKeys[kept++] = pending;
            }

            pendingMovementKeys.RemoveRange(kept, pendingMovementKeys.Count - kept);
        }

        private readonly struct PendingMovementKey
        {
            public PendingMovementKey(ulong entityId, C3MovementKey key, float2[] path, bool datagram = false)
            {
                EntityId = entityId;
                Key = key;
                Path = path;
                Datagram = datagram;
            }

            public ulong EntityId { get; }
            public C3MovementKey Key { get; }
            public float2[] Path { get; }
            public bool Datagram { get; }
        }

        private void ApplyEventBatch(ref C3WireReader reader)
        {
            uint eventCount = reader.ReadVarUInt32();
            if (eventCount == 0 ||
                eventCount > C3ReplicationProtocol.MaximumRecordsPerBatch)
            {
                throw new C3WireFormatException(
                    "The replicated event batch size is invalid.");
            }

            C3ReplicatedEvent previous = default;
            for (uint index = 0; index < eventCount; index++)
            {
                previous = C3ReplicatedEvent.Unmarshal(ref reader, previous);
                ApplyEvent(previous);
            }

            reader.EnsureComplete();
        }

        private void ApplyEvent(C3ReplicatedEvent value)
        {
            DynamicBuffer<C3ReplicatedEvent> events =
                EntityManager.GetBuffer<C3ReplicatedEvent>(eventTrackEntity);
            C3ClientEventTrackState state = EntityManager.GetComponentData<
                C3ClientEventTrackState>(eventTrackEntity);
            if (value.Sequence > state.LastReceivedSequence)
            {
                events.Add(value);
                state.LastReceivedSequence = value.Sequence;
                EntityManager.SetComponentData(eventTrackEntity, state);
            }
        }

        private void ApplyClock(ulong tick, ushort ticksPerSecond)
        {
            C3ReplicaClock clock =
                EntityManager.GetComponentData<C3ReplicaClock>(clockEntity);
            if (clock.TicksPerSecond != 0 &&
                clock.TicksPerSecond != ticksPerSecond)
            {
                throw new C3WireFormatException(
                    "The server clock tick rate changed during the session.");
            }

            if (clock.IsSynchronized != 0 && tick <= clock.LatestServerTick)
            {
                return;
            }

            clock.TicksPerSecond = ticksPerSecond;
            ushort snapshotsPerSecond = World.GetExistingSystemManaged<C3ClientContentStreamingSystem>()?
                .Bootstrap?.Blueprint.Timing.SnapshotsPerSecond ?? ticksPerSecond;
            clock.FramePeriodTicks = (ushort)math.max(1, ticksPerSecond / math.max(1, (int)snapshotsPerSecond));
            int pingMilliseconds = C3ClientTransportBridge.TryGet(
                World,
                out C3ClientTransportControl? transport)
                ? transport?.ServerPingMilliseconds ?? 0
                : 0;
            // World time is match time: the transit is scaled by the speed.
            double transitTicks = pingMilliseconds *
                ticksPerSecond / 1000d *
                (SystemAPI.TryGetSingleton(out C3MatchTime time) ? time.Speed : 1f);
            C3ClientReplicaClockSystem.Receive(ref clock, tick, transitTicks, World.Time.ElapsedTime);
            EntityManager.SetComponentData(clockEntity, clock);
        }

        private C3ClientReplicationState ReplicationState() =>
            EntityManager.GetComponentData<C3ClientReplicationState>(
                replicationStateEntity);

        private void RejectPacket(string kind, C3WireFormatException exception, Entity connection)
        {
            ProtocolFailure = $"Disconnecting after invalid {kind} packet: {exception.Message}";
            UnityEngine.Debug.LogError(ProtocolFailure);
            Disconnect(connection);
        }

        private void Disconnect(Entity connection)
        {
            pendingSnapshotRecords.Clear();
            pendingSnapshotEntityIds.Clear();
            pendingStateRecords.Clear();
            pendingSpawnTicks.Clear();
            pendingMovementKeys.Clear();
            receivedCombat.Clear();
            ForgetDatagrams();
            pendingSnapshotMaterializationIndex = 0;
            IsReady = false;
            if (!EntityManager.Exists(connection) ||
                !EntityManager.HasComponent<C3NetworkConnection>(connection))
            {
                return;
            }

            int peerId = EntityManager.GetComponentData<C3NetworkConnection>(
                connection).PeerId;
            if (C3ClientTransportBridge.TryGet(
                    World,
                    out C3ClientTransportControl? transport) &&
                transport != null)
            {
                transport.Disconnect(peerId);
            }
        }

        private static uint BatchCount(uint recordCount) => checked(
            (recordCount + C3ReplicationProtocol.MaximumRecordsPerBatch - 1) /
            C3ReplicationProtocol.MaximumRecordsPerBatch);

        private readonly struct C3TimedReplicaStateRecord
        {
            public C3TimedReplicaStateRecord(
                ulong tick,
                C3ReplicaStateRecord record)
            {
                Tick = tick;
                Record = record;
            }

            public ulong Tick { get; }
            public C3ReplicaStateRecord Record { get; }
        }
    }
}
