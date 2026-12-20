// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using Unity.Collections;
using Unity.Entities;
using Unity.Profiling;
using Unity.Mathematics;

namespace C3World
{
    // Decodes player commands, checks each named entity (and the target slot
    // of a country command) against the sending connection's control set and
    // enqueues the controlled subset once per owner slot. Rejections are
    // answered once per command with CommandRejected. What it knows of each kind is its descriptor in
    // C3PlayerCommands.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(C3SimulationClockSystem))]
    [UpdateBefore(typeof(C3AuthorityCommandExecutionSystem))]
    public partial class C3AuthorityCommandReceiverSystem :
        SystemBase
    {
        private const uint UnknownOwner = uint.MaxValue;
        // A named entity of a mixed selection the order does not apply to.
        private const uint IneligibleOwner = uint.MaxValue - 1;

        private static readonly ProfilerMarker ReceiveCommandsMarker =
            new("C3.Commands.ReceivePlayerMessage");
        private static ProfilerCounterValue<int> RejectedMalformedCommandCount =
            Counter("C3 Authority Commands Rejected Malformed");
        private static ProfilerCounterValue<int> RejectedUnauthorizedCommandCount =
            Counter("C3 Authority Commands Rejected Unauthorized");
        private static ProfilerCounterValue<int> RejectedForeignCommandCount =
            Counter("C3 Authority Commands Rejected Foreign Entities");

        private readonly List<ReceivedCommand> received = new();
        private readonly List<WorldEntityId> ownedIds = new();
        private readonly List<uint> commandSlots = new();
        private EntityQuery receivedMessages;
        private EntityQuery commandSequences;
        private C3AuthorityCommandExecutionSystem execution = null!;
        private ComponentLookup<WorldEntityOwner> owners;
        private EntityQuery definitionCatalogs;
        private EntityQuery navigationMaps;
        internal event Action<Entity, C3NetworkPacketKind, byte[]>? CommandReported;
        // Every admission decision, a client's or a bot's, malformed packets
        // included: the match file's actions.
        internal event Action<C3MatchAction>? Admitted;

        private sealed class ReceivedCommand
        {
            public ReceivedCommand(C3PlayerCommand kind, Entity connection, ulong requestId, object payload,
                uint targetSlot = 0)
            {
                Kind = kind;
                Connection = connection;
                RequestId = requestId;
                Named = kind.Named(payload);
                Payload = payload;
                TargetSlot = targetSlot;
            }

            public C3PlayerCommand Kind { get; }
            public Entity Connection { get; }
            public ulong RequestId { get; }

            // The country a construction, production or research command acts
            // for; zero for commands that act for their entities' owners.
            public uint TargetSlot { get; }

            // The entities the command acts with; they must be the sender's.
            public WorldEntityId[] Named { get; }

            // The owner slot of each named entity, resolved before any
            // command of the tick is enqueued.
            public uint[] Owners { get; set; } = Array.Empty<uint>();

            // The decoded command, or one of the classes below.
            public object Payload { get; }
            public C3CommandRejectReason? Rejection { get; set; }
            public Entity Packet { get; set; }
        }

        // The two commands with no shared contract type: their packets are
        // decoded straight into these.
        internal sealed class CancelConstruction
        {
            public CancelConstruction(ulong host) =>
                Host = host != 0 ? host : throw new ArgumentOutOfRangeException(nameof(host));

            public ulong Host { get; }
        }

        internal sealed class SquadCreation
        {
            public SquadCreation(ulong officer, int formation, C3NationUnitId troop,
                WorldEntityId[]? members = null)
            {
                if (officer == 0) throw new ArgumentOutOfRangeException(nameof(officer));
                if (formation <= 0) throw new ArgumentOutOfRangeException(nameof(formation));
                Officer = officer;
                Formation = formation;
                Troop = troop;
                Members = members ?? Array.Empty<WorldEntityId>();
            }

            public ulong Officer { get; }
            public int Formation { get; }
            public C3NationUnitId Troop { get; }
            // The troops and leaders the client recruited, or none for the
            // server to recruit.
            public WorldEntityId[] Members { get; }
        }

        protected override void OnCreate()
        {
            execution = World.GetOrCreateSystemManaged<C3AuthorityCommandExecutionSystem>();
            owners = GetComponentLookup<WorldEntityOwner>(true);
            definitionCatalogs = GetEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            navigationMaps = GetEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            commandSequences = GetEntityQuery(
                ComponentType.ReadWrite<C3AuthorityCommandSequence>());
            receivedMessages = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3InboundNetworkPacket, C3NetworkByte>()
                .Build(this);
            RequireForUpdate(receivedMessages);
        }

        protected override void OnUpdate()
        {
            using (ReceiveCommandsMarker.Auto())
            {
                if (commandSequences.CalculateEntityCount() != 1 ||
                    !SystemAPI.HasSingleton<C3SimulationClock>())
                {
                    return;
                }

                using (NativeArray<C3OrderedNetworkPacket> messages =
                    C3NetworkPacketOrdering.Inbound(receivedMessages, Allocator.Temp))
                {
                    foreach (C3OrderedNetworkPacket message in messages)
                    {
                        C3InboundNetworkPacket envelope = EntityManager
                            .GetComponentData<C3InboundNetworkPacket>(message.Entity);
                        if (!C3PlayerCommands.TryGet(envelope.Kind, out C3PlayerCommand? kind))
                        {
                            continue;
                        }

                        ReceivedCommand? command = null;
                        try
                        {
                            command = Decode(
                                kind,
                                envelope,
                                EntityManager.GetBuffer<C3NetworkByte>(message.Entity),
                                C3WorldCatalogAccess.Get(EntityManager));
                            if (!kind.InBounds(this, command.Payload))
                                throw new C3WireFormatException("The command is outside the world's bounds.");
                            command.Packet = message.Entity;
                            received.Add(command);
                        }
                        catch (Exception error) when (error is C3WireFormatException or ArgumentOutOfRangeException)
                        {
                            RejectedMalformedCommandCount.Value++;
                            RejectMalformedEconomyCommand(kind, envelope,
                                EntityManager.GetBuffer<C3NetworkByte>(message.Entity));
                            if (Admitted != null)
                                Admitted(new C3MatchAction(SlotOf(envelope.SourceConnection, command?.TargetSlot ?? 0),
                                    false, kind.Action, C3ActionOutcome.Rejected,
                                    command == null ? C3ActionReason.Malformed : C3ActionReason.OutOfBounds,
                                    command == null ? Array.Empty<byte>() : Body(command)));
                        }
                    }
                }

                if (received.Count == 0)
                {
                    return;
                }

                Entity sequenceEntity = commandSequences.GetSingletonEntity();
                C3AuthorityCommandSequence sequence = EntityManager
                    .GetComponentData<C3AuthorityCommandSequence>(
                        sequenceEntity);
                ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick +
                    1UL;
                // Enqueueing makes structural changes, so every owner is read first.
                owners.Update(this);
                foreach (ReceivedCommand command in received)
                {
                    command.Owners = Array.ConvertAll(command.Named, OwnerOf);
                }

                foreach (ReceivedCommand command in received)
                {
                    bool scheduled = Enqueue(command, tick, ref sequence);
                    if (!scheduled) SettleRejectedEconomy(command, tick);
                    Report(command, scheduled, null);
                }

                received.Clear();
                EntityManager.SetComponentData(sequenceEntity, sequence);
            }
        }

        // A malformed economy command still settles its client's prediction
        // when its request id is readable.
        private void RejectMalformedEconomyCommand(C3PlayerCommand kind, C3InboundNetworkPacket envelope,
            DynamicBuffer<C3NetworkByte> payload)
        {
            if (!kind.Economy) return;
            ulong requestId;
            try
            {
                C3WireReader reader = new(payload);
                requestId = reader.ReadVarUInt64();
            }
            catch (C3WireFormatException)
            {
                return;
            }

            if (requestId == 0) return;
            C3EconomyReplies.Send(EntityManager,
                new C3ReplyAddress { Connection = envelope.SourceConnection, RequestId = requestId },
                new C3EconomyCommandResult
                {
                    RequestId = requestId, Reason = C3EconomyBlockReason.Rejected,
                    Tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick
                });
        }

        // Every command packet starts with the client's request id.
        private static ReceivedCommand Decode(
            C3PlayerCommand kind,
            C3InboundNetworkPacket envelope,
            DynamicBuffer<C3NetworkByte> payload,
            C3WorldCatalogs catalogs)
        {
            C3WireReader reader = new(payload);
            ulong requestId = reader.ReadVarUInt64();
            if (requestId == 0)
            {
                throw new C3WireFormatException("The command request id is invalid.");
            }

            uint targetSlot = kind.Country ? C3CountryCommand.ReadTargetSlot(ref reader) : 0;
            return new ReceivedCommand(
                kind, envelope.SourceConnection, requestId, kind.Read(ref reader, catalogs), targetSlot);
        }

        // The owner slot of a named entity, through the authority's
        // id -> entity index; UnknownOwner for ids that do not exist or have
        // no owner. O(1) per named id.
        private uint OwnerOf(WorldEntityId id) =>
            execution.TryGetIndexedEntity(id.Value, out Entity entity) && owners.HasComponent(entity)
                ? owners[entity].SlotId.Value
                : UnknownOwner;

        internal bool PositionOnMap(float2 position)
        {
            if (!math.all(math.isfinite(position)) || navigationMaps.CalculateEntityCount() != 1) return false;
            C3NavigationMap map = navigationMaps.GetSingleton<C3NavigationMap>();
            // Check before integer conversion: huge finite floats must not wrap
            // into a valid navigation cell.
            float2 half = new float2(map.Blob.Value.Width, map.Blob.Value.Height) *
                map.Blob.Value.CellSize * 0.5f;
            return math.all(position >= -half) && math.all(position <= half) &&
                C3NavigationMapQueries.TryWorldToCell(ref map.Blob.Value,
                    new float3(position.x, 0f, position.y), out _);
        }

        internal bool Exists(WorldEntityId id) => execution.TryGetIndexedEntity(id.Value, out _);

        internal bool ValidFormation(int id) => C3WorldCatalogAccess.Get(EntityManager).Formations.TryGet(id, out _);

        internal bool ValidWall(IReadOnlyList<int2> cells)
        {
            // The wire uses Unity cells; the wall raster converts them to
            // original coordinates only after intake.
            foreach (int2 cell in cells)
                if (!PositionOnMap(new float2(cell.x, cell.y) + 0.5f)) return false;
            return true;
        }

        internal bool ValidSites(IReadOnlyList<float2> sites)
        {
            foreach (float2 site in sites)
                if (!PositionOnMap(site)) return false;
            return true;
        }

        internal bool GroundFireAllowed(WorldEntityId id)
        {
            if (!execution.TryGetIndexedEntity(id.Value, out Entity entity) ||
                !EntityManager.HasComponent<C3NationUnitIndex>(entity) ||
                definitionCatalogs.CalculateEntityCount() != 1)
                return false;
            C3NationUnitCatalogReference catalog =
                definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>();
            C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(entity);
            return catalog.Blob.IsCreated && index.IsResolved &&
                index.BlobArrayIndex < catalog.Blob.Value.NationUnits.Length &&
                C3GroundFire.Allowed(ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex));
        }

        // Whether any part of the command was scheduled.
        private bool Enqueue(
            ReceivedCommand command,
            ulong tick,
            ref C3AuthorityCommandSequence sequence)
        {
            Entity connection = command.Connection;
            if (!EntityManager.Exists(connection) ||
                !EntityManager.HasComponent<C3ConnectionPlayer>(connection) ||
                !EntityManager.HasComponent<C3NetworkLiveReplication>(connection))
            {
                RejectedUnauthorizedCommandCount.Value++;
                Reject(command, C3CommandRejectReason.NotJoined, command.Named.Length);
                return false;
            }

            C3ControlSet controls = EntityManager.GetComponentData<C3ConnectionPlayer>(connection).Controls;
            // A mission's unplayable units take no player's orders and no
            // player targets them; its own script and bots still may.
            if (Unplayable(command.Kind.Target(command.Payload)))
            {
                Reject(command, C3CommandRejectReason.Ineligible, command.Named.Length);
                return false;
            }
            for (int index = 0; index < command.Named.Length; index++)
                if (Unplayable(command.Named[index])) command.Owners[index] = IneligibleOwner;
            return EnqueueControlled(command, controls, tick, ref sequence);
        }

        private bool Unplayable(WorldEntityId id) =>
            id.IsValid && execution.TryGetIndexedEntity(id.Value, out Entity entity) &&
            EntityManager.HasComponent<C3MissionUnplayable>(entity);

        // A player without a network connection (a bot) controls one slot; its
        // commands take the same ownership filtering and per-kind admission as
        // a client's and apply on the next tick. Economy replies go to replies
        // when it is a connection. False means rejected, with the client's
        // reason when one applies.
        internal bool SubmitForSlot(PlayerSlotId slot, object payload, Entity replies, ulong requestId,
            out C3CommandRejectReason? rejection)
        {
            rejection = null;
            C3PlayerCommand kind = C3PlayerCommands.Of(payload);
            // A country command acts for the bot's own slot, as a client's names
            // a slot it controls.
            uint targetSlot = kind.Country ? slot.Value : 0;
            if (!kind.InBounds(this, payload))
            {
                rejection = C3CommandRejectReason.Ineligible;
                if (Admitted != null)
                    Admitted(new C3MatchAction(slot.Value, true, kind.Action, C3ActionOutcome.Rejected,
                        C3ActionReason.OutOfBounds, Body(payload, targetSlot)));
                return false;
            }
            if (commandSequences.CalculateEntityCount() != 1 || !SystemAPI.HasSingleton<C3SimulationClock>())
                throw new InvalidOperationException("Admission requires one authority sequence and clock.");
            ReceivedCommand command = new(kind, replies, requestId, payload, targetSlot);
            owners.Update(this);
            command.Owners = Array.ConvertAll(command.Named, OwnerOf);
            Entity sequenceEntity = commandSequences.GetSingletonEntity();
            C3AuthorityCommandSequence sequence =
                EntityManager.GetComponentData<C3AuthorityCommandSequence>(sequenceEntity);
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick + 1;
            bool accepted = EnqueueControlled(command, C3ControlSet.Of(slot), tick, ref sequence);
            if (!accepted) SettleRejectedEconomy(command, tick);
            EntityManager.SetComponentData(sequenceEntity, sequence);
            Report(command, accepted, slot);
            rejection = command.Rejection;
            return accepted;
        }

        private void Report(ReceivedCommand command, bool scheduled, PlayerSlotId? bot)
        {
            if (Admitted == null) return;
            C3ActionReason reason = command.Rejection is { } rejected ? C3MatchActions.Reason(rejected)
                : scheduled ? C3ActionReason.None : C3ActionReason.Refused;
            C3ActionOutcome outcome = !scheduled ? C3ActionOutcome.Rejected
                : command.Rejection != null ? C3ActionOutcome.Partial : C3ActionOutcome.Accepted;
            Admitted(new C3MatchAction(bot?.Value ?? SlotOf(command.Connection, command.TargetSlot), bot != null,
                command.Kind.Action, outcome, reason, Body(command)));
        }

        private byte[] Body(ReceivedCommand command) => Body(command.Payload, command.TargetSlot);

        private bool bodyFailed;

        // A bot may name a catalog entry the match lacks, which no packet can
        // carry: its row keeps an empty body, and the first such is logged.
        private byte[] Body(object payload, uint targetSlot)
        {
            try
            {
                return C3MatchActions.Body(payload, targetSlot, C3WorldCatalogAccess.Get(EntityManager));
            }
            catch (Exception error) when (error is ArgumentException or C3WireFormatException)
            {
                if (!bodyFailed)
                    UnityEngine.Debug.LogWarning($"C3 records a {C3PlayerCommands.Of(payload).Action} action without its body: {error.Message}");
                bodyFailed = true;
                return Array.Empty<byte>();
            }
        }

        // The country a client's command is for: the one it names, else the
        // sender's first; 0 for a sender that controls none.
        private uint SlotOf(Entity connection, uint targetSlot)
        {
            if (targetSlot != 0) return targetSlot;
            if (!EntityManager.Exists(connection) || !EntityManager.HasComponent<C3ConnectionPlayer>(connection)) return 0;
            PlayerSlotId primary = EntityManager.GetComponentData<C3ConnectionPlayer>(connection).Controls.Primary;
            return primary.IsValid ? primary.Value : 0;
        }

        private void SettleRejectedEconomy(ReceivedCommand command, ulong tick)
        {
            if (!command.Kind.Economy) return;
            C3EconomyReplies.Send(EntityManager,
                new C3ReplyAddress { Connection = command.Connection, RequestId = command.RequestId },
                new C3EconomyCommandResult
                {
                    RequestId = command.RequestId, Reason = C3EconomyBlockReason.Rejected, Tick = tick
                });
        }

        private bool EnqueueControlled(ReceivedCommand command, C3ControlSet controls,
            ulong tick, ref C3AuthorityCommandSequence sequence)
        {
            if (command.TargetSlot != 0 && !controls.Contains(command.TargetSlot))
            {
                RejectedForeignCommandCount.Value++;
                Reject(command, C3CommandRejectReason.NotControlled, command.Named.Length);
                return false;
            }

            // A country command acts for its target slot only; any other
            // command for every controlled owner, once per owner slot.
            commandSlots.Clear();
            if (command.Kind.ForCountryAlone) commandSlots.Add(command.TargetSlot);
            int foreign = 0;
            int unknown = 0;
            int ineligible = 0;
            for (int index = 0; index < command.Named.Length; index++)
            {
                uint owner = command.Owners[index];
                if (owner == UnknownOwner)
                {
                    unknown++;
                }
                else if (owner == IneligibleOwner)
                {
                    ineligible++;
                }
                else if (controls.Contains(owner) && !command.Kind.Eligible(this, command.Payload, command.Named[index]))
                {
                    ineligible++;
                    command.Owners[index] = IneligibleOwner;
                }
                else if (command.TargetSlot != 0 ? owner != command.TargetSlot : !controls.Contains(owner))
                {
                    foreign++;
                }
                else if (!commandSlots.Contains(owner))
                {
                    commandSlots.Add(owner);
                }
            }

            // A named entity of some kinds may be gone in flight: its part
            // gets its own reply when it executes and the rest still runs.
            bool producersGone = command.Kind.KeepsGone && foreign == 0;
            if (foreign + unknown != 0 && !producersGone)
            {
                RejectedForeignCommandCount.Value++;
                Reject(command,
                    foreign != 0 ? C3CommandRejectReason.NotControlled : C3CommandRejectReason.UnknownEntity,
                    foreign + unknown);
            }

            if (ineligible != 0)
            {
                Reject(command, C3CommandRejectReason.Ineligible, ineligible);
            }

            // Record authenticated, wholly owned intent before gameplay decides
            // whether it can execute. This event never enters peer replication.
            // Bot commands arrive without a packet and are not recorded yet.
            if ((foreign + unknown == 0 || producersGone) && CommandReported != null && command.Packet != Entity.Null)
                CommandReported(command.Connection, command.Kind.Packet,
                    EntityManager.GetBuffer<C3NetworkByte>(command.Packet).AsNativeArray().Reinterpret<byte>().ToArray());

            bool scheduled = false;
            foreach (uint slot in commandSlots)
            {
                ownedIds.Clear();
                for (int index = 0; index < command.Named.Length; index++)
                {
                    if (command.Owners[index] == slot)
                    {
                        ownedIds.Add(command.Named[index]);
                    }
                }

                try
                {
                    if (EnqueueOwned(command, slot, tick, ref sequence)) scheduled = true;
                    else RejectedMalformedCommandCount.Value++;
                }
                catch (C3WireFormatException)
                {
                    RejectedMalformedCommandCount.Value++;
                }
            }

            return scheduled;
        }

        // Enqueues the command for the entities in ownedIds, all owned by playerSlot.
        private bool EnqueueOwned(
            ReceivedCommand command,
            uint playerSlot,
            ulong tick,
            ref C3AuthorityCommandSequence sequence) =>
            command.Kind.Enqueue(
                new C3CommandIntake(EntityManager, playerSlot, ownedIds, tick,
                    new C3ReplyAddress { Connection = command.Connection, RequestId = command.RequestId }),
                command.Payload, ref sequence);

        private void Reject(ReceivedCommand command, C3CommandRejectReason reason, int rejectedCount)
        {
            command.Rejection = reason;
            if (!EntityManager.Exists(command.Connection) ||
                !EntityManager.HasComponent<C3NetworkConnection>(command.Connection))
            {
                return;
            }

            C3WireWriter writer = new(16, Allocator.Temp);
            try
            {
                C3CommandRejectedCodec.Marshal(
                    new C3CommandRejected(command.RequestId, reason, rejectedCount), ref writer);
                C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.CommandRejected, C3NetworkTarget.Peer,
                    EntityManager.GetComponentData<C3NetworkConnection>(command.Connection).PeerId,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static ProfilerCounterValue<int> Counter(string name) =>
            new(
                ProfilerCategory.Scripts,
                name,
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
    }
}
