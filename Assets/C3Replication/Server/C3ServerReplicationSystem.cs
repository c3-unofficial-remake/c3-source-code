// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using C3Net;
using C3World;

namespace C3Replication
{
    internal struct C3PublishedNavigationObstacle : IComponentData { }

    // Interest decides which entities, tracks and events a connection gets. A connection holds exactly the entities whose
    // InterestTeams share a group with its view: the snapshot and every
    // catch-up spawn only those, and C3VisionSystem.Changes enter and leave
    // them in between. Entities without an owner are public.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup))]
    [UpdateAfter(typeof(C3VisionSystem))]
    public partial class C3ServerReplicationSystem : SystemBase
    {
        private NativeParallelHashMap<ulong, Entity> currentEntities;
        // The only state by transport peer ID: each peer holds its own.
        private readonly Dictionary<int, C3ReplicationPeer> peers = new();
        private readonly List<C3ReplicationPeer> gonePeers = new();
        private readonly List<C3ReplicaStateRecord> changedStateRecords = new();
        private readonly List<C3ReplicaStateRecord> peerStateRecords = new();
        private NativeList<C3ReplicatedEvent> changedEvents;
        private readonly List<ulong> removedEntityIds = new();
        private uint peerPass;
        private readonly HashSet<Entity> changedCargoEntities = new();
        // What every connection was last told of a surface resource, and when.
        private readonly Dictionary<Entity, C3ReplicatedSurfaceResourceState> sentSurfaceResources = new();
        // What every connection was last told of a site's construction and
        // production; the sites whose last record has a rate, to see it stop.
        private readonly Dictionary<Entity, SentConstruction> sentConstructions = new();
        private readonly HashSet<Entity> curvingSites = new();
        private readonly HashSet<Entity> queuedSites = new();
        private readonly List<Entity> constructionCandidates = new();
        private readonly HashSet<Entity> constructionCandidateSet = new();
        // How far an extrapolated progress or hit points may be off before a
        // record corrects it, of the whole.
        private const float ConstructionStep = 0.02f;
        private const uint ConstructionRefreshSeconds = 2;
        private readonly HashSet<Entity> changedCombatEntities = new();
        private readonly List<Entity> addedCombatEntities = new();
        private readonly List<ulong> removedCombatEntityIds = new();
        private readonly Dictionary<uint, C3PlayerResourceLedger>
            resourceLedgersBySlot = new();
        private NativeList<EventInterest> eventInterests;
        private readonly List<EventBatches> eventBatches = new();
        private NativeList<ChangedRecordFacts> changedFacts;
        private NativeList<ChangedTrack> changedTracks;
        // Start, length and pass of each changed record variant's encoding
        // in the frames' shared encodings (index * RecordVariants +
        // variant); one from an earlier pass is not made yet.
        private NativeList<int3> changedEncodings;
        private int encodingPass;
        private NativeList<SharedEntry> sharedEntries;
        private NativeList<int2> sharedEncodings;
        private NativeList<int2> missingEncodings;
        private readonly Dictionary<Entity, C3ReplicaStateRecord> spawnRecords = new();
        private readonly C3ReplicationFrames frames = new();
        private C3VisionSystem? vision;
        private static readonly ProfilerCounterValue<int> CombatTrackCandidates =
            new(
                ProfilerCategory.Scripts,
                "C3 Replication Combat Track Candidates",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> CombatTrackFullResyncs =
            new(
                ProfilerCategory.Scripts,
                "C3 Replication Combat Track Full Resyncs",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerMarker PreparePeerStateMarker = new(
            "C3.Replication.PreparePeerState");
        private static readonly ProfilerMarker SendStateFrameMarker = new(
            "C3.Replication.SendStateFrame");
        private static readonly ProfilerMarker CollectChangesMarker = new(
            "C3.Replication.CollectChanges");
        private static readonly ProfilerMarker RefreshEntitiesMarker = new(
            "C3.Replication.RefreshEntities");
        private static readonly ProfilerMarker SnapshotMarker = new(
            "C3.Replication.Snapshot");
        private static readonly ProfilerMarker CombatCatchUpMarker = new("C3.Replication.CombatCatchUp");
        private static readonly ProfilerMarker ProductionCatchUpMarker = new("C3.Replication.ProductionCatchUp");
        private static readonly ProfilerMarker LifecycleCatchUpMarker = new("C3.Replication.LifecycleCatchUp");
        private static readonly ProfilerMarker PublishChangesMarker = new(
            "C3.Replication.PublishChanges");
        private static readonly ProfilerMarker PublishTrackChangesMarker = new(
            "C3.Replication.PublishTrackChanges");
        private static readonly ProfilerMarker PublishActivityChangesMarker = new(
            "C3.Replication.PublishActivityChanges");
        private static readonly ProfilerMarker PublishCargoChangesMarker = new(
            "C3.Replication.PublishCargoChanges");
        private static readonly ProfilerMarker PublishCombatChangesMarker = new(
            "C3.Replication.PublishCombatChanges");
        private static readonly ProfilerMarker PublishProjectileChangesMarker = new(
            "C3.Replication.PublishProjectileChanges");
        private static readonly ProfilerMarker PublishSurfaceResourcesMarker = new(
            "C3.Replication.PublishSurfaceResources");
        private static readonly ProfilerMarker PublishFieldsMarker = new(
            "C3.Replication.PublishFields");
        private static readonly ProfilerMarker PublishNavigationObstaclesMarker = new(
            "C3.Replication.PublishNavigationObstacles");
        private static readonly ProfilerMarker PublishConstructionMarker = new(
            "C3.Replication.PublishConstruction");
        private static readonly ProfilerMarker SendLiveMarker = new(
            "C3.Replication.SendLive");
        private static readonly ProfilerMarker PublishMovementMarker = new(
            "C3.Replication.PublishMovement");
        private static readonly ProfilerMarker SendMovementFrameMarker = new(
            "C3.Replication.SendMovementFrame");
        private static readonly ProfilerMarker PublishFactsMarker = new("C3.Replication.PublishFacts");
        private static readonly ProfilerMarker FilterMovementsMarker = new("C3.Replication.FilterMovements");
        private static readonly ProfilerMarker SendEventsMarker = new("C3.Replication.SendEvents");
        private static readonly ProfilerMarker EncodeStateMarker = new("C3.Replication.EncodeState");
        private static readonly ProfilerMarker BatchStateMarker = new("C3.Replication.BatchState");
        private static readonly ProfilerMarker ClearMarksMarker = new("C3.Replication.ClearMarks");

        private EntityQuery connectionsNeedingSnapshot;
        private EntityQuery readyConnections;
        private EntityQuery authorizedReadyConnections;
        private EntityQuery allConnections;
        private EntityQuery replicatedEntities;
        private EntityQuery dirtyActivities;
        private EntityQuery dirtyOwnership;
        private EntityQuery dirtyCargo;
        private EntityQuery dirtyNavigationObstacles;
        private EntityQuery removedNavigationObstacles;
        private EntityQuery combatEntities;
        private EntityQuery uncachedCombatEntities;
        private EntityQuery removedCombatTracks;
        private EntityQuery changedCombat;
        private EntityQuery projectileEntities;
        private EntityQuery changedProjectiles;
        private EntityQuery constructionSites;
        private EntityQuery productionSites;
        private EntityQuery changedSurfaceResources;
        private EntityQuery changedFields;
        private EntityQuery diplomacyMasks;
        private EntityQuery resourceLedgers;
        private EntityQuery changedResourceLedgers;
        private readonly HashSet<uint> changedResourceSlots = new();
        private C3ServerReplicaStateEncoder? stateEncoder;
        internal NativeList<Entity> orderedEntities;
        private NativeParallelHashMap<Entity, ulong> replicationMembers;
        private NativeParallelHashSet<Entity> projectileMembers;
        private NativeList<Entity> addedReplicationMembers;
        private NativeList<Entity> addedProjectiles;
        private NativeList<Entity> removedReplicationMembers;
        private NativeList<ulong> removedReplicationIds;
        private NativeList<Entity> combatEncodingEntities;
        private NativeList<PublishedCombat> publishedCombat;
        private NativeList<Entity> activityEncodingEntities;
        private NativeList<PublishedActivity> publishedActivities;
        private NativeList<Entity> projectileEncodingEntities;
        private ulong objectsSignature = ulong.MaxValue;
        private int objectsCount;
        private ulong projectilesSignature = ulong.MaxValue;
        private int projectilesCount;
        private bool combatResyncRequired = true;
        private ulong nextEventSequence = 1;
        private ulong nextSnapshotId = 1;

        // Frames a connection got as batches already built for another.
        internal int SharedFrames => frames.SharedFrames;

        private C3ServerReplicaStateEncoder StateEncoder => stateEncoder ??
            throw new InvalidOperationException(
                "The server replica state encoder is not initialized.");

        protected override void OnCreate()
        {
            currentEntities = new NativeParallelHashMap<ulong, Entity>(1, Allocator.Persistent);
            changedEvents = new NativeList<C3ReplicatedEvent>(64, Allocator.Persistent);
            eventInterests = new NativeList<EventInterest>(64, Allocator.Persistent);
            combatEncodingEntities = new NativeList<Entity>(128, Allocator.Persistent);
            publishedCombat = new NativeList<PublishedCombat>(128, Allocator.Persistent);
            activityEncodingEntities = new NativeList<Entity>(128, Allocator.Persistent);
            publishedActivities = new NativeList<PublishedActivity>(128, Allocator.Persistent);
            projectileEncodingEntities = new NativeList<Entity>(64, Allocator.Persistent);
            connectionsNeedingSnapshot = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NetworkConnection,
                    C3NetworkNeedsEntitySnapshot>()
                .Build(this);
            readyConnections = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NetworkConnection, C3NetworkLiveReplication>()
                .Build(this);
            authorizedReadyConnections = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NetworkConnection, C3NetworkLiveReplication,
                    C3ConnectionPlayer>()
                .Build(this);
            allConnections = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NetworkConnection>()
                .Build(this);
            replicatedEntities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldContentReference,
                    WorldEntityType, LocalTransform>()
                .Build(this);
            dirtyActivities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, C3UnitActivity,
                    C3ReplicatedUnitActivityStep,
                    C3ActivityReplication>()
                .Build(this);
            dirtyOwnership = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldEntityOwner,
                    C3ReplicatedOwnershipState, C3OwnershipReplication>()
                .Build(this);
            dirtyCargo = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3ReplicatedUnitCargoStep,
                    C3CargoReplication>()
                .WithPresent<C3SurfaceWorkerCargo>()
                .Build(this);
            dirtyNavigationObstacles = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3NavigationObstacle,
                    C3NavigationObstacleCell,
                    C3NavigationObstacleReplication>()
                .Build(this);
            removedNavigationObstacles = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3PublishedNavigationObstacle>()
                .WithNone<C3NavigationObstacle>()
                .AddAdditionalQuery()
                .WithAll<WorldEntityIdentity, C3PublishedNavigationObstacle>()
                .WithNone<C3NavigationObstacleCell>()
                .Build(this);
            combatEntities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3Health, C3LifeState>()
                .Build(this);
            uncachedCombatEntities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3Health, C3LifeState>()
                .WithNone<C3ReplicatedCombatState>()
                .Build(this);
            removedCombatTracks = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3ReplicatedCombatState>()
                .WithNone<C3Health>()
                .AddAdditionalQuery()
                .WithAll<WorldEntityIdentity, C3ReplicatedCombatState>()
                .WithNone<C3LifeState>()
                .Build(this);
            changedCombat = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3Health, C3LifeState,
                    C3ReplicatedCombatState, C3CombatReplication>()
                .Build(this);
            projectileEntities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, C3ProjectileState, C3ReplicatedProjectileState>()
                .Build(this);
            changedProjectiles = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3ProjectileState,
                    C3ProjectileReplication>()
                .Build(this);
            constructionSites = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3ConstructionSite,
                    C3Health, C3ConstructionReplication>()
                .Build(this);
            productionSites = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3ConstructionSite,
                    C3Health, C3ProductionReplication>()
                .Build(this);
            changedSurfaceResources = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3SurfaceResource,
                    C3SurfaceResourceReplication>()
                .Build(this);
            changedFields = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3FieldGrowth,
                    C3FieldGrowthReplication>()
                .Build(this);
            resourceLedgers = GetEntityQuery(
                ComponentType.ReadOnly<C3PlayerResourceLedger>());
            changedResourceLedgers = GetEntityQuery(
                ComponentType.ReadOnly<C3PlayerResourceLedger>(),
                ComponentType.ReadOnly<C3ResourceReplication>());
            orderedEntities = new NativeList<Entity>(Allocator.Persistent);
            changedEncodings = new NativeList<int3>(Allocator.Persistent);
            changedFacts = new NativeList<ChangedRecordFacts>(Allocator.Persistent);
            changedTracks = new NativeList<ChangedTrack>(Allocator.Persistent);
            sharedEntries = new NativeList<SharedEntry>(Allocator.Persistent);
            sharedEncodings = new NativeList<int2>(Allocator.Persistent);
            missingEncodings = new NativeList<int2>(Allocator.Persistent);
            replicationMembers = new NativeParallelHashMap<Entity, ulong>(1, Allocator.Persistent);
            projectileMembers = new NativeParallelHashSet<Entity>(64, Allocator.Persistent);
            addedReplicationMembers = new NativeList<Entity>(Allocator.Persistent);
            addedProjectiles = new NativeList<Entity>(64, Allocator.Persistent);
            removedReplicationMembers = new NativeList<Entity>(Allocator.Persistent);
            removedReplicationIds = new NativeList<ulong>(Allocator.Persistent);
            stateEncoder = new C3ServerReplicaStateEncoder(EntityManager);
            vision = World.GetExistingSystemManaged<C3VisionSystem>();
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            CreateMovementPublication();
            CreateRefreshes();
            CreateDatagrams();
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnDestroy()
        {
            combatEncodingEntities.Dispose();
            publishedCombat.Dispose();
            activityEncodingEntities.Dispose();
            publishedActivities.Dispose();
            projectileEncodingEntities.Dispose();
            replicationMembers.Dispose();
            projectileMembers.Dispose();
            addedReplicationMembers.Dispose();
            addedProjectiles.Dispose();
            removedReplicationMembers.Dispose();
            removedReplicationIds.Dispose();
            changedEncodings.Dispose();
            changedFacts.Dispose();
            changedTracks.Dispose();
            sharedEntries.Dispose();
            sharedEncodings.Dispose();
            missingEncodings.Dispose();
            currentEntities.Dispose();
            foreach (C3ReplicationPeer peer in peers.Values) peer.Dispose();
            peers.Clear();
            gonePeers.Clear();
            changedStateRecords.Clear();
            peerStateRecords.Clear();
            changedEvents.Dispose();
            removedEntityIds.Clear();
            changedCargoEntities.Clear();
            sentSurfaceResources.Clear();
            sentConstructions.Clear();
            curvingSites.Clear();
            queuedSites.Clear();
            constructionCandidates.Clear();
            constructionCandidateSet.Clear();
            changedCombatEntities.Clear();
            addedCombatEntities.Clear();
            removedCombatEntityIds.Clear();
            resourceLedgersBySlot.Clear();
            eventInterests.Dispose();
            spawnRecords.Clear();
            frames.Dispose();
            if (orderedEntities.IsCreated)
            {
                orderedEntities.Dispose();
            }
            DestroyMovementPublication();
            DestroyRefreshes();
            DestroyDatagrams();

            objectsSignature = ulong.MaxValue;
            objectsCount = 0;
            projectilesSignature = ulong.MaxValue;
            projectilesCount = 0;
            combatResyncRequired = true;
            nextEventSequence = 1;
        }

        // A paused server does not tick, yet a player joining meanwhile
        // loads (C3ServerPausedLoadingSystem): its snapshot, resources and
        // retained tracks go out between ticks.
        internal void SendSnapshotsWhilePaused()
        {
            ReceiveAcks();
            if (connectionsNeedingSnapshot.IsEmpty)
            {
                return;
            }

            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            // A server paused before its first tick has no order yet.
            if (RefreshOrderedEntities())
            {
                RefreshMovementPublications(clock.Tick);
            }

            RefreshInspectionAccess();
            Vision.RefreshBeforeFirstStep();
            RefreshCombatMembership();
            PruneDisconnectedPeerState();
            SendPendingEntitySnapshots(orderedEntities.AsArray(), clock);
            SendResourceStates(clock);
            frames.BeginTick();
            foreach (C3ReplicationPeer peer in peers.Values)
            {
                if (!peer.Live || peer.SnapshotTracks == null) continue;
                peerStateRecords.Clear();
                AppendSnapshotTrackCatchUp(peer, View(peer.Connection), peer.Known);
                frames.BeginFrame();
                AddLocalRecords(0, peerStateRecords.Count, datagrams: false);
                frames.Send(EntityManager, peer.PeerId, C3NetworkPacketKind.ReplicationFrame,
                    C3ReplicationProtocol.MaximumRecordsPerBatch, clock.Tick, clock.TicksPerSecond,
                    sendEmpty: false);
            }
        }

        protected override void OnUpdate()
        {
            if (allConnections.IsEmpty)
            {
                respawns.Clear();
                if (peers.Count != 0) PruneDisconnectedPeerState();
                if (SystemAPI.HasSingleton<C3CombatWorkQueueState>())
                    EntityManager.GetBuffer<C3CombatEvent>(SystemAPI.GetSingletonEntity<C3CombatWorkQueueState>()).Clear();
                if (SystemAPI.HasSingleton<C3GameplayEventQueue>())
                    EntityManager.GetBuffer<C3GameplayEvent>(SystemAPI.GetSingletonEntity<C3GameplayEventQueue>()).Clear();
                return;
            }
            RefreshInspectionAccess();
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            using (CollectChangesMarker.Auto())
            {
                changedEvents.Clear();
                addedCombatEntities.Clear();
                removedCombatEntityIds.Clear();
                CollectTrackChanges();
                ulong firstEventSequence = nextEventSequence;
                CollectCombatEvents();
                CollectGameplayEvents();
                OrderEventsByTick(firstEventSequence);
            }
            uint replicationInterval = math.max(
                1u,
                (uint)clock.TicksPerSecond /
                    clock.ReplicationTicksPerSecond);
            bool publishPeriodic = clock.Tick % replicationInterval == 0 || publishConstructionNow;
            publishConstructionNow = false;

            bool entitiesChanged;
            NativeArray<Entity> entities;
            using (RefreshEntitiesMarker.Auto())
            {
                entitiesChanged = RefreshOrderedEntities();
                entities = orderedEntities.AsArray();
            }

            using (PublishMovementMarker.Auto())
            {
                RefreshMovementPublications(clock.Tick);
                PublishMovement(clock.Tick, clock.TicksPerSecond == 0 ? 0f : 1f / clock.TicksPerSecond);
            }

            using (SnapshotMarker.Auto())
            {
                RefreshCombatMembership();
                PruneDisconnectedPeerState();
                SendPendingEntitySnapshots(
                    entities,
                    clock);
                SendResourceStates(clock);
            }

            using (PublishChangesMarker.Auto())
            {
                changedStateRecords.Clear();
                changedFacts.Clear();
                changedTracks.Clear();
                using (PublishTrackChangesMarker.Auto())
                {
                    PublishTrackChanges(clock.Tick);
                }
                using (PublishSurfaceResourcesMarker.Auto())
                {
                    PublishSurfaceResourceChanges();
                }
                using (PublishFieldsMarker.Auto())
                {
                    PublishFieldGrowthChanges();
                }
                using (PublishNavigationObstaclesMarker.Auto())
                {
                    PublishNavigationObstacleChanges();
                }
                if (publishPeriodic)
                {
                    using (PublishConstructionMarker.Auto())
                    {
                        PublishConstructionChanges(clock.Tick, clock.TicksPerSecond);
                    }
                }
            }

            using (SendLiveMarker.Auto())
            {
                try
                {
                    SendLiveStateFrames(
                        entities,
                        clock,
                        publishPeriodic,
                        entitiesChanged);
                    respawns.Clear();
                }
                finally
                {
                    using (SendEventsMarker.Auto())
                        SendEventBatches();
                }
            }

            // Keep marks enabled until the state has been encoded for delivery.
            using (ClearMarksMarker.Auto())
            {
                Dependency.Complete();
                if (combatEncodingEntities.Length != 0)
                {
                    var clearCombat = new ClearCombatReplicationMarksJob
                    {
                        Entities = combatEncodingEntities.AsArray(),
                        Marks = GetComponentLookup<C3CombatReplication>()
                    };
                    if (combatEncodingEntities.Length >= 128)
                        clearCombat.Schedule(combatEncodingEntities.Length, 64).Complete();
                    else
                        clearCombat.Run(combatEncodingEntities.Length);
                }
                if (projectileEncodingEntities.Length != 0)
                {
                    var clearProjectiles = new ClearProjectileReplicationMarksJob
                    {
                        Entities = projectileEncodingEntities.AsArray(),
                        Marks = GetComponentLookup<C3ProjectileReplication>()
                    };
                    if (projectileEncodingEntities.Length >= 128)
                        clearProjectiles.Schedule(projectileEncodingEntities.Length, 64).Complete();
                    else
                        clearProjectiles.Run(projectileEncodingEntities.Length);
                }
            }
            changedCombatEntities.Clear();
            projectileEncodingEntities.Clear();
        }

        [BurstCompile]
        private struct ClearCombatReplicationMarksJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatReplication> Marks;

            public void Execute(int index)
            {
                Entity entity = Entities[index];
                if (Marks.HasComponent(entity)) Marks.SetComponentEnabled(entity, false);
            }
        }

        [BurstCompile]
        private struct ClearProjectileReplicationMarksJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3ProjectileReplication> Marks;

            public void Execute(int index)
            {
                Entity entity = Entities[index];
                if (Marks.HasComponent(entity)) Marks.SetComponentEnabled(entity, false);
            }
        }

        // Construction progress, hit points and production progress go out
        // as curves: a record when something else a replica shows changes,
        // when the last record's extrapolation is a step off, and while they
        // move, a slow refresh. Construction rates are measured over the last
        // second or two because it advances in construct cycles. Production
        // supplies its current rate, including starts and blocks.
        private void PublishConstructionChanges(ulong tick, uint ticksPerSecond)
        {
            constructionCandidates.Clear();
            constructionCandidateSet.Clear();
            using NativeArray<Entity> constructionEntities = constructionSites.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in constructionEntities)
            {
                constructionCandidates.Add(entity);
                EntityManager.SetComponentEnabled<C3ConstructionReplication>(entity, false);
            }

            using NativeArray<Entity> productionEntities = productionSites.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in productionEntities)
            {
                C3ProductionReplication production = EntityManager.GetComponentData<C3ProductionReplication>(entity);
                if (production.QueueChanged) queuedSites.Add(entity);
                production.QueueChanged = false;
                EntityManager.SetComponentData(entity, production);
                EntityManager.SetComponentEnabled<C3ProductionReplication>(entity, false);
                constructionCandidates.Add(entity);
            }

            foreach (Entity entity in curvingSites) constructionCandidates.Add(entity);
            foreach (Entity entity in constructionCandidates)
            {
                if (!constructionCandidateSet.Add(entity)) continue;
                if (!EntityManager.Exists(entity) || !EntityManager.HasComponent<C3ConstructionSite>(entity))
                {
                    curvingSites.Remove(entity);
                    StateEncoder.Curves.Remove(entity);
                    continue;
                }

                bool includeQueue = queuedSites.Remove(entity);
                C3ReplicatedConstructionState next = StateEncoder.CreateConstructionState(entity, includeQueue, tick);
                CurveSample now = new()
                {
                    Tick = tick, Progress = next.Progress, HitPoints = next.CurrentHitPoints,
                    Ratio = next.ProductionProgressRatio
                };
                if (!sentConstructions.TryGetValue(entity, out SentConstruction sent))
                {
                    sent = new SentConstruction { Older = now, Newer = now };
                    Send(entity, ref sent, ref next, now);
                    continue;
                }

                // A finished site, another product or one begun anew, or a
                // site idle for a while measures its rates from now.
                C3ReplicatedConstructionState last = sent.State;
                if (next.Status != last.Status ||
                    next.Progress < sent.Newer.Progress || next.ProductionProgressRatio < sent.Newer.Ratio ||
                    tick > sent.Older.Tick + 4ul * ticksPerSecond)
                {
                    sent.Older = sent.Newer = now;
                }
                else if (tick >= sent.Newer.Tick + ticksPerSecond)
                {
                    sent.Older = sent.Newer;
                    sent.Newer = now;
                }

                if (includeQueue || ConstructionChanged(next, last, tick, ConstructionRefreshSeconds * ticksPerSecond))
                    Send(entity, ref sent, ref next, now);
                sentConstructions[entity] = sent;
            }
        }

        private void Send(Entity entity, ref SentConstruction sent, ref C3ReplicatedConstructionState next,
            in CurveSample now)
        {
            next.SampleTick = now.Tick;
            float elapsed = now.Tick - sent.Older.Tick;
            // Only building grows hit points steadily. Damage lands in steps,
            // so a rate measured across it runs the replica below the truth
            // until the next record lifts it back.
            if (elapsed > 0f && next.Status == C3ConstructionStatus.Unfinished)
            {
                next.ProgressRate = math.max(0f, (now.Progress - sent.Older.Progress) / elapsed);
                next.HitPointRate = math.max(0f, (now.HitPoints - sent.Older.HitPoints) / elapsed);
            }

            sent.State = next;
            sentConstructions[entity] = sent;
            if (next.ProgressRate != 0f || next.HitPointRate != 0f || next.ProductionRate != 0f)
            {
                curvingSites.Add(entity);
                StateEncoder.Curves[entity] = next;
            }
            else
            {
                curvingSites.Remove(entity);
                StateEncoder.Curves.Remove(entity);
            }

            Publish(C3ReplicaStateRecord.ConstructionState(
                EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value, next));
        }

        private static bool ConstructionChanged(in C3ReplicatedConstructionState next,
            in C3ReplicatedConstructionState last, ulong tick, ulong refresh)
        {
            if (!next.SameDiscreteState(last)) return true;
            if (next.ProductionRate != last.ProductionRate) return true;
            float elapsed = tick - last.SampleTick;
            if (math.abs(next.Progress - math.min(1f, last.Progress + last.ProgressRate * elapsed)) > ConstructionStep ||
                math.abs(next.CurrentHitPoints - math.clamp(last.CurrentHitPoints + last.HitPointRate * elapsed, 0f,
                    next.MaximumHitPoints)) > math.max(1f, ConstructionStep * next.MaximumHitPoints) ||
                math.abs(next.ProductionProgressRatio -
                    math.min(1f, last.ProductionProgressRatio + last.ProductionRate * elapsed)) > ConstructionStep)
                return true;
            bool moved = next.Progress != last.Progress ||
                next.ProductionProgressRatio != last.ProductionProgressRatio ||
                next.CurrentHitPoints != last.CurrentHitPoints;
            return moved && tick >= last.SampleTick + refresh;
        }

        // The editor's paused edits publish sites on a tick the period skips.
        private bool publishConstructionNow;
        public void PublishConstructionNow() => publishConstructionNow = true;

        // A replica shows a resource's kind, whether it can be gathered and
        // its stump, never how much is left: the hit points count down to a
        // change it shows and go out only with one, but for the editor's,
        // whose Inspector reads them. A field's are negative
        // once it is used up, which decides whether it can be gathered.
        private void PublishSurfaceResourceChanges()
        {
            using NativeArray<Entity> resources = changedSurfaceResources
                .ToEntityArray(Allocator.Temp);
            foreach (Entity entity in resources)
            {
                C3ReplicatedSurfaceResourceState next = StateEncoder.CreateSurfaceResourceState(entity);
                EntityManager.SetComponentEnabled<C3SurfaceResourceReplication>(entity, false);
                if (sentSurfaceResources.TryGetValue(entity, out C3ReplicatedSurfaceResourceState sent) &&
                    next.Kind == sent.Kind && next.Available == sent.Available &&
                    next.StumpVariant == sent.StumpVariant &&
                    (next.Kind != C3ResourceKind.Food || next.HitPoints >= 0 == sent.HitPoints >= 0) &&
                    SystemAPI.GetSingleton<C3MatchTime>().IsEditing == 0)
                    continue;

                sentSurfaceResources[entity] = next;
                Publish(
                    C3ReplicaStateRecord.SurfaceResourceState(
                        EntityManager.GetComponentData<WorldEntityIdentity>(
                            entity).Id.Value,
                        next));
                EntityManager.SetComponentEnabled<
                    C3SurfaceResourceReplication>(entity, false);
            }
        }

        private void PublishFieldGrowthChanges()
        {
            using NativeArray<Entity> fields = changedFields.ToEntityArray(
                Allocator.Temp);
            foreach (Entity entity in fields)
            {
                Publish(
                    C3ReplicaStateRecord.FieldGrowthState(
                        EntityManager.GetComponentData<WorldEntityIdentity>(
                            entity).Id.Value,
                        StateEncoder.CreateFieldGrowthState(entity)));
                EntityManager.SetComponentEnabled<C3FieldGrowthReplication>(
                    entity,
                    false);
            }
        }

        private void CollectTrackChanges()
        {
            activityEncodingEntities.Clear();
            int activityCount = dirtyActivities.CalculateEntityCount();
            if (activityCount != 0)
            {
                using NativeArray<Entity> dirtyActivityEntities =
                    dirtyActivities.ToEntityArray(Allocator.Temp);
                activityEncodingEntities.CopyFrom(dirtyActivityEntities);
            }

            if (!dirtyCargo.IsEmpty)
            {
                using NativeArray<Entity> dirtyCargoEntities =
                    dirtyCargo.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in dirtyCargoEntities)
                {
                    changedCargoEntities.Add(entity);
                }
            }

            projectileEncodingEntities.Clear();
            int projectileCount = changedProjectiles.CalculateEntityCount();
            if (projectileCount != 0)
            {
                using NativeArray<Entity> changedProjectileList =
                    changedProjectiles.ToEntityArray(Allocator.Temp);
                projectileEncodingEntities.CopyFrom(changedProjectileList);
            }
        }

        private void CollectCombatEvents()
        {
            if (!SystemAPI.HasSingleton<C3CombatWorkQueueState>())
            {
                return;
            }

            Entity eventEntity = SystemAPI.GetSingletonEntity<
                C3CombatWorkQueueState>();
            if (!EntityManager.HasBuffer<C3CombatEvent>(eventEntity))
            {
                return;
            }

            DynamicBuffer<C3CombatEvent> events = EntityManager.GetBuffer<
                C3CombatEvent>(eventEntity);
            foreach (C3CombatEvent value in events)
            {
                AppendEvent(new C3ReplicatedEvent
                {
                    Tick = value.Tick,
                    Kind = C3ServerReplicaStateEncoder.ToReplicatedEventKind(value.Kind),
                    SourceEntityId = value.SourceEntityId,
                    TargetEntityId = value.TargetEntityId,
                    Position = value.Position,
                    WeaponSlot = value.WeaponSlot,
                    Data = value.Data, Seed = value.Seed
                });
            }

            events.Clear();
        }

        private void CollectGameplayEvents()
        {
            if (!SystemAPI.HasSingleton<C3GameplayEventQueue>())
            {
                return;
            }

            Entity eventEntity = SystemAPI.GetSingletonEntity<
                C3GameplayEventQueue>();
            if (!EntityManager.HasBuffer<C3GameplayEvent>(eventEntity))
            {
                return;
            }

            // Sending a notification creates an outbox entity, a structural
            // change, so the events are copied out first.
            DynamicBuffer<C3GameplayEvent> queued = EntityManager.GetBuffer<
                C3GameplayEvent>(eventEntity);
            using NativeArray<C3GameplayEvent> events = queued.ToNativeArray(Allocator.Temp);
            queued.Clear();
            foreach (C3GameplayEvent value in events)
            {
                switch (value.Kind)
                {
                    case C3GameplayEventKind.ConstructionCompleted:
                        AppendGameplayEvent(value, C3ReplicatedEventKind.ConstructionCompleted);
                        Notify(value.OwnerSlot, value, C3LogMessage.BuildingBuilt, C3NotificationSubject.Object, placed: true);
                        break;
                    case C3GameplayEventKind.ResearchCompleted:
                        AppendGameplayEvent(value, C3ReplicatedEventKind.ResearchCompleted);
                        Notify(value.OwnerSlot, value, C3LogMessage.UpgradeDone, C3NotificationSubject.Research, placed: true);
                        break;
                    case C3GameplayEventKind.BuildingDestroyed:
                        Notify(value.OwnerSlot, value, C3LogMessage.BuildingDestroyed, C3NotificationSubject.Object, placed: true);
                        break;
                    case C3GameplayEventKind.Captured:
                        // The original raises the alarms, not log.captured,
                        // which nothing calls.
                        Notify(value.OwnerSlot, value, C3LogMessage.AlarmCaptured, C3NotificationSubject.None, placed: true);
                        Notify(value.OtherSlot, value, C3LogMessage.AlarmCapture, C3NotificationSubject.None, placed: true);
                        break;
                    case C3GameplayEventKind.Famine:
                        Notify(value.OwnerSlot, value, C3LogMessage.Famine, C3NotificationSubject.None);
                        break;
                    case C3GameplayEventKind.Mutiny:
                        Notify(value.OwnerSlot, value, C3LogMessage.NoGold, C3NotificationSubject.None);
                        break;
                    case C3GameplayEventKind.NotEnoughHousing:
                        Notify(value.OwnerSlot, value, C3LogMessage.NotEnoughFarms, C3NotificationSubject.None);
                        break;
                    case C3GameplayEventKind.PopulationLimitReached:
                        Notify(value.OwnerSlot, value, C3LogMessage.PopulationLimitReached, C3NotificationSubject.None);
                        break;
                    case C3GameplayEventKind.LowFood:
                        Notify(value.OwnerSlot, value, C3LogMessage.LowFood, C3NotificationSubject.None);
                        break;
                    case C3GameplayEventKind.LowGold:
                        Notify(value.OwnerSlot, value, C3LogMessage.LowGold, C3NotificationSubject.None);
                        break;
                    case C3GameplayEventKind.NoCoalOrIronToShoot:
                        Notify(value.OwnerSlot, value, C3LogMessage.NoCoalOrIronToShoot, C3NotificationSubject.Object, placed: true);
                        break;
                    case C3GameplayEventKind.NoGoldToShoot:
                        Notify(value.OwnerSlot, value, C3LogMessage.NoGoldToShoot, C3NotificationSubject.Object, placed: true);
                        break;
                    case C3GameplayEventKind.NotEnoughResources:
                        Notify(value.OwnerSlot, value, C3LogMessage.NotEnoughResources, C3NotificationSubject.Object, placed: true);
                        break;
                    case C3GameplayEventKind.ObstaclePreventsShot:
                        Notify(value.OwnerSlot, value, C3LogMessage.ObstaclePreventsShot, C3NotificationSubject.ObjectPair, placed: true);
                        break;
                    case C3GameplayEventKind.NowhereToCarry:
                        Notify(value.OwnerSlot, value, C3LogMessage.NowhereToCarry, C3NotificationSubject.Resource, placed: true);
                        break;
                    case C3GameplayEventKind.ResourcesTransferred:
                        Notify(value.OwnerSlot, value, C3LogMessage.Custom, C3NotificationSubject.ResourcesSent);
                        Notify(value.OtherSlot, value, C3LogMessage.Custom, C3NotificationSubject.ResourcesReceived);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(value.Kind), value.Kind, null);
                }
            }
        }

        private void AppendGameplayEvent(in C3GameplayEvent value, C3ReplicatedEventKind kind) =>
            AppendEvent(new C3ReplicatedEvent
            {
                Tick = value.Tick,
                Kind = kind,
                SourceEntityId = value.EntityId,
                TargetEntityId = value.OtherEntityId,
                Position = value.Position
            });

        // A logged fact goes to every joined connection that controls its
        // slot, as the original shows it to the interface player owning it.
        // A placed one names where it happened: the event's object, if any,
        // and its position.
        private void Notify(uint slot, in C3GameplayEvent value, C3LogMessage message,
            C3NotificationSubject subject, bool placed = false)
        {
            if (slot == 0 || authorizedReadyConnections.IsEmpty)
            {
                return;
            }

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3WireWriter writer = new(64, Allocator.Temp);
            try
            {
                C3NotificationMessage notification = subject switch
                {
                    C3NotificationSubject.ResourcesSent => new C3NotificationMessage(value.Tick, true,
                        new PlayerSlotId(value.OtherSlot), value.Resource, value.Amount),
                    C3NotificationSubject.ResourcesReceived => new C3NotificationMessage(value.Tick, false,
                        new PlayerSlotId(value.OwnerSlot), value.Resource, value.Amount),
                    C3NotificationSubject.Resource => new C3NotificationMessage(value.Tick, message, value.Resource),
                    C3NotificationSubject.Object => new C3NotificationMessage(value.Tick, message,
                        catalogs.Match.IdOrNone(value.Subject)),
                    C3NotificationSubject.Research => new C3NotificationMessage(value.Tick, message,
                        catalogs.Match.ResearchOrNone(value.Research)),
                    C3NotificationSubject.ObjectPair => new C3NotificationMessage(value.Tick, message,
                        catalogs.Match.IdOrNone(value.Subject), catalogs.Match.IdOrNone(value.Other)),
                    _ => new C3NotificationMessage(value.Tick, message)
                };
                if (placed) notification = notification.WithPlace(value.EntityId, value.Position);
                C3NotificationCodec.Marshal(notification, catalogs, ref writer);
                using NativeArray<Entity> connections = authorizedReadyConnections.ToEntityArray(Allocator.Temp);
                foreach (Entity connection in connections)
                {
                    if (!EntityManager.GetComponentData<C3ConnectionPlayer>(connection).Controls.Contains(slot))
                    {
                        continue;
                    }

                    C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.Notification, C3NetworkTarget.Peer,
                        EntityManager.GetComponentData<C3NetworkConnection>(connection).PeerId, ref writer);
                }
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal bool RefreshOrderedEntities()
        {
            addedReplicationMembers.Clear();
            removedReplicationMembers.Clear();
            removedReplicationIds.Clear();
            ulong nextObjectsSignature = C3UnitWorkQuery.MembershipSignature(replicatedEntities);
            ulong nextProjectilesSignature = C3UnitWorkQuery.MembershipSignature(projectileEntities);
            bool objectsChanged = nextObjectsSignature != objectsSignature;
            bool projectilesChanged = nextProjectilesSignature != projectilesSignature;
            if (!objectsChanged && !projectilesChanged) return false;

            int count = objectsChanged ? replicatedEntities.CalculateEntityCount() : objectsCount;
            int projectileCount = projectilesChanged ? projectileEntities.CalculateEntityCount() : projectilesCount;
            addedReplicationMembers.Capacity = math.max(addedReplicationMembers.Capacity, count + projectileCount);

            if (objectsChanged)
            {
                new FindNewReplicationMembers
                {
                    Entities = GetEntityTypeHandle(),
                    Members = replicationMembers,
                    Added = addedReplicationMembers.AsParallelWriter()
                }.ScheduleParallel(replicatedEntities, Dependency).Complete();
            }
            int addedObjectCount = addedReplicationMembers.Length;

            addedProjectiles.Clear();
            if (projectilesChanged)
            {
                addedProjectiles.Capacity = math.max(addedProjectiles.Capacity, projectileCount);
                new FindNewReplicationMembers
                {
                    Entities = GetEntityTypeHandle(),
                    Members = replicationMembers,
                    Added = addedProjectiles.AsParallelWriter()
                }.ScheduleParallel(projectileEntities, Dependency).Complete();
                if (addedProjectiles.Length != 0)
                    addedReplicationMembers.AddRange(addedProjectiles.AsArray());
            }
            int addedProjectileCount = addedProjectiles.Length;

            bool objectsRemoved = objectsChanged && objectsCount + addedObjectCount != count;
            bool projectilesRemoved = projectilesChanged && projectilesCount + addedProjectileCount != projectileCount;

            if (objectsRemoved)
            {
                removedReplicationMembers.Capacity = math.max(removedReplicationMembers.Capacity, orderedEntities.Length);
                // Members are scanned in parallel over the ordered list, which is
                // then compacted in one pass; removals keep entity order.
                using var removedFlags = new NativeArray<bool>(orderedEntities.Length, Allocator.TempJob);
                new FindRemovedReplicationMembers
                {
                    Ordered = orderedEntities.AsArray(),
                    Objects = replicatedEntities.GetEntityQueryMask(),
                    Projectiles = projectileEntities.GetEntityQueryMask(),
                    Removed = removedFlags
                }.Schedule(orderedEntities.Length, 256).Complete();
                new CompactRemovedReplicationMembers
                {
                    Ordered = orderedEntities,
                    Flags = removedFlags,
                    Removed = removedReplicationMembers
                }.Run();
            }
            else if (projectilesRemoved)
            {
                removedReplicationMembers.Capacity = math.max(removedReplicationMembers.Capacity, projectileMembers.Count());
                new FindRemovedProjectiles
                {
                    Projectiles = projectileMembers,
                    Mask = projectileEntities.GetEntityQueryMask(),
                    Removed = removedReplicationMembers
                }.Run();
                if (removedReplicationMembers.Length != 0)
                {
                    removedReplicationMembers.AsArray().Sort(new C3EntityComparer());
                    new CompactSortedRemovals
                    {
                        Ordered = orderedEntities,
                        Removed = removedReplicationMembers.AsArray()
                    }.Run();
                }
            }

            foreach (Entity entity in removedReplicationMembers)
            {
                ulong id = replicationMembers[entity];
                removedReplicationIds.Add(id);
                currentEntities.Remove(id);
                replicationMembers.Remove(entity);
                projectileMembers.Remove(entity);
                sentSurfaceResources.Remove(entity);
                sentConstructions.Remove(entity);
                curvingSites.Remove(entity);
                queuedSites.Remove(entity);
                StateEncoder.Curves.Remove(entity);
            }

            if (addedProjectiles.Length != 0)
            {
                int neededProjectiles = projectileMembers.Count() + addedProjectiles.Length;
                if (projectileMembers.Capacity < neededProjectiles)
                    projectileMembers.Capacity = math.max(neededProjectiles, projectileMembers.Capacity * 2);
                foreach (Entity projectile in addedProjectiles)
                    projectileMembers.Add(projectile);
            }

            // Growing a map to the exact count rehashes it whenever the world
            // passes its largest size yet: late in a big match, every tick.
            int members = count + projectileCount;
            if (replicationMembers.Capacity < members)
                replicationMembers.Capacity = math.max(members, replicationMembers.Capacity * 2);
            if (currentEntities.Capacity < members)
                currentEntities.Capacity = math.max(members, currentEntities.Capacity * 2);
            if (addedReplicationMembers.Length != 0)
            {
                addedReplicationMembers.AsArray().Sort(new C3EntityComparer());
                using var duplicate = new NativeReference<int>(-1, Allocator.TempJob);
                new IndexAddedReplicationMembers
                {
                    Added = addedReplicationMembers.AsArray(),
                    Identities = GetComponentLookup<WorldEntityIdentity>(true),
                    Entities = currentEntities,
                    Members = replicationMembers,
                    Duplicate = duplicate
                }.Run();
                if (duplicate.Value >= 0)
                {
                    ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(
                        addedReplicationMembers[duplicate.Value]).Id.Value;
                    throw new InvalidOperationException($"World entity ID {id} is duplicated.");
                }
                new MergeAddedReplicationMembers
                {
                    Ordered = orderedEntities,
                    Added = addedReplicationMembers.AsArray()
                }.Run();
            }

            objectsSignature = nextObjectsSignature;
            objectsCount = count;
            projectilesSignature = nextProjectilesSignature;
            projectilesCount = projectileCount;
            return addedReplicationMembers.Length != 0 || removedReplicationMembers.Length != 0;
        }

        [BurstCompile]
        private struct IndexAddedReplicationMembers : IJob
        {
            [ReadOnly] public NativeArray<Entity> Added;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            public NativeParallelHashMap<ulong, Entity> Entities;
            public NativeParallelHashMap<Entity, ulong> Members;
            public NativeReference<int> Duplicate;

            public void Execute()
            {
                for (int index = 0; index < Added.Length; index++)
                {
                    Entity entity = Added[index];
                    ulong id = Identities[entity].Id.Value;
                    if (!Entities.TryAdd(id, entity))
                    {
                        Duplicate.Value = index;
                        return;
                    }
                    Members.Add(entity, id);
                }
            }
        }

        [BurstCompile]
        private struct FindRemovedProjectiles : IJob
        {
            [ReadOnly] public NativeParallelHashSet<Entity> Projectiles;
            public EntityQueryMask Mask;
            public NativeList<Entity> Removed;

            public void Execute()
            {
                foreach (Entity entity in Projectiles)
                    if (!Mask.MatchesIgnoreFilter(entity)) Removed.AddNoResize(entity);
            }
        }

        [BurstCompile]
        private struct CompactSortedRemovals : IJob
        {
            public NativeList<Entity> Ordered;
            [ReadOnly] public NativeArray<Entity> Removed;

            public void Execute()
            {
                int kept = 0;
                int removedIndex = 0;
                int removedCount = Removed.Length;
                var comparer = new C3EntityComparer();
                for (int index = 0; index < Ordered.Length; index++)
                {
                    Entity entity = Ordered[index];
                    while (removedIndex < removedCount && comparer.Compare(Removed[removedIndex], entity) < 0)
                        removedIndex++;
                    if (removedIndex < removedCount && Removed[removedIndex] == entity)
                    {
                        removedIndex++;
                        continue;
                    }
                    Ordered[kept++] = entity;
                }
                Ordered.ResizeUninitialized(kept);
            }
        }

        [BurstCompile]
        private struct MergeAddedReplicationMembers : IJob
        {
            public NativeList<Entity> Ordered;
            [ReadOnly] public NativeArray<Entity> Added;

            public void Execute()
            {
                int existing = Ordered.Length - 1;
                int addition = Added.Length - 1;
                Ordered.ResizeUninitialized(Ordered.Length + Added.Length);
                var comparer = new C3EntityComparer();
                // Merge backwards so survivors are read before their slots are overwritten.
                for (int write = Ordered.Length - 1; addition >= 0; write--)
                {
                    if (existing >= 0 && comparer.Compare(Ordered[existing], Added[addition]) >= 0)
                        Ordered[write] = Ordered[existing--];
                    else
                        Ordered[write] = Added[addition--];
                }
            }
        }

        [BurstCompile]
        private struct FindRemovedReplicationMembers : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Ordered;
            public EntityQueryMask Objects;
            public EntityQueryMask Projectiles;
            public NativeArray<bool> Removed;

            public void Execute(int index)
            {
                Entity member = Ordered[index];
                Removed[index] = !Objects.MatchesIgnoreFilter(member) && !Projectiles.MatchesIgnoreFilter(member);
            }
        }

        [BurstCompile]
        private struct CompactRemovedReplicationMembers : IJob
        {
            public NativeList<Entity> Ordered;
            [ReadOnly] public NativeArray<bool> Flags;
            public NativeList<Entity> Removed;

            public void Execute()
            {
                int kept = 0;
                for (int index = 0; index < Flags.Length; index++)
                {
                    if (Flags[index]) Removed.AddNoResize(Ordered[index]);
                    else Ordered[kept++] = Ordered[index];
                }
                Ordered.ResizeUninitialized(kept);
            }
        }

        [BurstCompile]
        private struct FindNewReplicationMembers : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public NativeParallelHashMap<Entity, ulong> Members;
            public NativeList<Entity>.ParallelWriter Added;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                for (int index = 0; index < chunk.Count; index++)
                {
                    Entity entity = entities[index];
                    if (!Members.ContainsKey(entity)) Added.AddNoResize(entity);
                }
            }
        }

        private static readonly ProfilerMarker CombatMembershipMarker = new("C3.Replication.RefreshCombatMembership");

        private void RefreshCombatMembership()
        {
            using var membershipScope = CombatMembershipMarker.Auto();
            // Corpses retain their combat tracks until despawn. Archetype moves
            // do not imply either a new track or removal of an existing track.
            using NativeArray<Entity> cachedCombat = removedCombatTracks
                .ToEntityArray(Allocator.Temp);
            foreach (Entity entity in cachedCombat)
            {
                if (StateEncoder.HasCombatState(entity))
                {
                    continue;
                }

                ulong entityId = EntityManager.GetComponentData<
                    WorldEntityIdentity>(entity).Id.Value;
                EntityManager.RemoveComponent<C3ReplicatedCombatState>(entity);
                removedCombatEntityIds.Add(entityId);
            }

            using NativeArray<Entity> combat = uncachedCombatEntities.ToEntityArray(
                Allocator.Temp);
            foreach (Entity entity in combat)
            {
                ulong entityId = EntityManager.GetComponentData<
                    WorldEntityIdentity>(entity).Id.Value;
                if (currentEntities.ContainsKey(entityId) &&
                    !EntityManager.HasComponent<C3ReplicatedCombatState>(
                        entity))
                {
                    addedCombatEntities.Add(entity);
                }
            }

            foreach (Entity entity in addedCombatEntities)
            {
                changedCombatEntities.Add(entity);
                if (EntityManager.Exists(entity) && StateEncoder.HasCombatState(entity) &&
                    !EntityManager.HasComponent<C3ReplicatedCombatState>(entity))
                {
                    EntityManager.AddComponentData(
                        entity,
                        StateEncoder.CreateCombatState(
                            entity,
                            new C3TrackRevision(1)));
                    if (!EntityManager.HasComponent<C3CombatReplication>(entity))
                    {
                        EntityManager.AddComponent<C3CombatReplication>(entity);
                    }
                }
            }
        }

        private void CollectCombatTrackCandidates(EntityQuery changedQuery)
        {
            using NativeArray<Entity> entities = changedQuery.ToEntityArray(
                Allocator.Temp);
            foreach (Entity entity in entities)
            {
                changedCombatEntities.Add(entity);
            }
        }

        private void SendPendingEntitySnapshots(
            NativeArray<Entity> entities,
            C3SimulationClock clock)
        {
            if (connectionsNeedingSnapshot.IsEmpty)
            {
                return;
            }

            if (entities.Length > C3ReplicationProtocol.MaximumSnapshotEntities)
            {
                throw new InvalidOperationException(
                    "The entity snapshot exceeds the replication limit.");
            }

            using NativeArray<Entity> connections =
                connectionsNeedingSnapshot.ToEntityArray(Allocator.Temp);
            connections.Sort(new C3EntityComparer());
            bool completedSnapshot = false;
            foreach (Entity connection in connections)
            {
                int peerId = EntityManager.GetComponentData<C3NetworkConnection>(
                    connection).PeerId;
                C3ReplicationPeer peer = peers[peerId];
                PendingEntitySnapshot pending = peer.Snapshot ??= new PendingEntitySnapshot(
                    NextSnapshotId(),
                    entities);
                pending.CatchUpRecordCount = pending.Records.Count;
                if (!pending.BeginSent)
                {
                    ulong view = View(connection);
                    // Before the snapshot, so a client that sees everything
                    // never turns its fog on.
                    if (view == ulong.MaxValue && peer.SetRevealed(true))
                    {
                        C3ServerReplicationPacketWriter.SendFogRevealed(EntityManager, peerId, true);
                    }
                    ulong productionSlots = ProductionSlots(connection);
                    uint controls = ViewControls(connection);
                    int remaining = math.min(
                        C3ReplicationProtocol.MaximumRecordsPerBatch,
                        pending.Entities.Count - pending.NextEntityIndex);
                    for (int index = 0; index < remaining; index++)
                    {
                        Entity entity = pending.Entities[pending.NextEntityIndex++];
                        if (!EntityManager.Exists(entity) || !InInterest(entity, view))
                        {
                            continue;
                        }

                        C3ReplicaStateRecord record = ForPeer(SpawnRecord(entity, clock.Tick), productionSlots, controls);
                        pending.RecordIndices.Add(record.EntityId, pending.Records.Count);
                        pending.Records.Add(record);
                    }

                    if (pending.NextEntityIndex != pending.Entities.Count)
                    {
                        continue;
                    }

                    using NativeHashSet<ulong> snapshotEntities = new(pending.Records.Count, Allocator.Temp);
                    foreach (C3ReplicaStateRecord record in pending.Records) snapshotEntities.Add(record.EntityId);
                    HideTargets(pending.Records, snapshotEntities);
                    pending.BeginSent = true;
                    SplitSnapshot(pending);
                    C3ServerReplicationPacketWriter.SendSnapshotBegin(
                        EntityManager,
                        peerId,
                        pending.SnapshotId,
                        clock,
                        pending.Records.Count,
                        pending.BatchCount);
                    continue;
                }

                // Batches go as the link drains them, several a tick on a
                // fast one; an in-process or recording peer takes a
                // message's worth a tick.
                bool paced = Pacing?.Paces(peerId) == true;
                bool sentBatch = false;
                int unpaced = C3ReplicationProtocol.MaximumBatchBytes;
                while (pending.NextBatchIndex < pending.BatchCount &&
                       (paced
                           ? Pacing!.TryReserve(peerId, pending.BatchBytes[pending.NextBatchIndex])
                           : (unpaced -= pending.BatchBytes[pending.NextBatchIndex]) >= 0 || !sentBatch))
                {
                    int firstRecord = pending.NextBatchIndex == 0
                        ? 0
                        : pending.BatchEnds[pending.NextBatchIndex - 1];
                    int recordCount = pending.BatchEnds[pending.NextBatchIndex] - firstRecord;
                    C3ServerReplicationPacketWriter.SendSnapshotBatch(
                        EntityManager,
                        peerId,
                        pending.SnapshotId,
                        pending.NextBatchIndex,
                        pending.Records,
                        firstRecord,
                        recordCount);
                    pending.NextBatchIndex++;
                    sentBatch = true;
                }

                // Becoming live sends the tracks changed while the snapshot
                // was in flight. Spread those passes across ticks when several
                // clients finish together, so their work cannot pile up.
                if (pending.NextBatchIndex < pending.BatchCount || sentBatch || completedSnapshot)
                {
                    continue;
                }

                C3ServerReplicationPacketWriter.SendSnapshotEnd(
                    EntityManager,
                    peerId,
                    pending.SnapshotId);
                NativeHashSet<ulong> knownEntities = new(pending.Records.Count, Allocator.Persistent);
                foreach (C3ReplicaStateRecord record in pending.Records)
                {
                    knownEntities.Add(record.EntityId);
                }

                peer.BecomeLive(knownEntities);
                EntityManager.RemoveComponent<
                    C3NetworkNeedsEntitySnapshot>(connection);
                EntityManager.AddComponent<C3NetworkLiveReplication>(
                    connection);
                completedSnapshot = true;
            }
        }

        private void PublishTrackChanges(ulong tick)
        {
            foreach (ulong entityId in removedCombatEntityIds)
            {
                Publish(
                    C3ReplicaStateRecord.CombatStateRemoved(entityId));
            }

            removedCombatEntityIds.Clear();

            using NativeArray<Entity> ownershipEntities = dirtyOwnership
                .ToEntityArray(Allocator.Temp);
            foreach (Entity entity in ownershipEntities)
            {
                C3ReplicatedOwnershipState current = EntityManager
                    .GetComponentData<C3ReplicatedOwnershipState>(entity);
                C3ReplicatedOwnershipState next = StateEncoder
                    .CreateOwnershipState(entity, current.Revision.Next());
                EntityManager.SetComponentData(entity, next);
                Publish(C3ReplicaStateRecord.OwnershipState(
                    EntityManager.GetComponentData<WorldEntityIdentity>(entity)
                        .Id.Value,
                    next));
                // Ownership also changes who may inspect an idle building.
                if (EntityManager.HasComponent<C3ConstructionSite>(entity))
                    Publish(C3ReplicaStateRecord.ConstructionState(
                        EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                        StateEncoder.JoinConstructionState(entity, tick)));
                // Resend the lifetime total to its new owner and zero it for
                // everybody else, including the former owner.
                if (EntityManager.HasComponent<C3ReplicatedCombatState>(entity))
                {
                    addedCombatEntities.Add(entity);
                    changedCombatEntities.Add(entity);
                }
                // Ownership also changes who may see a unit's patrol route.
                if (EntityManager.HasComponent<C3ReplicatedUnitActivityStep>(entity))
                {
                    C3ReplicatedUnitActivityStep currentActivity =
                        EntityManager.GetComponentData<C3ReplicatedUnitActivityStep>(entity);
                    C3ReplicatedUnitActivityStep nextActivity =
                        StateEncoder.CreateActivityState(entity, currentActivity.Revision.Next(), tick);
                    EntityManager.SetComponentData(entity, nextActivity);
                    Publish(C3ReplicaStateRecord.UnitActivityTrack(
                        EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                        nextActivity));
                }
                EntityManager.SetComponentEnabled<C3OwnershipReplication>(
                    entity,
                    false);
            }

            using (PublishActivityChangesMarker.Auto())
            {
                int activityCount = activityEncodingEntities.Length;
                if (activityCount != 0)
                {
                    publishedActivities.ResizeUninitialized(activityCount);
                    Dependency.Complete();
                    var publishActivities = new PublishActivityChangesJob
                    {
                        Entities = activityEncodingEntities.AsArray(),
                        Published = publishedActivities.AsArray(),
                        Identities = GetComponentLookup<WorldEntityIdentity>(true),
                        Transforms = GetComponentLookup<LocalTransform>(true),
                        Activities = GetComponentLookup<C3UnitActivity>(true),
                        Orders = GetBufferLookup<C3UnitOrder>(true),
                        OrderRevisions = GetComponentLookup<C3UnitOrderRevision>(true),
                        ProductionExits = GetComponentLookup<C3ProductionExitCompleted>(true),
                        Interiors = GetComponentLookup<C3Interior>(true),
                        TransportCorridors = GetComponentLookup<C3TransportCorridor>(true),
                        Boarders = GetComponentLookup<C3TransportBoarder>(true),
                        Transports = GetComponentLookup<C3Transport>(true),
                        MineCorridors = GetComponentLookup<C3MineCorridor>(true),
                        MineExits = GetComponentLookup<C3MineExit>(true),
                        MineReservations = GetComponentLookup<C3MineReservation>(true),
                        Mines = GetComponentLookup<C3MineRuntime>(true),
                        Cargo = GetComponentLookup<C3SurfaceWorkerCargo>(true),
                        Leaving = GetComponentLookup<C3TransportLeaving>(true),
                        EntitiesById = currentEntities,
                        States = GetComponentLookup<C3ReplicatedUnitActivityStep>(),
                        Replication = GetComponentLookup<C3ActivityReplication>(),
                        Tick = tick
                    };
                    if (activityCount >= 128) publishActivities.Schedule(activityCount, 64).Complete();
                    else publishActivities.Run(activityCount);

                    new PublishActivityTracksJob
                    {
                        Published = publishedActivities.AsArray(),
                        Entities = currentEntities,
                        Facts = changedFacts,
                        Tracks = changedTracks
                    }.Run();
                }
            }

            activityEncodingEntities.Clear();

            using (PublishCargoChangesMarker.Auto())
            {
                foreach (Entity entity in changedCargoEntities)
                {
                    if (!EntityManager.Exists(entity) ||
                        !EntityManager.HasComponent<WorldEntityIdentity>(entity) ||
                        !EntityManager.HasComponent<C3SurfaceWorkerCargo>(entity) ||
                        !EntityManager.HasComponent<C3ReplicatedUnitCargoStep>(
                            entity))
                    {
                        continue;
                    }

                    WorldEntityIdentity identity = EntityManager
                        .GetComponentData<WorldEntityIdentity>(entity);
                    C3ReplicatedUnitCargoStep previous = EntityManager
                        .GetComponentData<C3ReplicatedUnitCargoStep>(entity);
                    C3ReplicatedUnitCargoStep next = StateEncoder.CreateCargoState(
                        entity,
                        previous.Revision.Next(),
                        tick);
                    // A replica shows what a worker carries, not how much:
                    // the amount goes out only with a change it shows.
                    if (next.Kind == previous.Kind && next.Hits > 0 == previous.Hits > 0)
                    {
                        if (EntityManager.HasComponent<C3CargoReplication>(entity))
                            EntityManager.SetComponentEnabled<C3CargoReplication>(entity, false);
                        continue;
                    }

                    EntityManager.SetComponentData(entity, next);
                    Publish(
                        C3ReplicaStateRecord.UnitCargoTrack(
                            identity.Id.Value,
                            next));
                    if (EntityManager.HasComponent<C3CargoReplication>(entity))
                    {
                        EntityManager.SetComponentEnabled<C3CargoReplication>(
                            entity,
                            false);
                    }
                }
            }

            changedCargoEntities.Clear();

            using (PublishCombatChangesMarker.Auto())
            {
                // A connection holds an entity's last combat record from its
                // spawn or a previous change; a record carries only the
                // groups that changed, unless the entity just gained combat
                // state or the tracks resync.
                bool allWhole = combatResyncRequired;
                using var whole = new NativeParallelHashSet<Entity>(math.max(1, addedCombatEntities.Count), Allocator.TempJob);
                foreach (Entity entity in addedCombatEntities) whole.Add(entity);
                if (combatResyncRequired)
                {
                    CombatTrackFullResyncs.Value++;
                    using NativeArray<Entity> combat = combatEntities.ToEntityArray(
                        Allocator.Temp);
                    foreach (Entity entity in combat)
                    {
                        if (EntityManager.HasComponent<C3ReplicatedCombatState>(
                                entity))
                        {
                            changedCombatEntities.Add(entity);
                        }
                    }

                    combatResyncRequired = false;
                }
                addedCombatEntities.Clear();
                combatEncodingEntities.Clear();
                if (!allWhole && changedCombatEntities.Count == 0)
                {
                    int changedCount = changedCombat.CalculateEntityCount();
                    if (changedCount != 0)
                    {
                        using NativeArray<Entity> entities = changedCombat.ToEntityArray(Allocator.Temp);
                        combatEncodingEntities.CopyFrom(entities);
                    }
                    CombatTrackCandidates.Value += combatEncodingEntities.Length;
                }
                else
                {
                    if (!allWhole) CollectCombatTrackCandidates(changedCombat);
                    CombatTrackCandidates.Value += changedCombatEntities.Count;
                    foreach (Entity entity in changedCombatEntities)
                        combatEncodingEntities.Add(entity);
                }

                int combatCount = combatEncodingEntities.Length;
                if (combatCount != 0)
                {
                    publishedCombat.ResizeUninitialized(combatCount);
                    Dependency.Complete();
                    var publishCombat = new PublishCombatChangesJob
                    {
                        Entities = combatEncodingEntities.AsArray(),
                        Whole = whole,
                        AllWhole = allWhole,
                        Published = publishedCombat.AsArray(),
                        States = GetComponentLookup<C3ReplicatedCombatState>(),
                        Identities = GetComponentLookup<WorldEntityIdentity>(true),
                        Health = GetComponentLookup<C3Health>(true),
                        Kills = GetComponentLookup<C3UnitKillCount>(true),
                        Fishing = GetComponentLookup<C3FishingBoat>(true),
                        Life = GetComponentLookup<C3LifeState>(true),
                        Combat = GetComponentLookup<C3CombatRuntime>(true),
                        Orders = GetBufferLookup<C3UnitOrder>(true),
                        Cooldowns = GetComponentLookup<C3UnitAttackCooldown>(true),
                        Squads = GetComponentLookup<C3SquadRuntime>(true),
                        Policies = GetComponentLookup<C3CombatPolicy>(true)
                    };
                    if (combatCount >= 128) publishCombat.Schedule(combatCount, 64).Complete();
                    else publishCombat.Run(combatCount);
                    new PublishCombatTracksJob
                    {
                        Published = publishedCombat.AsArray(),
                        Entities = currentEntities,
                        Facts = changedFacts,
                        Tracks = changedTracks
                    }.Run();
                }
            }

            using (PublishProjectileChangesMarker.Auto())
            {
                foreach (Entity entity in projectileEncodingEntities)
                {
                    if (EntityManager.Exists(entity) &&
                        EntityManager.HasComponent<C3ProjectileState>(entity) &&
                        EntityManager.HasComponent<C3ReplicatedProjectileState>(
                            entity))
                    {
                        C3ReplicatedProjectileState previous = EntityManager
                            .GetComponentData<C3ReplicatedProjectileState>(entity);
                        C3ReplicatedProjectileState next = new()
                        {
                            Revision = previous.Revision.Next(),
                            Tick = tick,
                            Position = EntityManager.GetComponentData<LocalTransform>(entity).Position,
                            Value = C3ReplicatedProjectileFlight.Of(
                                EntityManager.GetComponentData<C3ProjectileState>(entity))
                        };
                        EntityManager.SetComponentData(entity, next);
                        ulong entityId = EntityManager.GetComponentData<
                            WorldEntityIdentity>(entity).Id.Value;
                        Publish(
                            C3ReplicaStateRecord.ProjectileStateTrack(
                                entityId,
                                next));
                    }
                }
            }
        }

        // The server's transport's pacing; none without one.
        internal IC3SendPacing? Pacing { get; set; }

        private bool Congested(int peerId) => Pacing?.Congested(peerId) == true;

        private C3VisionSystem Vision => vision ?? throw new InvalidOperationException(
            "The server world has no vision system.");

        private readonly C3InspectionAccess inspectionAccess = new();

        // An offline mission's outcome lifts no fog: a player out keeps its
        // own sight and a decided match reveals nothing.
        internal bool MissionAlone { get; set; }

        private void RefreshInspectionAccess() => inspectionAccess.Refresh(diplomacyMasks.IsEmpty ? default :
            EntityManager.GetBuffer<C3DiplomacyMask>(diplomacyMasks.GetSingletonEntity(), true),
            World.GetExistingSystemManaged<C3MatchResultSystem>().Results, MissionAlone);

        internal void RefreshControl(int peerId)
        {
            // A connection replication has not seen yet starts afresh anyway.
            if (!peers.TryGetValue(peerId, out C3ReplicationPeer peer)) return;
            peer.NeedsLifecycleCatchUp = true;
            peer.SetRevealed(false);
            peer.ForgetSentResources();
        }

        // The owner slots whose production queues a connection may see: its
        // own slots, their diplomatic allies (neither side hostile to the
        // other), and every slot for a full spectator. A reveal lends sight,
        // not the queue. Bit n is slot n + 1.
        private ulong ProductionSlots(Entity connection) =>
            EntityManager.HasComponent<C3ConnectionPlayer>(connection)
                ? inspectionAccess.Slots(ViewControls(connection)) : 0;

        // The connection watches the whole match as a spectator does: a
        // spectator, or a player out whose mutual allies are all out too.
        // A balloon's or the result's reveal does not count.
        internal bool WatchesAsSpectator(Entity connection) =>
            EntityManager.HasComponent<C3ConnectionPlayer>(connection) && ViewControls(connection) == 0;

        private uint ViewControls(Entity connection) =>
            EntityManager.HasComponent<C3ConnectionPlayer>(connection)
                ? inspectionAccess.ViewControls(EntityManager.GetComponentData<C3ConnectionPlayer>(connection)) : 0;

        private C3ReplicaStateRecord ForPeer(C3ReplicaStateRecord record, ulong productionSlots, uint controls)
        {
            bool hasCombat = record.HasCombat || record.Kind == C3ReplicaStateRecordKind.CombatState;
            if (!hasCombat && !record.HasConstruction && record.BoardingEntityId == 0 && !record.HasPatrol)
                return record;
            uint owner = currentEntities.TryGetValue(record.EntityId, out Entity entity) &&
                EntityManager.HasComponent<WorldEntityOwner>(entity)
                    ? EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value
                    : 0;
            return ForPeer(record, owner, productionSlots, controls);
        }

        internal static C3ReplicaStateRecord ForPeer(C3ReplicaStateRecord record, uint owner,
            ulong productionSlots, uint controls) => Apply(record, Redaction(record, owner, productionSlots, controls));

        // Panel state and the ferry a unit is on its way to board go to the
        // owner, allies and spectators. Rally points and patrol routes remain
        // owner-only for playing peers.
        private static RecordVariant Redaction(in C3ReplicaStateRecord record, uint owner, ulong productionSlots,
            uint controls) => Redaction(record.HasCombat || record.Kind == C3ReplicaStateRecordKind.CombatState,
            record.HasConstruction, record.BoardingEntityId != 0, record.HasPatrol, owner, productionSlots, controls);

        private static RecordVariant Redaction(bool hasCombat, bool hasConstruction, bool boarding, bool patrolling,
            uint owner, ulong productionSlots, uint controls)
        {
            RecordVariant variant = RecordVariant.None;
            if (boarding && productionSlots != ulong.MaxValue &&
                (owner is < 1 or > 64 || (productionSlots & (1UL << (int)(owner - 1))) == 0))
                variant |= RecordVariant.WithoutBoarding;
            if (hasCombat && productionSlots != ulong.MaxValue &&
                (owner is < 1 or > 64 || (productionSlots & (1UL << (int)(owner - 1))) == 0))
                variant |= RecordVariant.WithoutKills;
            if (hasConstruction &&
                productionSlots != ulong.MaxValue &&
                (owner is < 1 or > 64 || (productionSlots & (1UL << (int)(owner - 1))) == 0))
                variant |= RecordVariant.WithoutProduction;
            if ((hasConstruction || patrolling) && controls != 0 &&
                (owner is < 1 or > 32 || (controls & (1U << (int)(owner - 1))) == 0))
                variant |= RecordVariant.WithoutRallyPoint;
            return variant;
        }

        private static C3ReplicaStateRecord Apply(C3ReplicaStateRecord record, RecordVariant variant)
        {
            if ((variant & TrackVariants) != 0)
            {
                var track = new ChangedTrack
                {
                    Combat = record.Combat, CombatFields = record.CombatFields, Activity = record.Activity
                };
                Redact(ref track, variant);
                record = record.WithTracks(track.Combat, track.CombatFields, track.Activity);
            }
            if ((variant & RecordVariant.WithoutProduction) != 0) record = record.WithoutProduction();
            if ((variant & RecordVariant.WithoutRallyPoint) != 0 && record.HasConstruction)
                record = record.WithoutRallyPoint();
            return record;
        }

        private const RecordVariant TrackVariants = RecordVariant.WholeCombat | RecordVariant.WithoutKills |
            RecordVariant.WithoutRallyPoint | RecordVariant.WithoutTarget | RecordVariant.WithoutBoarding;

        // What a variant takes from a combat state, its groups and an
        // activity. A connection whose replica missed deferred changes gets
        // every combat group; kill totals follow the inspection grant, and a
        // full state carries zero so ownership and diplomacy changes clear a
        // former viewer's replica; a patrol route stays the owner's, like a
        // rally point; a target the connection does not hold goes; and the
        // ferry a unit is on its way to board stays with the owner's team,
        // as an order's destination is the owner's.
        private static void Redact(ref ChangedTrack track, RecordVariant variant)
        {
            if ((variant & RecordVariant.WholeCombat) != 0) track.CombatFields = C3CombatFields.All;
            if ((variant & RecordVariant.WithoutKills) != 0)
            {
                track.Combat.Kills = 0;
                if (track.CombatFields != C3CombatFields.All) track.CombatFields &= ~C3CombatFields.Kills;
            }
            if ((variant & RecordVariant.WithoutRallyPoint) != 0 && track.Activity.Patrolling != 0)
            {
                track.Activity.Patrolling = 0;
                track.Activity.PatrolOrigin = default;
                track.Activity.PatrolDestination = default;
            }
            if ((variant & RecordVariant.WithoutTarget) != 0) track.Combat.TargetEntityId = 0;
            if ((variant & RecordVariant.WithoutBoarding) != 0) track.Activity.BoardingEntityId = 0;
        }

        // A connection sees what the fog groups of its control set see. A
        // spectator sees everything, as the original turns fog off for
        // spectators, and so does a group with a balloon. Once the match is
        // decided everyone does, as the original lifts a player's fog with its
        // result; but not in an offline mission (MissionAlone).
        private ulong View(Entity connection)
        {
            if (!EntityManager.HasComponent<C3ConnectionPlayer>(connection))
            {
                return 0;
            }

            if (SystemAPI.TryGetSingleton(out C3MatchTime time) && time.IsEditing != 0) return ulong.MaxValue;
            if (!MissionAlone && World.GetExistingSystemManaged<C3MatchResultSystem>().IsFinished) return ulong.MaxValue;

            uint slots = ViewControls(connection);
            if (slots == 0)
            {
                return ulong.MaxValue;
            }

            ulong view = 0;
            for (; slots != 0; slots &= slots - 1)
            {
                int team = Vision.TeamOf((uint)math.tzcnt(slots) + 1);
                if (team >= 0) view |= 1UL << team;
            }

            return (view & Vision.RevealedTeams) != 0 ? ulong.MaxValue : view;
        }

        // A connection learns only the targets it holds:
        // combat state naming a target it does not hold goes without the
        // target, as event ids do. The attacker's next combat change names
        // the target again once it is held.
        private static void HideTargets(List<C3ReplicaStateRecord> records, NativeHashSet<ulong> held)
        {
            for (int index = 0; index < records.Count; index++)
            {
                C3ReplicaStateRecord record = records[index];
                if (HasCombatTarget(record) && !held.Contains(record.Combat.TargetEntityId))
                {
                    records[index] = Apply(record, RecordVariant.WithoutTarget);
                }
            }
        }

        private static bool HasCombatTarget(in C3ReplicaStateRecord record) =>
            (record.HasCombat || record.Kind == C3ReplicaStateRecordKind.CombatState) &&
            record.Combat.TargetEntityId != 0;

        private bool InInterest(Entity entity, ulong view) =>
            (Vision.InterestTeams(entity) & view) != 0;

        private void AppendEvent(C3ReplicatedEvent value)
        {
            if (nextEventSequence == ulong.MaxValue)
            {
                throw new InvalidOperationException(
                    "The replicated event sequence space is exhausted.");
            }

            value.Sequence = nextEventSequence++;
            changedEvents.Add(value);
        }

        // A batch sends each event's tick as its advance on the previous one,
        // yet a death carries the tick its kill was requested on, which can
        // precede the pass's other events. They are numbered again in tick
        // order, ties kept in collection order.
        private struct EventTickOrder : IComparer<C3ReplicatedEvent>
        {
            public readonly int Compare(C3ReplicatedEvent a, C3ReplicatedEvent b) => a.Tick != b.Tick
                ? a.Tick.CompareTo(b.Tick)
                : a.Sequence.CompareTo(b.Sequence);
        }

        private void OrderEventsByTick(ulong firstSequence)
        {
            bool ordered = true;
            for (int index = 1; index < changedEvents.Length && ordered; index++)
                ordered = changedEvents[index].Tick >= changedEvents[index - 1].Tick;
            if (ordered) return;

            changedEvents.Sort(new EventTickOrder());
            for (int index = 0; index < changedEvents.Length; index++)
            {
                C3ReplicatedEvent value = changedEvents[index];
                value.Sequence = firstSequence + (ulong)index;
                changedEvents[index] = value;
            }
        }

        private void PublishNavigationObstacleChanges()
        {
            using NativeArray<Entity> entities = dirtyNavigationObstacles
                .ToEntityArray(
                Allocator.Temp);
            foreach (Entity entity in entities)
            {
                ulong entityId = EntityManager.GetComponentData<
                    WorldEntityIdentity>(entity).Id.Value;
                C3NavigationObstacle obstacle = EntityManager.GetComponentData<
                    C3NavigationObstacle>(entity);
                DynamicBuffer<C3NavigationObstacleCell> cells =
                    EntityManager.GetBuffer<C3NavigationObstacleCell>(entity);
                C3ReplicatedNavigationObstacleState current =
                    C3ServerReplicaStateEncoder.CreateNavigationObstacleState(obstacle, cells);
                if (!EntityManager.HasComponent<C3PublishedNavigationObstacle>(entity))
                    EntityManager.AddComponent<C3PublishedNavigationObstacle>(entity);
                Publish(
                    C3ReplicaStateRecord.NavigationObstacleState(
                        entityId,
                        current));
                EntityManager.SetComponentEnabled<
                    C3NavigationObstacleReplication>(entity, false);
            }

            using NativeArray<Entity> removed = removedNavigationObstacles.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in removed)
            {
                Publish(C3ReplicaStateRecord.NavigationObstacleState(
                    EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                    new C3ReplicatedNavigationObstacleState(false, 0, Array.Empty<int2>())));
                EntityManager.RemoveComponent<C3PublishedNavigationObstacle>(entity);
            }
        }

        private void SendLiveStateFrames(
            NativeArray<Entity> entities,
            C3SimulationClock clock,
            bool publishClock,
            bool entitiesChanged)
        {
            foreach (C3ReplicationPeer peer in peers.Values)
            {
                if (peer.Snapshot is not { } pending)
                {
                    // An obstacle cannot be removed and restamped before navigation settles.
                    if (peer.SnapshotTracks is { } tracks)
                        foreach (C3ReplicaStateRecord record in changedStateRecords)
                            tracks.Remove((record.EntityId, record.Kind));
                    continue;
                }
                foreach (C3ReplicaStateRecord record in changedStateRecords)
                {
                    if (record.Kind is not (C3ReplicaStateRecordKind.UnitCargo or
                        C3ReplicaStateRecordKind.SurfaceResourceState or C3ReplicaStateRecordKind.FieldGrowthState or
                        C3ReplicaStateRecordKind.NavigationObstacle)) continue;
                    // This tick's new baselines already hold this tick's values.
                    if (pending.RecordIndices.TryGetValue(record.EntityId, out int index) && index < pending.CatchUpRecordCount)
                        (peer.SnapshotTracks ??= new())[(record.EntityId, record.Kind)] = record;
                }
            }

            if (readyConnections.IsEmpty)
            {
                return;
            }

            ReceiveAcks();
            ExpireDatagrams(clock.Tick, clock.TicksPerSecond);
            ScheduleEventBatches(clock.TicksPerSecond);
            frames.BeginTick();
            spawnRecords.Clear();
            using (PublishFactsMarker.Auto())
            {
                PlaceChangedRecordFacts();
                EncodePublishedMovements();
            }
            using NativeArray<Entity> connectionEntities =
                readyConnections.ToEntityArray(Allocator.Temp);
            foreach (Entity connectionEntity in connectionEntities)
            {
                C3NetworkConnection connection = EntityManager
                    .GetComponentData<C3NetworkConnection>(connectionEntity);
                int peerId = connection.PeerId;
                C3ReplicationPeer peer = peers[peerId];
                NativeHashSet<ulong> knownEntities = peer.Known;

                ulong view = View(connectionEntity);
                // Defeat and diplomacy both change it mid-match.
                ulong productionSlots = ProductionSlots(connectionEntity);
                uint controls = ViewControls(connectionEntity);
                bool productionSlotsChanged =
                    peer.ProductionSlots is { } previousProductionSlots &&
                    previousProductionSlots != productionSlots;
                peer.ProductionSlots = productionSlots;
                bool viewChanged = peer.View != view;
                peer.View = view;
                // The cheats' fog toggle takes a reveal back too.
                if (peer.SetRevealed(view == ulong.MaxValue))
                {
                    C3ServerReplicationPacketWriter.SendFogRevealed(EntityManager, peerId, view == ulong.MaxValue);
                }
                bool congested = Congested(peerId);
                int ownRecords;
                using (PreparePeerStateMarker.Auto())
                {
                    peerStateRecords.Clear();
                    bool catchUp = peer.NeedsLifecycleCatchUp;
                    peer.NeedsLifecycleCatchUp = false;
                    // A congested joiner catches up through refreshes instead.
                    bool refreshesCatchUp = catchUp && congested;
                    if (refreshesCatchUp)
                    {
                        // Keys went on while the snapshot spanned ticks.
                        NativeHashSet<ulong> stale = peer.Stale;
                        NativeHashSet<ulong> pathStale = peer.PathStale;
                        foreach (ulong id in knownEntities)
                        {
                            stale.Add(id);
                            pathStale.Add(id);
                        }
                    }

                    if (catchUp && !refreshesCatchUp || productionSlotsChanged)
                        AppendCombatCatchUp(entities, knownEntities);
                    if (catchUp && !refreshesCatchUp) AppendMovementCatchUp(knownEntities);
                    if (catchUp || productionSlotsChanged)
                    {
                        AppendProductionCatchUp(entities, knownEntities, clock.Tick);
                    }
                    if (catchUp || viewChanged)
                    {
                        AppendLifecycleRecords(entities, knownEntities, view, peer, clock.Tick);
                    }
                    else
                    {
                        if (entitiesChanged)
                            AppendMembershipChanges(knownEntities, view, peer, clock.Tick, congested);
                        AppendInterestChanges(knownEntities, view, peer, clock.Tick, congested);
                    }
                    if (catchUp) AppendSnapshotTrackCatchUp(peer, view, knownEntities);
                    AppendRespawns(knownEntities, view, peer, clock.Tick);
                    if (viewChanged || Vision.Flips.Length != 0) AppendSightedFields(peer, view, knownEntities);
                    ownRecords = peerStateRecords.Count;
                    sharedEntries.Clear();
                    new SelectSharedEntriesJob
                    {
                        Facts = changedFacts.AsArray(),
                        Known = knownEntities,
                        Stale = peer.Stale,
                        Fogged = peer.Fogged,
                        Congested = congested,
                        View = view,
                        ProductionSlots = productionSlots,
                        Controls = controls,
                        Entries = sharedEntries
                    }.Run();
                    if (!congested)
                    {
                        AppendRefreshes(peer, knownEntities);
                        AppendLostWalkers(peer, knownEntities);
                    }
                    for (int index = 0; index < peerStateRecords.Count; index++)
                        peerStateRecords[index] = ForPeer(peerStateRecords[index], productionSlots, controls);
                }

                HideTargets(peerStateRecords, knownEntities);
                // A network connection gets its latest-value tracks as
                // datagrams; in-process and recording peers get every record
                // in the reliable frames.
                bool datagrams = Pacing?.Paces(peerId) == true;
                datagramRecords.Clear();
                if (peerStateRecords.Count != 0 || sharedEntries.Length != 0 || publishClock)
                {
                    using (SendStateFrameMarker.Auto())
                    {
                        // The connection's own records, then the published
                        // ones it gets, then its refreshes.
                        frames.BeginFrame();
                        AddLocalRecords(0, ownRecords, datagrams);
                        AddSharedEntries(datagrams);
                        AddLocalRecords(ownRecords, peerStateRecords.Count, datagrams);
                        using (BatchStateMarker.Auto())
                        {
                            frames.Send(EntityManager, peerId, C3NetworkPacketKind.ReplicationFrame,
                                C3ReplicationProtocol.MaximumRecordsPerBatch, clock.Tick, clock.TicksPerSecond,
                                sendEmpty: true);
                        }
                    }
                }
                using (FilterMovementsMarker.Auto())
                    FilterPeerMovements(view, peer, knownEntities, congested, datagrams);
                if (datagrams)
                {
                    using (SendMovementFrameMarker.Auto())
                    {
                        SendDatagrams(peer, clock.Tick, clock.TicksPerSecond);
                    }
                }
                else if (frames.Count != 0)
                {
                    using (SendMovementFrameMarker.Auto())
                    {
                        frames.Send(EntityManager, peerId, C3NetworkPacketKind.MovementFrame,
                            C3ReplicationProtocol.MaximumMovementKeysPerBatch, clock.Tick, clock.TicksPerSecond,
                            sendEmpty: false);
                    }
                }
            }
        }

        // The tracks a datagram carries: their latest value replaces what a
        // lost one held (C3StateDatagram).
        private static bool InDatagram(C3ReplicaStateRecordKind kind) =>
            kind is C3ReplicaStateRecordKind.UnitActivity or C3ReplicaStateRecordKind.CombatState;

        private void AddLocalRecords(int first, int end, bool datagrams)
        {
            for (int index = first; index < end; index++)
            {
                if (datagrams && InDatagram(peerStateRecords[index].Kind))
                {
                    datagramRecords.Add(new int2(-1, index));
                    continue;
                }

                int start = frames.Local.Length;
                peerStateRecords[index].Marshal(ref frames.Local);
                frames.AddLocal(start);
            }
        }

        // The datagram records the frame passed over, as items: a local one
        // by its place in peerStateRecords, a shared one by its encoding.
        private void AddDatagramRecords()
        {
            foreach (int2 record in datagramRecords)
            {
                if (record.x >= 0)
                {
                    frames.AddSharedItem(datagramEncodings[record.x], C3StateDatagram.Record,
                        changedFacts[record.y].EntityId);
                    continue;
                }

                int start = frames.Local.Length;
                peerStateRecords[record.y].Marshal(ref frames.Local);
                frames.AddLocalItem(start, C3StateDatagram.Record, peerStateRecords[record.y].EntityId);
            }
        }

        // The encodings of the connection's shared entries; the ones a
        // connection is the first to need this tick are encoded here.
        private void AddSharedEntries(bool datagrams)
        {
            sharedEncodings.Clear();
            missingEncodings.Clear();
            using ProfilerMarker.AutoScope encodeScope = EncodeStateMarker.Auto();
            new ResolveEncodingsJob
            {
                Entries = sharedEntries.AsArray(),
                Facts = changedFacts.AsArray(),
                Tracks = changedTracks.AsArray(),
                ChangedEncodings = changedEncodings.AsArray(),
                Pass = encodingPass,
                Writer = frames.Shared,
                Encodings = sharedEncodings,
                Missing = missingEncodings
            }.Run();
            foreach (int2 missing in missingEncodings)
            {
                sharedEncodings[missing.y] = ChangedEncoding(missing.x / RecordVariants,
                    (RecordVariant)(missing.x % RecordVariants));
            }

            if (!datagrams)
            {
                frames.AddShared(sharedEncodings.AsArray());
                return;
            }

            datagramEncodings.Clear();
            for (int index = 0; index < sharedEntries.Length; index++)
            {
                int fact = sharedEntries[index].Index;
                if (!InDatagram(changedFacts[fact].Kind))
                {
                    frames.AddShared(sharedEncodings[index]);
                    continue;
                }

                datagramRecords.Add(new int2(datagramEncodings.Length, fact));
                datagramEncodings.Add(sharedEncodings[index]);
            }
        }

        // A published record a connection gets, in its variant.
        private struct SharedEntry
        {
            public int Index;
            public RecordVariant Variant;
        }

        // Per connection, in published order: interest (the records of
        // entities it holds), redaction of kills, production, rally points
        // and boarding ferries, deferral while congested, and a target it does not hold
        // left out.
        [BurstCompile]
        private struct SelectSharedEntriesJob : IJob
        {
            [ReadOnly] public NativeArray<ChangedRecordFacts> Facts;
            [ReadOnly] public NativeHashSet<ulong> Known;
            public NativeHashSet<ulong> Stale;
            public NativeHashSet<ulong> Fogged;
            public bool Congested;
            public ulong View;
            public ulong ProductionSlots;
            public uint Controls;
            public NativeList<SharedEntry> Entries;

            public void Execute()
            {
                for (int index = 0; index < Facts.Length; index++)
                {
                    ChangedRecordFacts facts = Facts[index];
                    RecordVariant variant = Redaction(facts.HasCombat, facts.HasConstruction, facts.Boarding,
                        facts.Patrolling, facts.Owner, ProductionSlots, Controls);
                    C3CombatFields fields = facts.CombatFields;
                    if ((variant & RecordVariant.WithoutKills) != 0 && fields != C3CombatFields.All)
                        fields &= ~C3CombatFields.Kills;
                    if (facts.Kind == C3ReplicaStateRecordKind.CombatState && fields == 0 ||
                        !Known.Contains(facts.EntityId) || Defers(facts, ref variant))
                        continue;
                    if (View != ulong.MaxValue && (facts.SeenBy & View) == 0)
                    {
                        Fogged.Add(facts.EntityId);
                        continue;
                    }
                    if (facts.CombatTarget != 0 && !Known.Contains(facts.CombatTarget))
                        variant |= RecordVariant.WithoutTarget;
                    Entries.Add(new SharedEntry { Index = index, Variant = variant });
                }
            }

            // Whether a live record waits, while the connection's link is
            // congested, for a refresh once it is not. A combat change that goes to a connection with
            // deferred changes carries the whole state: its groups are over a
            // baseline the connection lacks.
            private bool Defers(in ChangedRecordFacts facts, ref RecordVariant variant)
            {
                bool deferrable = facts.Kind switch
                {
                    C3ReplicaStateRecordKind.UnitActivity => true,
                    C3ReplicaStateRecordKind.CombatState =>
                        (facts.CombatFields & (C3CombatFields.Life | C3CombatFields.Squad)) == 0,
                    _ => false
                };
                if (!deferrable || !facts.HasPosition || !Congested)
                {
                    if (facts.Kind == C3ReplicaStateRecordKind.CombatState &&
                        facts.CombatFields != C3CombatFields.All && Stale.Contains(facts.EntityId))
                        variant |= RecordVariant.WholeCombat;
                    return false;
                }

                Stale.Add(facts.EntityId);
                return true;
            }
        }

        // A slot (record index * RecordVariants + variant) per entry. One not
        // yet encoded this pass is encoded here when it is a combat or
        // activity track, the bulk of a busy tick; any other goes to Missing
        // with its entry's place.
        [BurstCompile]
        private struct ResolveEncodingsJob : IJob
        {
            [ReadOnly] public NativeArray<SharedEntry> Entries;
            [ReadOnly] public NativeArray<ChangedRecordFacts> Facts;
            [ReadOnly] public NativeArray<ChangedTrack> Tracks;
            public NativeArray<int3> ChangedEncodings;
            public int Pass;
            public C3WireWriter Writer;
            public NativeList<int2> Encodings;
            public NativeList<int2> Missing;

            public void Execute()
            {
                Encodings.ResizeUninitialized(Entries.Length);
                for (int index = 0; index < Entries.Length; index++)
                {
                    SharedEntry entry = Entries[index];
                    int slot = entry.Index * RecordVariants + (int)entry.Variant;
                    int3 encoding = ChangedEncodings[slot];
                    if (encoding.z != Pass)
                    {
                        int start = Writer.Length;
                        if (!TryEncode(Facts[entry.Index], Tracks[entry.Index], entry.Variant))
                        {
                            Missing.Add(new int2(slot, index));
                            continue;
                        }

                        ChangedEncodings[slot] = encoding = new int3(start, Writer.Length - start, Pass);
                    }

                    Encodings[index] = encoding.xy;
                }
            }

            // The variant of a combat or activity track, as Apply and the
            // record's Marshal make it.
            private bool TryEncode(ChangedRecordFacts facts, ChangedTrack track, RecordVariant variant)
            {
                Redact(ref track, variant);
                switch (facts.Kind)
                {
                    case C3ReplicaStateRecordKind.CombatState:
                        C3ReplicaStateRecord.MarshalCombatState(ref Writer, facts.EntityId, track.Combat,
                            track.CombatFields);
                        return true;
                    case C3ReplicaStateRecordKind.UnitActivity:
                        C3ReplicaStateRecord.MarshalUnitActivity(ref Writer, facts.EntityId, track.Activity);
                        return true;
                    default:
                        return false;
                }
            }
        }

        // How a connection's copy of a published record differs from it.
        [Flags]
        private enum RecordVariant : byte
        {
            None = 0,
            WithoutKills = 1,
            WithoutProduction = 2,
            // Every combat group, for a connection whose replica missed
            // deferred changes.
            WholeCombat = 4,
            WithoutTarget = 8,
            WithoutRallyPoint = 16,
            WithoutBoarding = 32
        }

        private const int RecordVariants = 64;

        // What every connection's copy of a changed record depends on, read
        // once a tick rather than once a connection; the record itself is
        // copied only to be encoded.
        private struct ChangedRecordFacts
        {
            // Its record in changedStateRecords; -1 for a combat or activity
            // track published without one (ChangedTrack).
            public int Record;
            public Entity Entity;
            public ulong EntityId;
            public C3ReplicaStateRecordKind Kind;
            public C3CombatFields CombatFields;
            public bool HasCombat;
            public bool HasConstruction;
            // The record names a ferry its unit is on its way to board.
            public bool Boarding;
            // The record carries an owner-only patrol route.
            public bool Patrolling;
            public uint Owner;
            public bool HasPosition;
            // The combat target the record names, zero for none.
            public ulong CombatTarget;
            // The fog groups that see the record's change: all, but for a
            // field's crop, which is public yet shown only while seen.
            public ulong SeenBy;
        }

        // A changed combat or activity record's track, for encoding without
        // the record.
        private struct ChangedTrack
        {
            public C3ReplicatedCombatState Combat;
            public C3CombatFields CombatFields;
            public C3ReplicatedUnitActivityStep Activity;
        }

        // A record every connection may get this tick, in published order.
        private void Publish(C3ReplicaStateRecord record)
        {
            changedTracks.Add(record.Kind switch
            {
                C3ReplicaStateRecordKind.CombatState => new ChangedTrack
                {
                    Combat = record.Combat, CombatFields = record.CombatFields
                },
                C3ReplicaStateRecordKind.UnitActivity => new ChangedTrack { Activity = record.Activity },
                _ => default
            });
            ChangedRecordFacts facts = new()
            {
                Record = changedStateRecords.Count,
                EntityId = record.EntityId,
                Kind = record.Kind,
                CombatFields = record.CombatFields,
                HasCombat = record.HasCombat || record.Kind == C3ReplicaStateRecordKind.CombatState,
                HasConstruction = record.HasConstruction,
                Boarding = record.BoardingEntityId != 0,
                Patrolling = record.HasPatrol,
                CombatTarget = HasCombatTarget(record) ? record.Combat.TargetEntityId : 0,
                SeenBy = ulong.MaxValue
            };
            currentEntities.TryGetValue(record.EntityId, out facts.Entity);
            if (record.Kind is C3ReplicaStateRecordKind.FieldGrowthState or
                    C3ReplicaStateRecordKind.SurfaceResourceState &&
                EntityManager.HasComponent<C3FieldGrowth>(facts.Entity))
                facts.SeenBy = SeenBy(facts.Entity);
            changedFacts.Add(facts);
            changedStateRecords.Add(record);
        }

        // The activity tracks of a pass, published as Publish publishes a
        // UnitActivity record, without the record.
        [BurstCompile]
        private struct PublishActivityTracksJob : IJob
        {
            [ReadOnly] public NativeArray<PublishedActivity> Published;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> Entities;
            public NativeList<ChangedRecordFacts> Facts;
            public NativeList<ChangedTrack> Tracks;

            public void Execute()
            {
                foreach (PublishedActivity activity in Published)
                {
                    if (!activity.Valid) continue;
                    var facts = new ChangedRecordFacts
                    {
                        Record = -1,
                        EntityId = activity.EntityId,
                        Kind = C3ReplicaStateRecordKind.UnitActivity,
                        CombatFields = C3CombatFields.All,
                        Boarding = activity.State.BoardingEntityId != 0,
                        Patrolling = activity.State.Patrolling != 0,
                        SeenBy = ulong.MaxValue
                    };
                    Entities.TryGetValue(activity.EntityId, out facts.Entity);
                    Facts.Add(facts);
                    Tracks.Add(new ChangedTrack { Activity = activity.State });
                }
            }
        }

        // The combat tracks of a pass, published as Publish publishes a
        // CombatState record, without the record.
        [BurstCompile]
        private struct PublishCombatTracksJob : IJob
        {
            [ReadOnly] public NativeArray<PublishedCombat> Published;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> Entities;
            public NativeList<ChangedRecordFacts> Facts;
            public NativeList<ChangedTrack> Tracks;

            public void Execute()
            {
                foreach (PublishedCombat combat in Published)
                {
                    if (!combat.Valid) continue;
                    var facts = new ChangedRecordFacts
                    {
                        Record = -1,
                        EntityId = combat.EntityId,
                        Kind = C3ReplicaStateRecordKind.CombatState,
                        CombatFields = combat.Fields,
                        HasCombat = true,
                        CombatTarget = combat.State.TargetEntityId,
                        SeenBy = ulong.MaxValue
                    };
                    Entities.TryGetValue(combat.EntityId, out facts.Entity);
                    Facts.Add(facts);
                    Tracks.Add(new ChangedTrack { Combat = combat.State, CombatFields = combat.Fields });
                }
            }
        }

        private void PlaceChangedRecordFacts()
        {
            var placeFacts = new PlaceFactsJob
            {
                Facts = changedFacts.AsArray(),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Transforms = GetComponentLookup<LocalTransform>(true)
            };
            if (changedFacts.Length >= 128) placeFacts.Schedule(changedFacts.Length, 64).Complete();
            else placeFacts.Run(changedFacts.Length);

            int slots = changedFacts.Length * RecordVariants;
            // Grown slots are zeroed, and pass 0 is never current.
            encodingPass++;
            if (changedEncodings.Length < slots) changedEncodings.Resize(slots, NativeArrayOptions.ClearMemory);
        }

        [BurstCompile]
        private struct PlaceFactsJob : IJobParallelFor
        {
            public NativeArray<ChangedRecordFacts> Facts;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;

            public void Execute(int index)
            {
                ChangedRecordFacts facts = Facts[index];
                if (Owners.TryGetComponent(facts.Entity, out WorldEntityOwner owner))
                    facts.Owner = owner.SlotId.Value;
                facts.HasPosition = Transforms.HasComponent(facts.Entity);

                Facts[index] = facts;
            }
        }

        private int2 ChangedEncoding(int index, RecordVariant variant)
        {
            int slot = index * RecordVariants + (int)variant;
            if (changedEncodings[slot].z != encodingPass)
            {
                int start = frames.Shared.Length;
                Apply(changedStateRecords[changedFacts[index].Record], variant).Marshal(ref frames.Shared);
                changedEncodings[slot] = new int3(start, frames.Shared.Length - start, encodingPass);
            }

            return changedEncodings[slot].xy;
        }

        // A congested connection takes on no new projectile: it is only a
        // look, and gone before the link drains.
        private bool SkipsSpawn(Entity entity, bool congested) =>
            congested && EntityManager.HasComponent<C3ProjectileState>(entity);

        private void AppendMembershipChanges(NativeHashSet<ulong> knownEntities, ulong view, C3ReplicationPeer peer, ulong tick,
            bool congested)
        {
            foreach (ulong id in removedReplicationIds)
            {
                if (!knownEntities.Remove(id)) continue;
                peerStateRecords.Add(C3ReplicaStateRecord.Despawn(id));
                peer.ForgetStale(id);
            }
            foreach (Entity entity in addedReplicationMembers)
            {
                ulong id = replicationMembers[entity];
                if (InInterest(entity, view) && !SkipsSpawn(entity, congested) && knownEntities.Add(id))
                    peerStateRecords.Add(LiveSpawnRecord(entity, tick));
            }
        }

        // Entities whose spawn changed in place: the editor moved them
        // (C3ObjectEditAuthority) or a mission changed whether they can be
        // selected. No record carries either to a standing replica, so each
        // peer that knows one has it despawned and spawned again, as it now
        // stands, on the next send.
        private readonly HashSet<Entity> respawns = new();

        internal void Respawn(Entity entity)
        {
            respawns.Add(entity);
            if (!movementPublicationIndex.TryGetValue(entity, out int slot)) return;
            // A walker's spawn carries its published state, not its transform.
            C3MovementPublication publication = movementPublications[slot];
            LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(entity);
            publication.State = new C3MovementState { Position = transform.Position, Rotation = transform.Rotation };
            publication.Key.State = publication.State;
            publication.PathRevision = 0;
            publication.SentPath.Clear();
            movementPublications[slot] = publication;
        }

        private void AppendRespawns(NativeHashSet<ulong> knownEntities, ulong view, C3ReplicationPeer peer, ulong tick)
        {
            foreach (Entity entity in respawns)
            {
                if (!replicationMembers.TryGetValue(entity, out ulong id) || !knownEntities.Remove(id)) continue;
                peerStateRecords.Add(C3ReplicaStateRecord.Despawn(id));
                peer.ForgetStale(id);
                if (InInterest(entity, view) && knownEntities.Add(id)) peerStateRecords.Add(LiveSpawnRecord(entity, tick));
            }
        }

        // A spawn going to several connections in one pass is built once.
        private C3ReplicaStateRecord LiveSpawnRecord(Entity entity, ulong tick)
        {
            if (!spawnRecords.TryGetValue(entity, out C3ReplicaStateRecord record))
                spawnRecords.Add(entity, record = SpawnRecord(entity, tick));
            return record;
        }

        // Entering interest sends the current baseline and tracks, exactly as
        // a joining client gets them; leaving removes only the replica.
        private void AppendInterestChanges(NativeHashSet<ulong> knownEntities, ulong view, C3ReplicationPeer peer, ulong tick,
            bool congested)
        {
            foreach (C3VisionChange change in Vision.Changes)
            {
                if (((change.Previous ^ change.Current) & view) == 0 ||
                    !replicationMembers.TryGetValue(change.Entity, out ulong id))
                {
                    continue;
                }

                if (InInterest(change.Entity, view))
                {
                    if (!SkipsSpawn(change.Entity, congested) && knownEntities.Add(id))
                        peerStateRecords.Add(LiveSpawnRecord(change.Entity, tick));
                }
                else if (knownEntities.Remove(id))
                {
                    peerStateRecords.Add(C3ReplicaStateRecord.LeaveInterest(id));
                    peer.ForgetStale(id);
                }
            }
        }

        private void AppendLifecycleRecords(
            NativeArray<Entity> entities,
            NativeHashSet<ulong> knownEntities,
            ulong view,
            C3ReplicationPeer peer,
            ulong tick)
        {
            using var scope = LifecycleCatchUpMarker.Auto();
            removedEntityIds.Clear();
            foreach (ulong knownEntityId in knownEntities)
            {
                if (!currentEntities.TryGetValue(knownEntityId, out Entity known))
                {
                    peerStateRecords.Add(
                        C3ReplicaStateRecord.Despawn(knownEntityId));
                    removedEntityIds.Add(knownEntityId);
                }
                else if (!InInterest(known, view))
                {
                    peerStateRecords.Add(
                        C3ReplicaStateRecord.LeaveInterest(knownEntityId));
                    removedEntityIds.Add(knownEntityId);
                }
            }

            foreach (ulong entityId in removedEntityIds)
            {
                knownEntities.Remove(entityId);
                peer.ForgetStale(entityId);
            }

            foreach (Entity entity in entities)
            {
                ulong entityId = EntityManager.GetComponentData<
                    WorldEntityIdentity>(entity).Id.Value;
                if (InInterest(entity, view) && knownEntities.Add(entityId))
                {
                    peerStateRecords.Add(LiveSpawnRecord(entity, tick));
                }
            }
        }

        private void AppendSnapshotTrackCatchUp(C3ReplicationPeer peer, ulong view, NativeHashSet<ulong> knownEntities)
        {
            if (peer.SnapshotTracks is not { } tracks) return;
            foreach (C3ReplicaStateRecord record in tracks.Values)
            {
                if (!knownEntities.Contains(record.EntityId) || !currentEntities.TryGetValue(record.EntityId, out Entity entity) ||
                    !InInterest(entity, view))
                    continue;
                if (record.Kind is C3ReplicaStateRecordKind.FieldGrowthState or C3ReplicaStateRecordKind.SurfaceResourceState &&
                    EntityManager.HasComponent<C3FieldGrowth>(entity) && view != ulong.MaxValue && (SeenBy(entity) & view) == 0)
                {
                    peer.Fogged.Add(record.EntityId);
                    continue;
                }
                peerStateRecords.Add(record);
            }
            peer.SnapshotTracks = null;
        }

        // Live production records carry the queue only when it changes, so a
        // known producer whose queue changed during the snapshot, or whose
        // queue the peer was just entitled to, would otherwise stay stale
        // until its next queue change. An empty queue clears the replica's.
        private void AppendProductionCatchUp(
            NativeArray<Entity> entities,
            NativeHashSet<ulong> knownEntities,
            ulong tick)
        {
            using var scope = ProductionCatchUpMarker.Auto();
            foreach (Entity entity in entities)
            {
                if (!EntityManager.HasComponent<C3ConstructionSite>(entity))
                {
                    continue;
                }

                ulong entityId = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
                if (knownEntities.Contains(entityId))
                {
                    peerStateRecords.Add(C3ReplicaStateRecord.ConstructionState(
                        entityId,
                        StateEncoder.JoinConstructionState(entity, tick)));
                }
            }
        }

        private void AppendCombatCatchUp(
            NativeArray<Entity> entities,
            NativeHashSet<ulong> knownEntities)
        {
            using var scope = CombatCatchUpMarker.Auto();
            using var states = new NativeArray<CatchUpState>(entities.Length, Allocator.TempJob,
                NativeArrayOptions.UninitializedMemory);
            Dependency.Complete();
            var read = new ReadCatchUpStatesJob
            {
                Entities = entities,
                Known = knownEntities,
                Identities = GetComponentLookup<WorldEntityIdentity>(true),
                Combat = GetComponentLookup<C3ReplicatedCombatState>(true),
                Activities = GetComponentLookup<C3ReplicatedUnitActivityStep>(true),
                Projectiles = GetComponentLookup<C3ReplicatedProjectileState>(true),
                Ownership = GetComponentLookup<C3ReplicatedOwnershipState>(true),
                States = states
            };
            if (entities.Length >= 128) read.Schedule(entities.Length, 128).Complete();
            else read.Run(entities.Length);

            int added = 0;
            foreach (CatchUpState state in states)
                added += (state.HasCombat ? 1 : 0) + (state.HasActivity ? 1 : 0) +
                    (state.HasProjectile ? 1 : 0) + (state.HasOwnership ? 1 : 0);
            peerStateRecords.Capacity = math.max(peerStateRecords.Capacity, peerStateRecords.Count + added);

            // Snapshot batches span ticks. Replay current durable tracks before
            // live changes so a transition during bootstrap cannot be lost.
            foreach (CatchUpState state in states)
            {
                if (state.HasCombat)
                    peerStateRecords.Add(C3ReplicaStateRecord.CombatStateTrack(
                        state.EntityId, state.Combat));
                if (state.HasActivity)
                    peerStateRecords.Add(C3ReplicaStateRecord.UnitActivityTrack(
                        state.EntityId, state.Activity));
                if (state.HasProjectile)
                    peerStateRecords.Add(C3ReplicaStateRecord.ProjectileStateTrack(
                        state.EntityId, state.Projectile));
                if (state.HasOwnership)
                    peerStateRecords.Add(C3ReplicaStateRecord.OwnershipState(
                        state.EntityId, state.Ownership));
            }
        }

        private struct CatchUpState
        {
            public ulong EntityId;
            public bool HasCombat, HasActivity, HasProjectile, HasOwnership;
            public C3ReplicatedCombatState Combat;
            public C3ReplicatedUnitActivityStep Activity;
            public C3ReplicatedProjectileState Projectile;
            public C3ReplicatedOwnershipState Ownership;
        }

        [BurstCompile]
        private struct ReadCatchUpStatesJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            [ReadOnly] public NativeHashSet<ulong> Known;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<C3ReplicatedCombatState> Combat;
            [ReadOnly] public ComponentLookup<C3ReplicatedUnitActivityStep> Activities;
            [ReadOnly] public ComponentLookup<C3ReplicatedProjectileState> Projectiles;
            [ReadOnly] public ComponentLookup<C3ReplicatedOwnershipState> Ownership;
            [WriteOnly] public NativeArray<CatchUpState> States;

            public void Execute(int index)
            {
                Entity entity = Entities[index];
                var state = new CatchUpState { EntityId = Identities[entity].Id.Value };
                if (Known.Contains(state.EntityId))
                {
                    state.HasCombat = Combat.TryGetComponent(entity, out state.Combat);
                    state.HasActivity = state.HasCombat && Activities.TryGetComponent(entity, out state.Activity);
                    state.HasProjectile = Projectiles.TryGetComponent(entity, out state.Projectile);
                    state.HasOwnership = Ownership.TryGetComponent(entity, out state.Ownership);
                }
                States[index] = state;
            }
        }

        // Each connection's event batches are filtered and encoded on its
        // own worker while the state frames go out, and queued after them
        // in connection order (SendEventBatches).
        private void ScheduleEventBatches(ushort ticksPerSecond)
        {
            eventBatches.Clear();
            if (changedEvents.Length == 0) return;

            using NativeArray<Entity> connections = readyConnections.ToEntityArray(Allocator.Temp);
            eventInterests.ResizeUninitialized(changedEvents.Length);
            NativeArray<byte> teamBySlot = Vision.TeamBySlot;
            bool noTeams = !teamBySlot.IsCreated;
            if (noTeams) teamBySlot = new NativeArray<byte>(0, Allocator.TempJob);
            var interests = new CollectEventInterestsJob
            {
                Events = changedEvents.AsArray(),
                Interests = eventInterests.AsArray(),
                Entities = currentEntities,
                Vision = Vision.Entries,
                Grid = Vision.Grid,
                TeamBySlot = teamBySlot,
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Transforms = GetComponentLookup<LocalTransform>(true)
            };
            // It reads components, which the frames' packets change.
            interests.Schedule(changedEvents.Length, 256, Dependency).Complete();
            if (noTeams) teamBySlot.Dispose();

            foreach (Entity connectionEntity in connections)
            {
                C3ReplicationPeer peer = peers[EntityManager.GetComponentData<C3NetworkConnection>(connectionEntity).PeerId];
                var batches = new EventBatches { Peer = peer };
                batches.Encoding = new EncodePeerEventsJob
                {
                    Events = changedEvents.AsArray(),
                    Interests = eventInterests.AsArray(),
                    View = View(connectionEntity),
                    Controls = EntityManager.HasComponent<C3ConnectionPlayer>(connectionEntity)
                        ? EntityManager.GetComponentData<C3ConnectionPlayer>(connectionEntity).Controls.Mask
                        : 0,
                    Congested = Congested(peer.PeerId),
                    TicksPerSecond = ticksPerSecond,
                    Alarm = peer.OwnAttackAlarm,
                    Shown = peer.ShownEvents,
                    Writer = peer.EventBytes,
                    Ends = peer.EventBatchEnds
                }.Schedule();
                eventBatches.Add(batches);
            }
        }

        private void SendEventBatches()
        {
            try
            {
                foreach (EventBatches batches in eventBatches)
                {
                    batches.Encoding.Complete();
                    C3ReplicationPeer peer = batches.Peer;
                    using NativeArray<int2> ranges = Ranges(peer.EventBatchEnds);
                    using var keys = new NativeArray<uint>(ranges.Length, Allocator.TempJob);
                    using var packets = new NativeArray<Entity>(ranges.Length, Allocator.TempJob);
                    C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.EventBatch, peer.PeerId,
                        peer.EventBytes.AsArray(), ranges, keys, packets);
                }
            }
            finally
            {
                foreach (EventBatches batches in eventBatches) batches.Encoding.Complete();
                eventBatches.Clear();
            }
        }

        // Each batch's start and length, from where each ends.
        private static NativeArray<int2> Ranges(NativeList<int> ends)
        {
            var ranges = new NativeArray<int2>(ends.Length, Allocator.TempJob);
            for (int index = 0, start = 0; index < ends.Length; start = ends[index++])
                ranges[index] = new int2(start, ends[index] - start);
            return ranges;
        }

        private struct EventBatches
        {
            public C3ReplicationPeer Peer;
            public JobHandle Encoding;
        }

        // Blows only sound, and the client keeps few of them, so one pass
        // sends a connection at most this many.
        private const int MeleeReleaseBudget = 8;

        // Which fog groups hold an event's source and target, own its source
        // and target, and see its position; computed once per event, not per
        // connection.
        private struct EventInterest
        {
            public ulong Source;
            public ulong SourceOwner;
            // The source's owner slot, zero for none.
            public uint SourceSlot;
            public ulong Target;
            public ulong TargetOwner;
            public ulong Position;
            public float3 TargetPosition;
        }

        [BurstCompile]
        private struct CollectEventInterestsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<C3ReplicatedEvent> Events;
            [WriteOnly] public NativeArray<EventInterest> Interests;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> Entities;
            [ReadOnly] public NativeParallelHashMap<Entity, C3VisionEntry> Vision;
            [ReadOnly] public C3VisionGrid Grid;
            [ReadOnly] public NativeArray<byte> TeamBySlot;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;

            public void Execute(int index)
            {
                C3ReplicatedEvent value = Events[index];
                EventInterest interest = new()
                {
                    Position = Grid.VisibleTeams(Grid.CellOf(value.Position.xz)),
                    TargetPosition = value.Position
                };
                if (value.SourceEntityId != 0 && Entities.TryGetValue(value.SourceEntityId, out Entity source))
                {
                    interest.Source = C3VisionSystem.InterestTeams(Vision, source);
                    if (Owners.TryGetComponent(source, out WorldEntityOwner owner))
                    {
                        interest.SourceOwner = Group(owner.SlotId.Value);
                        interest.SourceSlot = owner.SlotId.Value;
                    }
                }

                if (value.TargetEntityId != 0 && Entities.TryGetValue(value.TargetEntityId, out Entity target))
                {
                    interest.Target = C3VisionSystem.InterestTeams(Vision, target);
                    if (Owners.TryGetComponent(target, out WorldEntityOwner owner))
                        interest.TargetOwner = Group(owner.SlotId.Value);
                    if (Transforms.TryGetComponent(target, out LocalTransform transform))
                        interest.TargetPosition = transform.Position;
                }

                Interests[index] = interest;
            }

            private ulong Group(uint slot)
            {
                int team = C3VisionSystem.TeamOf(TeamBySlot, slot);
                return team >= 0 ? 1UL << team : 0;
            }
        }

        // A connection's event batches: the events it is shown, as a
        // connection's pass sends them, a batch per MaximumRecordsPerBatch;
        // Ends holds where each batch ends in Writer.
        [BurstCompile]
        private struct EncodePeerEventsJob : IJob
        {
            [ReadOnly] public NativeArray<C3ReplicatedEvent> Events;
            [ReadOnly] public NativeArray<EventInterest> Interests;
            public ulong View;
            public uint Controls;
            public bool Congested;
            public ushort TicksPerSecond;
            public NativeReference<C3OwnAttackAlarm> Alarm;
            // The events it is shown, by place in Events.
            public NativeList<int> Shown;
            public C3WireWriter Writer;
            public NativeList<int> Ends;

            public void Execute()
            {
                Shown.Clear();
                Writer.Clear();
                Ends.Clear();
                int blows = 0;
                for (int index = 0; index < Events.Length; index++)
                {
                    if (TryShow(Events[index], Interests[index], View, out C3ReplicatedEvent value) &&
                        !Drops(value, Interests[index]))
                    {
                        Shown.Add(index);
                        blows += value.Kind == C3ReplicatedEventKind.MeleeRelease ? 1 : 0;
                    }
                }

                if (blows > MeleeReleaseBudget) SampleMeleeReleases(blows);
                for (int first = 0; first < Shown.Length; first += C3ReplicationProtocol.MaximumRecordsPerBatch)
                {
                    int count = math.min(C3ReplicationProtocol.MaximumRecordsPerBatch, Shown.Length - first);
                    Writer.WriteVarUInt32((uint)count);
                    C3ReplicatedEvent previous = default;
                    for (int index = first; index < first + count; index++)
                    {
                        C3ReplicatedEvent value = ShownEvent(Shown[index]);
                        value.Marshal(ref Writer, previous);
                        previous = value;
                    }

                    Ends.Add(Writer.Length);
                }
            }

            private C3ReplicatedEvent ShownEvent(int index)
            {
                TryShow(Events[index], Interests[index], View, out C3ReplicatedEvent value);
                return value;
            }

            // Keeps about MeleeReleaseBudget blows of the pass, chosen by a
            // hash of source and tick so a large melee is sampled across its
            // units.
            private void SampleMeleeReleases(int blows)
            {
                int kept = 0;
                for (int index = 0; index < Shown.Length; index++)
                {
                    C3ReplicatedEvent value = ShownEvent(Shown[index]);
                    if (value.Kind == C3ReplicatedEventKind.MeleeRelease &&
                        math.hash(new uint4((uint)value.SourceEntityId, (uint)(value.SourceEntityId >> 32),
                            (uint)value.Tick, 0u)) % (uint)blows >= MeleeReleaseBudget)
                    {
                        continue;
                    }

                    Shown[kept++] = Shown[index];
                }

                Shown.ResizeUninitialized(kept);
            }

            // While the link is congested, shots, impacts, blows and the
            // attacks of others are only looks; an attack on the connection's
            // own entity or by an entity of a slot it controls (not an
            // ally's: the client alarms only for its own) is only its alarm,
            // which holds far longer than the one a second that goes.
            private bool Drops(C3ReplicatedEvent value, EventInterest interest)
            {
                if (value.Kind is not (C3ReplicatedEventKind.Shot or C3ReplicatedEventKind.Impact or
                        C3ReplicatedEventKind.MeleeRelease or C3ReplicatedEventKind.AttackStarted) ||
                    !Congested)
                {
                    return false;
                }

                bool attacked = value.Kind == C3ReplicatedEventKind.AttackStarted && (interest.TargetOwner & View) != 0;
                if (value.Kind != C3ReplicatedEventKind.AttackStarted ||
                    !attacked && !C3ControlSet.FromMask(Controls).Contains(interest.SourceSlot))
                {
                    return true;
                }

                C3OwnAttackAlarm alarm = Alarm.Value;
                bool alarms = alarm.TryAlarm(value.Tick, TicksPerSecond);
                Alarm.Value = alarm;
                return !alarms;
            }
        }

        // An event reaches a connection that holds its subject: the attacker,
        // shooter, worker or building, the dying entity, or an impact's target
        // or landing point. An attack on a connection's own entity reaches it
        // even from a hidden attacker, for the threat alarm; it then carries
        // the target's position. Ids of entities the connection does not hold
        // are cleared.
        private static bool TryShow(C3ReplicatedEvent value, EventInterest interest, ulong view,
            out C3ReplicatedEvent shown)
        {
            shown = value;
            bool source = (interest.Source & view) != 0;
            bool target = (interest.Target & view) != 0;
            bool visible = value.Kind switch
            {
                C3ReplicatedEventKind.Impact => target || (interest.Position & view) != 0,
                C3ReplicatedEventKind.Death => target,
                C3ReplicatedEventKind.AttackStarted => source || (interest.TargetOwner & view) != 0,
                // The original announces a finished building or research
                // only to its owner, plHnd being the interface player.
                C3ReplicatedEventKind.ConstructionCompleted or C3ReplicatedEventKind.ResearchCompleted =>
                    (interest.SourceOwner & view) != 0,
                _ => source
            };
            if (!visible)
            {
                return false;
            }

            if (!source)
            {
                shown.SourceEntityId = 0;
                if (value.Kind == C3ReplicatedEventKind.AttackStarted)
                {
                    shown.Position = interest.TargetPosition;
                }
            }

            // A gate research names the wall piece the gate replaced, gone
            // by now; only the owner's team receives it.
            if (!target && value.Kind != C3ReplicatedEventKind.ResearchCompleted)
            {
                shown.TargetEntityId = 0;
            }

            return true;
        }

        // A peer is made when its connection first shows and disposed when
        // it goes; a peer ID that a new connection reuses starts afresh.
        private void PruneDisconnectedPeerState()
        {
            peerPass++;
            using NativeArray<Entity> connections = allConnections.ToEntityArray(
                Allocator.Temp);
            foreach (Entity connection in connections)
            {
                int peerId = EntityManager.GetComponentData<C3NetworkConnection>(
                    connection).PeerId;
                if (!peers.TryGetValue(peerId, out C3ReplicationPeer peer) || peer.Connection != connection)
                {
                    peer?.Dispose();
                    peers[peerId] = peer = new C3ReplicationPeer(peerId, connection);
                }
                peer.Pass = peerPass;
            }

            foreach (C3ReplicationPeer peer in peers.Values)
            {
                if (peer.Pass != peerPass) gonePeers.Add(peer);
            }

            foreach (C3ReplicationPeer peer in gonePeers)
            {
                peers.Remove(peer.PeerId);
                peer.Dispose();
            }
            gonePeers.Clear();
        }

        // A connection's resources go out when they change, at most once per
        // quarter-second slot of the server tick: the HUD needs no more, and
        // the ledger changes nearly every tick. The slots are shared, so every
        // connection samples the ledger on the same ticks whenever it joined.
        // Paused edits publish dirty ledgers without waiting for a tick.
        private void SendResourceStates(C3SimulationClock clock)
        {
            ulong serverTick = clock.Tick;
            ulong interval = math.max(1UL, clock.TicksPerSecond / 4UL);
            bool paused = SystemAPI.TryGetSingleton(out C3MatchTime time) && time.IsPaused != 0;
            if (authorizedReadyConnections.IsEmpty || resourceLedgers.IsEmpty)
            {
                return;
            }

            resourceLedgersBySlot.Clear();
            changedResourceSlots.Clear();
            using (NativeArray<Entity> changed = changedResourceLedgers
                       .ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in changed)
                {
                    changedResourceSlots.Add(EntityManager.GetComponentData<
                        C3PlayerResourceLedger>(entity).PlayerSlot);
                }
            }
            using NativeArray<C3PlayerResourceLedger> ledgers = resourceLedgers
                .ToComponentDataArray<C3PlayerResourceLedger>(Allocator.Temp);
            foreach (C3PlayerResourceLedger ledger in ledgers)
            {
                if (ledger.PlayerSlot == 0 ||
                    !resourceLedgersBySlot.TryAdd(ledger.PlayerSlot, ledger))
                {
                    throw new InvalidOperationException(
                        "Player resource ledgers must have unique valid slots.");
                }
            }

            using NativeArray<Entity> connections = authorizedReadyConnections
                .ToEntityArray(Allocator.Temp);
            connections.Sort(new C3EntityComparer());
            foreach (Entity connection in connections)
            {
                C3ReplicationPeer peer = peers[EntityManager.GetComponentData<
                    C3NetworkConnection>(connection).PeerId];
                ulong inspectionSlots = ProductionSlots(connection);
                foreach (C3PlayerResourceLedger ledger in ledgers)
                {
                    if (ledger.PlayerSlot is >= 1 and <= 64 &&
                        (inspectionSlots & (1UL << (int)(ledger.PlayerSlot - 1))) != 0)
                        SendResourceState(peer, ledger, serverTick, interval, paused);
                    else
                        peer.ForgetSentResources(ledger.PlayerSlot);
                }
            }

            using NativeArray<Entity> changedEntities = changedResourceLedgers
                .ToEntityArray(Allocator.Temp);
            foreach (Entity entity in changedEntities)
            {
                EntityManager.SetComponentEnabled<C3ResourceReplication>(
                    entity,
                    false);
            }
        }

        private void SendResourceState(C3ReplicationPeer peer, in C3PlayerResourceLedger ledger, ulong serverTick,
            ulong interval, bool paused)
        {
            if (peer.TryGetSentResources(ledger.PlayerSlot, out SentResourceState sent))
            {
                sent.Pending |= changedResourceSlots.Contains(ledger.PlayerSlot);
                if (!sent.Pending || !paused && serverTick / interval == sent.Tick / interval)
                {
                    peer.SetSentResources(ledger.PlayerSlot, sent);
                    return;
                }
            }

            C3ServerReplicationPacketWriter.SendResourceState(
                EntityManager,
                peer.PeerId,
                ledger,
                serverTick);
            peer.SetSentResources(ledger.PlayerSlot, new SentResourceState { Tick = serverTick });
        }

        internal struct SentResourceState
        {
            public ulong Tick;
            // A change waits for the next send.
            public bool Pending;
        }

        private struct SentConstruction
        {
            public C3ReplicatedConstructionState State;
            // The rates are measured from Older; Newer takes its place a
            // second on.
            public CurveSample Older;
            public CurveSample Newer;
        }

        private struct CurveSample
        {
            public ulong Tick;
            public float Progress;
            public float HitPoints;
            public float Ratio;
        }

        private struct PublishedActivity
        {
            public Entity Entity;
            public ulong EntityId;
            public float3 Position;
            public C3ReplicatedUnitActivityStep State;
            public bool Valid;
        }

        [BurstCompile]
        private struct PublishActivityChangesJob : IJobParallelFor
        {
            private ulong HostEntityId(Entity entity)
            {
                if (Interiors.HasComponent(entity)) return Interiors[entity].HostEntityId;
                if (TransportCorridors.TryGetComponent(entity, out C3TransportCorridor corridor))
                    return corridor.HostEntityId;
                return 0;
            }

            [ReadOnly] public NativeArray<Entity> Entities;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            [ReadOnly] public ComponentLookup<C3UnitOrderRevision> OrderRevisions;
            [ReadOnly] public ComponentLookup<C3ProductionExitCompleted> ProductionExits;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            [ReadOnly] public ComponentLookup<C3TransportCorridor> TransportCorridors;
            [ReadOnly] public ComponentLookup<C3TransportBoarder> Boarders;
            [ReadOnly] public ComponentLookup<C3Transport> Transports;
            [ReadOnly] public ComponentLookup<C3MineCorridor> MineCorridors;
            [ReadOnly] public ComponentLookup<C3MineExit> MineExits;
            [ReadOnly] public ComponentLookup<C3MineReservation> MineReservations;
            [ReadOnly] public ComponentLookup<C3MineRuntime> Mines;
            [ReadOnly] public ComponentLookup<C3SurfaceWorkerCargo> Cargo;
            [ReadOnly] public ComponentLookup<C3TransportLeaving> Leaving;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3ReplicatedUnitActivityStep> States;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3ActivityReplication> Replication;
            public NativeArray<PublishedActivity> Published;
            public ulong Tick;

            public void Execute(int index)
            {
                Entity entity = Entities[index];
                if (!Identities.HasComponent(entity) || !Transforms.HasComponent(entity) ||
                    !Activities.HasComponent(entity) || !States.HasComponent(entity))
                {
                    Published[index] = default;
                    return;
                }
                bool gathering = Interiors.HasComponent(entity) || MineCorridors.HasComponent(entity) ||
                    MineExits.HasComponent(entity) || MineReservations.HasComponent(entity);
                bool patrolling = false;
                float2 patrolOrigin = default;
                float2 patrolDestination = default;
                if (Orders.HasBuffer(entity))
                {
                    DynamicBuffer<C3UnitOrder> orders = Orders[entity];
                    gathering |= orders.Length > 0 && orders[0].Kind == C3UnitOrderKind.Gather;
                    patrolling = C3ServerReplicaStateEncoder.TryGetPatrol(
                        orders, out patrolOrigin, out patrolDestination);
                }
                C3ReplicatedUnitActivityStep previous = States[entity];
                C3ReplicatedUnitActivityStep next = C3ServerReplicaStateEncoder.CreateActivityState(
                    previous.Revision.Next(), Tick, Activities[entity].Kind,
                    OrderRevisions.HasComponent(entity) ? OrderRevisions[entity].Value : 0,
                    ProductionExits.HasComponent(entity), false, default,
                    HostEntityId(entity),
                    C3ServerReplicaStateEncoder.BoardingEntityId(
                        Boarders.TryGetComponent(entity, out C3TransportBoarder boarder) ? boarder : default,
                        TransportCorridors.TryGetComponent(entity, out C3TransportCorridor corridor) ? corridor : default),
                    Transports.HasComponent(entity) ? Transports[entity] : default,
                    patrolling, patrolOrigin, patrolDestination);
                if (Replication.HasComponent(entity)) Replication.SetComponentEnabled(entity, false);
                if (gathering)
                {
                    var facts = new GatheringFacts { Job = this, Worker = entity };
                    next.IsGathering = (byte)(C3GatheringResource.TryGet(ref facts, Activities[entity].Kind,
                        out next.GatheringResourceKind) ? 1 : 0);
                    next.Leaving = (byte)(Leaving.HasComponent(entity) ? 1 : 0);
                }

                if (next.SameState(previous))
                {
                    Published[index] = default;
                    return;
                }
                States[entity] = next;

                Published[index] = new PublishedActivity
                {
                    Entity = entity,
                    EntityId = Identities[entity].Id.Value,
                    Position = Transforms[entity].Position,
                    State = next,
                    Valid = true
                };
            }

            private struct GatheringFacts : IC3GatheringFacts
            {
                public PublishActivityChangesJob Job;
                public Entity Worker;

                public bool TryMineExit(out C3MineExit exit) => Job.MineExits.TryGetComponent(Worker, out exit);
                public bool TryInterior(out C3Interior interior) => Job.Interiors.TryGetComponent(Worker, out interior);

                public bool TryMineCorridor(out C3MineCorridor corridor) =>
                    Job.MineCorridors.TryGetComponent(Worker, out corridor);

                public bool TryMineReservation(out C3MineReservation reservation) =>
                    Job.MineReservations.TryGetComponent(Worker, out reservation);

                public bool TryOrder(out C3UnitOrder order)
                {
                    order = default;
                    return Job.Orders.TryGetBuffer(Worker, out DynamicBuffer<C3UnitOrder> orders) &&
                        C3UnitOrderAccess.TryGet(orders, out order);
                }

                public bool TryCargo(out C3SurfaceWorkerCargo cargo)
                {
                    bool enabled = Job.Cargo.HasComponent(Worker) && Job.Cargo.IsComponentEnabled(Worker);
                    cargo = enabled ? Job.Cargo[Worker] : default;
                    return enabled;
                }

                public bool TryMine(ulong mineId, out C3MineRuntime mine)
                {
                    mine = default;
                    return Job.EntitiesById.TryGetValue(mineId, out Entity entity) &&
                        Job.Mines.TryGetComponent(entity, out mine);
                }
            }
        }

        private struct PublishedCombat
        {
            public ulong EntityId;
            public C3ReplicatedCombatState State;
            public C3CombatFields Fields;
            public bool Valid;
        }

        [BurstCompile]
        private struct PublishCombatChangesJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            [ReadOnly] public NativeParallelHashSet<Entity> Whole;
            public bool AllWhole;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<C3UnitKillCount> Kills;
            [ReadOnly] public ComponentLookup<C3FishingBoat> Fishing;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Combat;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            [ReadOnly] public ComponentLookup<C3UnitAttackCooldown> Cooldowns;
            [ReadOnly] public ComponentLookup<C3SquadRuntime> Squads;
            [ReadOnly] public ComponentLookup<C3CombatPolicy> Policies;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3ReplicatedCombatState> States;
            public NativeArray<PublishedCombat> Published;

            public void Execute(int index)
            {
                Entity entity = Entities[index];
                if (!States.HasComponent(entity) || !Health.HasComponent(entity) || !Life.HasComponent(entity))
                {
                    Published[index] = default;
                    return;
                }
                C3ReplicatedCombatState next = C3ServerReplicaStateEncoder.CreateCombatState(
                    States[entity].Revision.Next(), Health[entity], Life[entity],
                    Combat.HasComponent(entity) ? Combat[entity] : default,
                    Orders.HasBuffer(entity) ? Orders[entity] : default,
                    Cooldowns.HasComponent(entity) ? Cooldowns[entity] : default,
                    Squads.HasComponent(entity) ? Squads[entity] : default,
                    Policies.HasComponent(entity) ? Policies[entity].Flags : default,
                    Kills.HasComponent(entity) ? Kills[entity].Value : 0,
                    Fishing.HasComponent(entity) ? Fishing[entity].Load : 0);
                C3CombatFields fields = AllWhole || Whole.Contains(entity)
                    ? C3CombatFields.All
                    : next.ChangedSince(States[entity]);
                States[entity] = next;
                Published[index] = new PublishedCombat
                {
                    EntityId = Identities[entity].Id.Value,
                    State = next,
                    Fields = fields,
                    Valid = true
                };
            }
        }

        internal sealed class PendingEntitySnapshot
        {
            public PendingEntitySnapshot(
                ulong snapshotId,
                NativeArray<Entity> entities)
            {
                SnapshotId = snapshotId;
                // A late joiner's snapshot spans the whole world: sized
                // once, its lists never regrow through it.
                Entities = new List<Entity>(entities.Length);
                foreach (Entity entity in entities)
                {
                    Entities.Add(entity);
                }
                Records = new List<C3ReplicaStateRecord>(entities.Length);
                RecordIndices = new Dictionary<ulong, int>(entities.Length);
            }

            public ulong SnapshotId { get; }
            public List<Entity> Entities { get; }
            public List<C3ReplicaStateRecord> Records { get; }
            public Dictionary<ulong, int> RecordIndices { get; }
            public int CatchUpRecordCount { get; set; }
            public bool BeginSent { get; set; }
            // Where each batch's records end, and its encoded bytes.
            public List<int> BatchEnds { get; } = new();
            public List<int> BatchBytes { get; } = new();
            public int BatchCount => BatchEnds.Count;
            public int NextBatchIndex { get; set; }
            public int NextEntityIndex { get; set; }
        }

        private ulong NextSnapshotId()
        {
            if (nextSnapshotId == ulong.MaxValue)
            {
                throw new InvalidOperationException(
                    "The entity snapshot ID space is exhausted.");
            }

            return nextSnapshotId++;
        }

        // Snapshot batches by record count and encoded bytes: spawns carry
        // their paths. Small, so a slow link takes each within a few ticks.
        private const int SnapshotBatchBytes = 8 * 1024;

        private static void SplitSnapshot(PendingEntitySnapshot pending)
        {
            int[] sizes = new int[pending.Records.Count];
            var writer = new C3WireWriter(256, Allocator.Temp);
            try
            {
                for (int index = 0; index < sizes.Length; index++)
                {
                    writer.Clear();
                    pending.Records[index].Marshal(ref writer);
                    sizes[index] = writer.Length;
                }
            }
            finally
            {
                writer.Dispose();
            }

            pending.BatchEnds.Clear();
            pending.BatchBytes.Clear();
            for (int first = 0; first < sizes.Length; first = pending.BatchEnds[^1])
            {
                int end = C3ReplicationProtocol.BatchEnd(sizes, first,
                    C3ReplicationProtocol.MaximumRecordsPerBatch, SnapshotBatchBytes);
                int bytes = 0;
                for (int index = first; index < end; index++) bytes += sizes[index];
                pending.BatchEnds.Add(end);
                pending.BatchBytes.Add(bytes);
            }
        }

        private static int BatchCount(int recordCount) => checked(
            (recordCount + C3ReplicationProtocol.MaximumRecordsPerBatch - 1) /
            C3ReplicationProtocol.MaximumRecordsPerBatch);

    }
}
