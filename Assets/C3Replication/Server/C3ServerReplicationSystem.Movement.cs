// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using C3Net;
using C3World;

namespace C3Replication
{
    // The movement key a walking unit's connections hold and its evaluation
    // at Tick. A key goes out when the unit's movement inputs change or its
    // pose leaves the evaluation. The
    // replication system keeps these beside the world: a component would
    // move every unit to a new archetype and reorder authority's iteration.
    internal struct C3MovementPublication
    {
        public Entity Entity;
        public ulong EntityId;
        public C3MovementKey Key;
        public C3MovementState State;
        public ulong Tick;
        // The server path index of the key's first waypoint.
        public int CursorBase;
        public uint GoalRevision;
        public bool PathActive;
        public float2 CombatAimDirection;
        // The server's path revision as of the key, to see it change.
        public uint PathRevision;
        // The snapped waypoints the key carries, from CursorBase.
        public UnsafeList<float2> SentPath;
    }

    internal struct C3PublishedMovement
    {
        public ulong EntityId;
        public C3MovementKey Key;
        public int PathStart;
        public int PathCount;
        // The fog groups whose connections hold the entity.
        public ulong Interest;
    }

    public partial class C3ServerReplicationSystem
    {

        private NativeList<C3MovementPublication> movementPublications;
        private NativeParallelHashMap<Entity, int> movementPublicationIndex;
        private NativeList<C3PublishedMovement> publishedMovements;
        private NativeList<float2> publishedMovementPaths;
        // Start and length of each published movement in the frames' shared
        // encodings.
        private NativeList<int2> movementEncodings;
        private NativeList<int> changedMovementSlots;
        private NativeList<Entity> retiredMovements;
        private NativeList<Entity> activeMovements;
        private readonly List<Entity> movementCatchUp = new();
        private EntityQueryMask ordinaryMotion;
        private EntityQuery navigationMaps;

        private void CreateMovementPublication()
        {
            ordinaryMotion = C3UnitSystem.OrdinaryMotion(this);
            navigationMaps = GetEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            movementPublications = new NativeList<C3MovementPublication>(Allocator.Persistent);
            movementPublicationIndex = new NativeParallelHashMap<Entity, int>(1, Allocator.Persistent);
            publishedMovements = new NativeList<C3PublishedMovement>(Allocator.Persistent);
            publishedMovementPaths = new NativeList<float2>(Allocator.Persistent);
            movementEncodings = new NativeList<int2>(Allocator.Persistent);
            changedMovementSlots = new NativeList<int>(Allocator.Persistent);
            retiredMovements = new NativeList<Entity>(Allocator.Persistent);
            activeMovements = new NativeList<Entity>(Allocator.Persistent);
        }

        private void DestroyMovementPublication()
        {
            if (movementPublications.IsCreated)
            {
                foreach (C3MovementPublication publication in movementPublications)
                {
                    publication.SentPath.Dispose();
                }

                movementPublications.Dispose();
            }

            if (movementPublicationIndex.IsCreated) movementPublicationIndex.Dispose();
            if (publishedMovements.IsCreated) publishedMovements.Dispose();
            if (publishedMovementPaths.IsCreated) publishedMovementPaths.Dispose();
            if (movementEncodings.IsCreated) movementEncodings.Dispose();
            if (changedMovementSlots.IsCreated) changedMovementSlots.Dispose();
            if (retiredMovements.IsCreated) retiredMovements.Dispose();
            if (activeMovements.IsCreated) activeMovements.Dispose();
            movementCatchUp.Clear();
        }

        // Walkers joining replication start from their pose, standing: a
        // path is a key on the next tick. Leaving ones drop theirs.
        private void RefreshMovementPublications(ulong tick)
        {
            NativeParallelHashSet<Entity> active = World.GetExistingSystemManaged<C3UnitSystem>().MovementActive;
            foreach (Entity entity in removedReplicationMembers)
            {
                if (!movementPublicationIndex.TryGetValue(entity, out int slot))
                {
                    continue;
                }

                C3MovementPublication removed = movementPublications[slot];
                removed.SentPath.Dispose();
                movementPublicationIndex.Remove(entity);
                active.Remove(entity);
                int last = movementPublications.Length - 1;
                if (slot != last)
                {
                    C3MovementPublication moved = movementPublications[last];
                    movementPublications[slot] = moved;
                    movementPublicationIndex[moved.Entity] = slot;
                }

                movementPublications.RemoveAt(last);
            }

            // Growing the map by one entry per walker rehashes it each time:
            // quadratic in the walkers a tick adds, seconds for a full world.
            int needed = movementPublications.Length + addedReplicationMembers.Length;
            World.GetExistingSystemManaged<C3UnitSystem>().EnsureMovementActiveCapacity(addedReplicationMembers.Length);
            if (needed > movementPublicationIndex.Capacity)
                movementPublicationIndex.Capacity = math.max(needed, movementPublicationIndex.Capacity * 2);
            foreach (Entity entity in addedReplicationMembers)
            {
                if (!EntityManager.HasComponent<C3UnitLocomotion>(entity) ||
                    !EntityManager.HasComponent<C3Unit>(entity))
                {
                    continue;
                }

                LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(entity);
                C3MovementState state = new() { Position = transform.Position, Rotation = transform.Rotation };
                movementPublicationIndex.Add(entity, movementPublications.Length);
                active.Add(entity);
                movementPublications.Add(new C3MovementPublication
                {
                    Entity = entity,
                    EntityId = replicationMembers[entity],
                    Key = new C3MovementKey
                    {
                        Tick = tick,
                        State = state,
                        Flags = C3MovementKeyFlags.NoTargetDirection,
                        MoveSpeed = EntityManager.GetComponentData<C3UnitLocomotion>(entity).MoveSpeed,
                        TurnSpeedRadians = EntityManager.GetComponentData<C3UnitLocomotion>(entity).TurnSpeedRadians
                    },
                    State = state,
                    Tick = tick,
                    GoalRevision = EntityManager.HasComponent<C3NavigationGoal>(entity)
                        ? EntityManager.GetComponentData<C3NavigationGoal>(entity).Revision
                        : 0,
                    SentPath = new UnsafeList<float2>(4, Allocator.Persistent)
                });
            }
        }

        private void PublishMovement(ulong tick, float deltaTime)
        {
            publishedMovements.Clear();
            publishedMovementPaths.Clear();
            NativeParallelHashSet<Entity> active = World.GetExistingSystemManaged<C3UnitSystem>().MovementActive;
            if (active.IsEmpty)
            {
                return;
            }

            changedMovementSlots.Clear();
            changedMovementSlots.Capacity = math.max(changedMovementSlots.Capacity, movementPublications.Length);
            new CopyActiveMovementsJob { Active = active, Entities = activeMovements }.Run();
            NativeArray<Entity> activeEntities = activeMovements.AsArray();
            retiredMovements.Clear();
            retiredMovements.Capacity = math.max(retiredMovements.Capacity, activeEntities.Length);
            Dependency = new PublishMovementJob
            {
                ActiveEntities = activeEntities,
                PublicationIndex = movementPublicationIndex,
                Publications = movementPublications.AsArray(),
                ChangedSlots = changedMovementSlots.AsParallelWriter(),
                Retired = retiredMovements.AsParallelWriter(),
                Tick = tick,
                DeltaTime = deltaTime,
                NavigationMap = navigationMaps.TryGetSingleton(out C3NavigationMap map) ? map.Blob : default,
                Ground = SystemAPI.TryGetSingleton(out C3CombatTerrain ground) ? ground.Blob : default,
                OrdinaryMotion = ordinaryMotion,
                Traversals = GetComponentLookup<C3UnitNavigationTraversal>(true),
                Transforms = GetComponentLookup<LocalTransform>(true),
                Locomotion = GetComponentLookup<C3UnitLocomotion>(true),
                Combat = GetComponentLookup<C3CombatRuntime>(true),
                Goals = GetComponentLookup<C3NavigationGoal>(true),
                Results = GetComponentLookup<C3NavigationPathQueryResult>(true),
                Detours = GetComponentLookup<C3UnitExternalWaypoint>(true),
                Cursors = GetComponentLookup<C3NavigationWaypointCursor>(true),
                Waypoints = GetBufferLookup<C3NavigationWaypoint>(true),
                Orders = GetBufferLookup<C3UnitOrder>(true),
                Squads = GetComponentLookup<C3SquadRuntime>(true),
                AnimationCycles = GetComponentLookup<C3AnimationRuntime>(true)
            }.Schedule(activeEntities.Length, 64, Dependency);
            Dependency.Complete();
            new CollectMovementJob
            {
                Active = active,
                Retired = retiredMovements.AsArray(),
                Publications = movementPublications.AsArray(),
                ChangedSlots = changedMovementSlots,
                Movements = publishedMovements,
                Paths = publishedMovementPaths,
                Vision = Vision.Entries
            }.Run();
        }

        internal void ShipSurfacePatched()
        {
            if (movementPublications.Length == 0) return;
            ref C3CombatTerrainBlob ground = ref SystemAPI.GetSingleton<C3CombatTerrain>().Blob.Value;
            using EntityQuery ships = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3Ship>(), ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<Entity> all = ships.ToEntityArray(Allocator.Temp);
            NativeParallelHashSet<Entity> active = World.GetExistingSystemManaged<C3UnitSystem>().MovementActive;
            World.GetExistingSystemManaged<C3UnitSystem>().EnsureMovementActiveCapacity(all.Length);
            foreach (Entity ship in all)
            {
                if (!movementPublicationIndex.TryGetValue(ship, out int slot)) continue;
                float3 cached = movementPublications[slot].State.Position;
                float3 authority = EntityManager.GetComponentData<LocalTransform>(ship).Position;
                if (ground.ShipHeight(cached.xz) != authority.y) active.Add(ship);
            }
        }

        // The key a connection needs to evaluate a walker from now: the
        // server's own evaluation at full precision, with its path.
        private C3ReplicatedUnitMovement? UnitMovement(Entity entity)
        {
            if (!movementPublicationIndex.TryGetValue(entity, out int slot))
            {
                return null;
            }

            C3MovementPublication publication = movementPublications[slot];
            float2[] path = new float2[publication.SentPath.Length];
            for (int index = 0; index < path.Length; index++) path[index] = publication.SentPath[index];
            return new C3ReplicatedUnitMovement(
                EntityManager.GetComponentData<C3UnitLocomotion>(entity),
                ExactKey(publication),
                path);
        }

        private C3ReplicaStateRecord SpawnRecord(Entity entity, ulong tick) =>
            StateEncoder.CreateSpawnRecord(entity, UnitMovement(entity), tick);

        private C3MovementKey ExactKey(in C3MovementPublication publication)
        {
            C3MovementKey key = publication.Key;
            // A retired walker needs a fresh anchor so discovery does not
            // make the replica step through its whole idle history.
            bool retired = !publication.PathActive && !publication.State.Moving;
            key.Tick = retired
                ? SystemAPI.GetSingleton<C3SimulationClock>().Tick
                : publication.Tick;
            key.State = publication.State;
            if (retired && EntityManager.HasComponent<C3Ship>(publication.Entity))
            {
                LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(publication.Entity);
                key.State.Position = pose.Position;
                key.State.Rotation = pose.Rotation;
            }
            key.Flags = (key.Flags & (C3MovementKeyFlags.SquadCell | C3MovementKeyFlags.NoTargetDirection |
                    C3MovementKeyFlags.Unclamped)) |
                C3MovementKeyFlags.Exact | C3MovementKeyFlags.NewPath |
                C3MovementKeyFlags.Speeds |
                (publication.State.Moving ? C3MovementKeyFlags.Moving : 0) |
                (publication.State.Detour ? C3MovementKeyFlags.Detour : 0);
            return key;
        }

        // A connection that finished its snapshot missed the keys sent
        // while the snapshot spanned ticks; it gets every held walker's
        // current evaluation.
        private void AppendMovementCatchUp(NativeHashSet<ulong> knownEntities)
        {
            foreach (C3MovementPublication publication in movementPublications)
            {
                if (knownEntities.Contains(publication.EntityId))
                {
                    movementCatchUp.Add(publication.Entity);
                }
            }
        }

        // Every published key encoded once; a connection's frame copies
        // the ones it gets.
        private void EncodePublishedMovements()
        {
            movementEncodings.Clear();
            if (publishedMovements.IsEmpty)
            {
                return;
            }

            new EncodeMovementsJob
            {
                Writer = frames.Shared,
                Movements = publishedMovements.AsArray(),
                Paths = publishedMovementPaths.AsArray(),
                Encodings = movementEncodings
            }.Run();
        }

        // The connection's movement frame: catch-up keys first, then the
        // published keys of its interest that congestion does not defer. A
        // datagram connection's records go before its keys: a full window
        // leaves keys unsent, which an exact key brings up to date, rather
        // than records, which take a refresh.
        private void FilterPeerMovements(ulong view, C3ReplicationPeer peer, NativeHashSet<ulong> knownEntities,
            bool congested, bool datagrams)
        {
            frames.BeginFrame();
            if (datagrams) AddDatagramRecords();
            NativeHashSet<ulong> pathStale = peer.PathStale;
            foreach (Entity entity in movementCatchUp)
            {
                C3MovementPublication publication = movementPublications[movementPublicationIndex[entity]];
                pathStale.Remove(publication.EntityId);
                int pathStart = publishedMovementPaths.Length;
                foreach (float2 point in publication.SentPath) publishedMovementPaths.Add(point);
                int start = frames.Local.Length;
                EncodeMovement(ref frames.Local, new C3PublishedMovement
                {
                    EntityId = publication.EntityId,
                    Key = ExactKey(publication),
                    PathStart = pathStart,
                    PathCount = publication.SentPath.Length
                }, publishedMovementPaths.AsArray());
                if (datagrams) frames.AddLocalItem(start, C3StateDatagram.Key, publication.EntityId);
                else frames.AddLocal(start);
            }

            movementCatchUp.Clear();
            sharedEncodings.Clear();
            movementIds.Clear();
            new FilterMovementsJob
            {
                Movements = publishedMovements.AsArray(),
                MovementEncodings = movementEncodings.AsArray(),
                Known = knownEntities,
                Stale = peer.Stale,
                PathStale = pathStale,
                View = view,
                Congested = congested,
                Encodings = sharedEncodings,
                Ids = movementIds
            }.Run();
            if (!datagrams)
            {
                frames.AddShared(sharedEncodings.AsArray());
                return;
            }

            for (int index = 0; index < sharedEncodings.Length; index++)
                frames.AddSharedItem(sharedEncodings[index], C3StateDatagram.Key, movementIds[index]);
        }

        // The published keys of a connection's interest. While its link is
        // congested, every one waits for a refresh, and the replica may then
        // lack the path the next key walks, as it does when a key with a path
        // is held back from a walker the connection holds outside its
        // interest. A key without a path of such a walker waits too, until an
        // exact key or a new path. A key for an entity the connection does
        // not hold waits as well, but marks nothing: a stale entity is always
        // a held one.
        [BurstCompile]
        internal struct FilterMovementsJob : IJob
        {
            [ReadOnly] public NativeArray<C3PublishedMovement> Movements;
            [ReadOnly] public NativeArray<int2> MovementEncodings;
            [ReadOnly] public NativeHashSet<ulong> Known;
            public NativeHashSet<ulong> Stale;
            public NativeHashSet<ulong> PathStale;
            public ulong View;
            public bool Congested;
            public NativeList<int2> Encodings;
            public NativeList<ulong> Ids;

            public void Execute()
            {
                for (int index = 0; index < Movements.Length; index++)
                {
                    C3PublishedMovement movement = Movements[index];
                    bool newPath = movement.Key.Has(C3MovementKeyFlags.NewPath);
                    if ((movement.Interest & View) == 0)
                    {
                        if (newPath && Known.Contains(movement.EntityId))
                        {
                            Stale.Add(movement.EntityId);
                            PathStale.Add(movement.EntityId);
                        }
                        continue;
                    }
                    if (!Congested && (newPath || !PathStale.Contains(movement.EntityId)))
                    {
                        Encodings.Add(MovementEncodings[index]);
                        Ids.Add(movement.EntityId);
                        if (newPath) PathStale.Remove(movement.EntityId);
                    }
                    else if (Known.Contains(movement.EntityId))
                    {
                        Stale.Add(movement.EntityId);
                        if (Congested) PathStale.Add(movement.EntityId);
                    }
                }
            }
        }

        private static void EncodeMovement(ref C3WireWriter writer, in C3PublishedMovement movement,
            NativeArray<float2> paths)
        {
            writer.WriteVarUInt64(movement.EntityId);
            movement.Key.Marshal(ref writer, paths.GetSubArray(movement.PathStart, movement.PathCount));
        }

        [BurstCompile]
        private struct EncodeMovementsJob : IJob
        {
            public C3WireWriter Writer;
            [ReadOnly] public NativeArray<C3PublishedMovement> Movements;
            [ReadOnly] public NativeArray<float2> Paths;
            public NativeList<int2> Encodings;

            public void Execute()
            {
                foreach (C3PublishedMovement movement in Movements)
                {
                    int start = Writer.Length;
                    EncodeMovement(ref Writer, movement, Paths);
                    Encodings.Add(new int2(start, Writer.Length - start));
                }
            }
        }

        // The waypoints a key carries at most, so one fits a datagram
        // (C3StateDatagram), and how many before its window's end the next
        // key goes.
        private const int PathWindow = 32;
        private const int PathWindowMargin = 8;

        [BurstCompile]
        private struct PublishMovementJob : IJobParallelFor
        {
            // Authority that moved no more than this since a walking key
            // did not walk it: a key is snapped to 1/256 m.
            private const float StallDistance = 0.02f;
            private const float StallTurn = 0.5f * C3MovementEvaluation.YawTolerance;
            private const float StallEvaluatedDistance = 0.5f * C3MovementEvaluation.PositionTolerance;
            private const ulong CorrectionTicks = 8;

            [ReadOnly] public NativeArray<Entity> ActiveEntities;
            [ReadOnly] public NativeParallelHashMap<Entity, int> PublicationIndex;
            [NativeDisableParallelForRestriction] public NativeArray<C3MovementPublication> Publications;
            public NativeList<int>.ParallelWriter ChangedSlots;
            public NativeList<Entity>.ParallelWriter Retired;
            public ulong Tick;
            public float DeltaTime;
            public BlobAssetReference<C3NavigationMapBlob> NavigationMap;
            public BlobAssetReference<C3CombatTerrainBlob> Ground;
            public EntityQueryMask OrdinaryMotion;
            [ReadOnly] public ComponentLookup<C3UnitNavigationTraversal> Traversals;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3UnitLocomotion> Locomotion;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Combat;
            [ReadOnly] public ComponentLookup<C3NavigationGoal> Goals;
            [ReadOnly] public ComponentLookup<C3NavigationPathQueryResult> Results;
            [ReadOnly] public ComponentLookup<C3UnitExternalWaypoint> Detours;
            [ReadOnly] public ComponentLookup<C3NavigationWaypointCursor> Cursors;
            [ReadOnly] public BufferLookup<C3NavigationWaypoint> Waypoints;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            [ReadOnly] public ComponentLookup<C3SquadRuntime> Squads;
            [ReadOnly] public ComponentLookup<C3AnimationRuntime> AnimationCycles;

            public void Execute(int activeIndex)
            {
                Entity activeEntity = ActiveEntities[activeIndex];
                if (!PublicationIndex.TryGetValue(activeEntity, out int index))
                {
                    Retired.AddNoResize(activeEntity);
                    return;
                }
                C3MovementPublication publication = Publications[index];
                Entity entity = publication.Entity;
                if (publication.Tick >= Tick || !Transforms.HasComponent(entity))
                {
                    Publications[index] = publication;
                    if (!publication.PathActive && !publication.State.Moving)
                        Retired.AddNoResize(activeEntity);
                    return;
                }

                LocalTransform transform = Transforms[entity];
                C3UnitLocomotion locomotion = Locomotion[entity];
                C3UnitLocomotion curveLocomotion = locomotion;
                curveLocomotion.MoveSpeed = publication.Key.MoveSpeed;
                curveLocomotion.TurnSpeedRadians = publication.Key.TurnSpeedRadians;
                var sent = new SentPath { Points = publication.SentPath };
                C3NavigationTraversalKind kind = Traversals.TryGetComponent(entity, out C3UnitNavigationTraversal traversal)
                    ? traversal.Kind : C3NavigationTraversalKind.Land;
                var terrain = new C3MovementTerrain
                {
                    Map = NavigationMap,
                    Profile = C3NavigationTraversalProfileResolver.Resolve(kind)
                };
                C3MovementEvaluation.Advance(ref publication.State, ref sent, publication.Key, curveLocomotion, terrain,
                    DeltaTime);
                publication.Tick = Tick;
                bool unclamped = !OrdinaryMotion.MatchesIgnoreFilter(entity);

                bool combatTurn = Combat.TryGetComponent(entity, out C3CombatRuntime combat) &&
                    combat.Phase == C3CombatPhase.Turning && combat.AimTurnSpeedRadians > 0f;
                bool wasCombatTurn = math.any(publication.CombatAimDirection != 0f);
                bool hasPath = !combatTurn && Waypoints.HasBuffer(entity) && Goals.HasComponent(entity) &&
                    Results.HasComponent(entity) && Cursors.HasComponent(entity);
                C3NavigationGoal goal = hasPath ? Goals[entity] : default;
                // A unit lowering its weapon has not set off yet.
                bool pathActive = hasPath && Results.IsComponentEnabled(entity) &&
                    Results[entity].Status is C3NavigationStaticPathStatus.Found or
                        C3NavigationStaticPathStatus.Direct or C3NavigationStaticPathStatus.AlreadyAtTarget;
                pathActive &= !C3UnitDeparture.Held(AnimationCycles, entity);
                pathActive |= combatTurn;
                DynamicBuffer<C3NavigationWaypoint> path = hasPath ? Waypoints[entity] : default;
                bool squadCell = Squads.TryGetComponent(entity, out C3SquadRuntime squad) &&
                    squad.SquadId != 0 && goal.Kind == C3NavigationGoalKind.Move &&
                    math.distancesq(squad.SlotPosition, goal.Destination) < 0.000001f;
                C3NavigationWaypointCursor waypointCursor = hasPath ? Cursors[entity] : default;
                bool landing = pathActive && locomotion.TurnInPlace != 0 && goal.Kind == C3NavigationGoalKind.Move &&
                    Orders.TryGetBuffer(entity, out var orders) &&
                    C3UnitOrderAccess.TryGet(orders, out C3UnitOrder order) && order.IsLanding;
                bool turningAtLanding = landing && waypointCursor.DestinationTurnSpeedRadians > 0f;
                float2 targetDirection = combatTurn ? CombatTurnDirection(publication, transform.Rotation, combat.AimDirection) :
                    landing && !turningAtLanding ? float2.zero : C3MovementQuantization.SnapDirection(goal.TargetDirection);
                float turnSpeedRadians = combatTurn ? combat.AimTurnSpeedRadians :
                    turningAtLanding ? waypointCursor.DestinationTurnSpeedRadians : locomotion.TurnSpeedRadians;
                bool speedsChanged = locomotion.MoveSpeed != publication.Key.MoveSpeed ||
                    turnSpeedRadians != publication.Key.TurnSpeedRadians;
                bool newPath = goal.Revision != publication.GoalRevision ||
                    pathActive != publication.PathActive ||
                    combatTurn != wasCombatTurn ||
                    waypointCursor.PathRevision != publication.PathRevision ||
                    squadCell != publication.Key.Has(C3MovementKeyFlags.SquadCell) ||
                    math.any(targetDirection != publication.Key.TargetDirection);
                if (newPath && !pathActive && !publication.State.Moving && !wasCombatTurn)
                {
                    // A standing unit's new goal or finished path moves
                    // nothing; its next key carries the inputs.
                    publication.GoalRevision = goal.Revision;
                    publication.PathActive = false;
                    publication.PathRevision = waypointCursor.PathRevision;
                    newPath = false;
                }

                // Where authority is on the sent path. When the evaluation's
                // place differs, a key tells it, without the path again;
                // only a place off the sent path needs a new one.
                int cursor = hasPath ? math.min(waypointCursor.Index, path.Length) - publication.CursorBase : 0;
                bool offPath = cursor < 0 || cursor > publication.SentPath.Length;
                // A key carries a window of the path; the next one goes
                // before the walker reaches the window's end.
                bool windowEnds = hasPath && publication.CursorBase + publication.SentPath.Length < path.Length &&
                    cursor >= publication.SentPath.Length - PathWindowMargin;
                newPath |= pathActive && (offPath || windowEnds);
                if (offPath && !newPath) cursor = math.clamp(cursor, 0, publication.SentPath.Length);
                // A sidestep around a unit in the way goes out with the next
                // key rather than making one: crowds switch them every tick,
                // and most change nothing a replica draws.
                bool detour = hasPath && Detours.IsComponentEnabled(entity);
                float2 detourPosition = detour ? C3MovementQuantization.Snap(Detours[entity].Position) : float2.zero;
                // A corner cut moves the waypoint the unit walks to and keeps
                // the path: replicas head for the moved point as a detour,
                // then on along the sent path, so the key carries no path. A
                // sidestep meanwhile changes neither: the replica keeps
                // heading for the cut, and the next key still carries it.
                bool cutSent = true;
                if (!newPath && pathActive && !offPath && cursor < publication.SentPath.Length)
                {
                    float2 walked = C3MovementQuantization.Snap(path[publication.CursorBase + cursor].Position);
                    if (math.any(walked != publication.SentPath[cursor]))
                    {
                        detour = true;
                        detourPosition = walked;
                        cursor++;
                        cutSent = publication.Key.Has(C3MovementKeyFlags.Detour) &&
                            math.all(walked == publication.Key.DetourPosition);
                    }
                }
                bool resync = !newPath && publication.State.Moving && (cursor != publication.State.Cursor || !cutSent);

                // The last key walked and authority stood still: the unit is
                // blocked. Its replica stands where it is until it moves
                // again, rather than walking ahead and taking a correction
                // every few ticks.
                // Against how far the key walked since, so a slow walker or one
                // turning on the spot is not taken for a blocked one.
                bool stalled = pathActive && publication.Key.Has(C3MovementKeyFlags.Moving) &&
                    math.distance(publication.Key.State.Position.xz, publication.State.Position.xz) >
                        StallEvaluatedDistance &&
                    math.distance(publication.Key.State.Position.xz, transform.Position.xz) <= StallDistance &&
                    Turn(publication.Key.State.Rotation, transform.Rotation) <= StallTurn;
                float drift = math.distance(publication.State.Position.xz, transform.Position.xz);
                float turn = Turn(publication.State.Rotation, transform.Rotation);
                bool drifted = drift > C3MovementEvaluation.PositionTolerance ||
                    turn > C3MovementEvaluation.YawTolerance;
                // A walker something keeps pushing off its evaluation, as
                // ships circling one another, would take a correction every
                // tick or two: past the tolerance one waits a few ticks for
                // the next, unless the replica is twice as far off. One that
                // stops or sets off again is told at once.
                drifted &= stalled || !publication.State.Moving || Tick >= publication.Key.Tick + CorrectionTicks ||
                    drift > 2f * C3MovementEvaluation.PositionTolerance ||
                    turn > 2f * C3MovementEvaluation.YawTolerance;
                // Entering or leaving a corridor changes how the steps go on.
                bool clampChanged = publication.State.Moving &&
                    unclamped != publication.Key.Has(C3MovementKeyFlags.Unclamped);
                bool ship = kind == C3NavigationTraversalKind.Water && Ground.IsCreated;
                bool shipSettled = ship && !pathActive;
                bool surfaceChanged = ship && math.abs(Ground.Value.ShipHeight(publication.State.Position.xz) -
                    transform.Position.y) > (shipSettled ? 0f : C3MovementEvaluation.PositionTolerance);
                bool settledPoseChanged = shipSettled && math.any(publication.State.Position.xz != transform.Position.xz);
                if (newPath || resync || drifted || speedsChanged || clampChanged || surfaceChanged || settledPoseChanged)
                {
                    Publish(ref publication, transform, newPath, hasPath, path, goal, pathActive, !stalled, cursor,
                        detour, detourPosition, squadCell, targetDirection, unclamped, entity, ship,
                        turningAtLanding || combatTurn || wasCombatTurn);
                    publication.CombatAimDirection = combatTurn ? combat.AimDirection : float2.zero;
                    publication.Key.MoveSpeed = locomotion.MoveSpeed;
                    publication.Key.TurnSpeedRadians = turnSpeedRadians;
                    if (speedsChanged) publication.Key.Flags |= C3MovementKeyFlags.Speeds;
                    ChangedSlots.AddNoResize(index);
                }

                Publications[index] = publication;
                if (!publication.PathActive && !publication.State.Moving)
                    Retired.AddNoResize(activeEntity);
            }

            private static float2 CombatTurnDirection(in C3MovementPublication publication, quaternion rotation, float2 direction)
            {
                if (math.all(publication.CombatAimDirection == direction)) return publication.Key.TargetDirection;

                ushort yaw = C3MovementQuantization.Angle(direction);
                float2 snapped = C3MovementQuantization.Direction(yaw);
                float2 facing = C3UnitKinematics.Facing(rotation, direction);
                float angle = C3UnitKinematics.SignedTurnAngle(facing, direction);
                // Rounding a destination across a half turn would reverse the replica's turn.
                if (math.dot(facing, snapped) < 0f &&
                    (C3UnitKinematics.SignedTurnAngle(facing, snapped) < 0f) != (angle < 0f))
                {
                    return C3MovementQuantization.Direction(unchecked((ushort)(yaw + (angle < 0f ? 1 : -1))));
                }
                return snapped;
            }

            private void Publish(
                ref C3MovementPublication publication,
                LocalTransform transform,
                bool newPath,
                bool hasPath,
                DynamicBuffer<C3NavigationWaypoint> path,
                C3NavigationGoal goal,
                bool pathActive,
                bool walking,
                int cursor,
                bool detour,
                float2 detourPosition,
                bool squadCell,
                float2 targetDirection,
                bool unclamped,
                Entity entity,
                bool ship,
                bool exactTurn)
            {
                C3MovementState state = publication.State;
                float2 snapped = C3MovementQuantization.Snap(transform.Position.xz);
                // Rounding the arrival yaw across a half turn would send the replica around the other way.
                // A settled ship can outlive an edit that puts a field edge between its pose and the rounded point.
                bool exact = exactTurn || ship && (!pathActive || (math.any(snapped != transform.Position.xz) &&
                    Ground.Value.ShipHeight(snapped) != transform.Position.y));
                state.Position = exact ? transform.Position : new float3(snapped.x, transform.Position.y, snapped.y);
                state.Rotation = exact ? transform.Rotation : C3MovementQuantization.Rotation(C3MovementQuantization.Yaw(transform.Rotation));
                C3MovementKey key = publication.Key;
                key.Tick = Tick;
                if (newPath)
                {
                    int start = hasPath ? math.min(Cursors[entity].Index, path.Length) : 0;
                    publication.GoalRevision = goal.Revision;
                    publication.PathActive = pathActive;
                    publication.CursorBase = start;
                    publication.PathRevision = hasPath ? Cursors[entity].PathRevision : 0;
                    publication.SentPath.Clear();
                    for (int index = start; hasPath && index < math.min(path.Length, start + PathWindow); index++)
                    {
                        publication.SentPath.Add(C3MovementQuantization.Snap(path[index].Position));
                    }

                    cursor = 0;
                    key.TargetDirection = targetDirection;
                    key.Flags = C3MovementKeyFlags.NewPath |
                        (squadCell ? C3MovementKeyFlags.SquadCell : 0) |
                        (math.all(targetDirection == 0f) ? C3MovementKeyFlags.NoTargetDirection : 0);
                }
                else
                {
                    key.Flags &= C3MovementKeyFlags.SquadCell | C3MovementKeyFlags.NoTargetDirection;
                }

                // Authority's place on the path, not the evaluation's.
                state.Cursor = cursor;
                state.Detour = detour;
                state.Moving = pathActive && walking;
                key.DetourPosition = detour ? detourPosition : float2.zero;

                key.Flags |= (state.Moving ? C3MovementKeyFlags.Moving : 0) |
                    (state.Detour ? C3MovementKeyFlags.Detour : 0) |
                    (unclamped ? C3MovementKeyFlags.Unclamped : 0) |
                    (exact ? C3MovementKeyFlags.Exact : 0);
                key.State = state;
                publication.Key = key;
                publication.State = state;
            }

            private static float Turn(quaternion from, quaternion to) =>
                math.acos(math.clamp(math.dot(
                    C3UnitKinematics.Facing(from, new float2(0f, 1f)),
                    C3UnitKinematics.Facing(to, new float2(0f, 1f))), -1f, 1f));
        }

        // The set's own copy runs unburst on the main thread.
        [BurstCompile]
        private struct CopyActiveMovementsJob : IJob
        {
            [ReadOnly] public NativeParallelHashSet<Entity> Active;
            public NativeList<Entity> Entities;

            public void Execute()
            {
                Entities.Clear();
                foreach (Entity entity in Active) Entities.Add(entity);
            }
        }

        [BurstCompile]
        private struct CollectMovementJob : IJob
        {
            public NativeParallelHashSet<Entity> Active;
            [ReadOnly] public NativeArray<Entity> Retired;
            [ReadOnly] public NativeArray<C3MovementPublication> Publications;
            public NativeList<int> ChangedSlots;
            public NativeList<C3PublishedMovement> Movements;
            public NativeList<float2> Paths;
            [ReadOnly] public NativeParallelHashMap<Entity, C3VisionEntry> Vision;

            public void Execute()
            {
                for (int index = 0; index < Retired.Length; index++)
                    Active.Remove(Retired[index]);

                // Slot order, as the publications are.
                ChangedSlots.Sort();
                foreach (int slot in ChangedSlots)
                {
                    C3MovementPublication publication = Publications[slot];
                    int start = Paths.Length;
                    if (publication.Key.Has(C3MovementKeyFlags.NewPath))
                    {
                        foreach (float2 point in publication.SentPath) Paths.Add(point);
                    }

                    Movements.Add(new C3PublishedMovement
                    {
                        EntityId = publication.EntityId,
                        Key = publication.Key,
                        PathStart = start,
                        PathCount = Paths.Length - start,
                        Interest = Vision.TryGetValue(publication.Entity, out C3VisionEntry entry)
                            ? entry.InterestTeams
                            : ulong.MaxValue
                    });
                }
            }
        }

        private struct SentPath : IC3UnitPath
        {
            public UnsafeList<float2> Points;

            public int Length => Points.Length;

            public float2 Waypoint(int index) => Points[index];

            public void SkipVisible(float2 position, ref int cursor)
            {
            }
        }
    }
}
