// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    // Ferries: mooring after a landing move, walking between shore and hull,
    // unloading one unit per exit delay, and passengers going down with a
    // sunk ferry. Owns C3Transport, its passenger and seat buffers,
    // C3TransportBoarder, C3TransportCorridor and C3Interior for units
    // aboard. Work scales with ferries, boarders and passengers, never with
    // the units on the map.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3UnitSimulationGroup))]
    [UpdateAfter(typeof(C3CombatDamageResolutionSystem))]
    [UpdateBefore(typeof(C3ServerSettleSystemGroup))]
    public partial class C3TransportSystem : SystemBase, IC3SnapshotSection
    {
        // A boarder steps aboard within this distance of the landing point.
        private const float BoardDistance = 1f;
        // Passengers follow a sailing hull in steps of this length.
        internal const float PassengerStep = 4f;

        private EntityQuery ferries;
        private EntityQuery boarders;
        private EntityQuery corridors;
        private EntityQuery identities;
        private EntityQuery seatHolders;
        private readonly C3WorldEntityLookup entitiesById = new();
        // Squad members by squad and ferry: aboard and staying, and holding a seat.
        private readonly Dictionary<(ulong Squad, ulong Ferry), (int Aboard, int Boarding)> squadsAtFerries = new();
        private readonly HashSet<ulong> splitSquads = new();
        // Squads an order called out of their ferries, and those of them
        // whose last member is ashore, for the command system to order whole.
        internal readonly HashSet<ulong> FollowingSquads = new();
        internal readonly List<ulong> LandedSquads = new();
        private readonly HashSet<ulong> stillAboard = new();

        // The squad counts at ferries, the split and still-aboard sets are
        // rebuilt each update before they are read.
        public string SnapshotSection => "transport";

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            List<SavedSquad> following = new();
            foreach (ulong squad in FollowingSquads) following.Add(new SavedSquad { Squad = squad });
            writer.SortedRows("following-squads", following.ToArray());
            List<SavedSquad> landed = new();
            foreach (ulong squad in LandedSquads) landed.Add(new SavedSquad { Squad = squad });
            writer.Rows("landed-squads", landed.ToArray());
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            FollowingSquads.Clear();
            foreach (SavedSquad row in reader.Rows<SavedSquad>("following-squads")) FollowingSquads.Add(row.Squad);
            LandedSquads.Clear();
            foreach (SavedSquad row in reader.Rows<SavedSquad>("landed-squads")) LandedSquads.Add(row.Squad);
        }

        [C3SnapshotRow("transport-squad")]
        private struct SavedSquad
        {
            public ulong Squad;
        }

        protected override void OnCreate()
        {
            ferries = new EntityQueryBuilder(Allocator.Temp)
                .WithAllRW<C3Transport>()
                .WithAll<C3TransportPassenger, C3TransportExit, C3TransportUnloadRequest>()
                .WithAll<C3UnitOrder, C3OrderRequest>()
                .WithAll<C3LifeState, LocalTransform, WorldEntityIdentity, C3NationUnitIndex>()
                .Build(this);
            boarders = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3TransportBoarder, C3UnitOrder, C3LifeState, LocalTransform, WorldEntityOwner>()
                .WithNone<C3Interior, C3TransportCorridor>()
                .Build(this);
            corridors = GetEntityQuery(typeof(C3TransportCorridor), typeof(C3LifeState), typeof(LocalTransform));
            identities = GetEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<C3LifeState>());
            seatHolders = GetEntityQuery(ComponentType.ReadOnly<C3TransportBoarder>(), ComponentType.ReadOnly<C3SquadRuntime>());
            RequireForUpdate<C3SimulationClock>();
            RequireForUpdate<C3NavigationMap>();
        }

        protected override void OnDestroy()
        {
            entitiesById.Dispose();
        }

        protected override void OnUpdate()
        {
            if (ferries.IsEmpty && corridors.IsEmpty && boarders.IsEmpty) return;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            entitiesById.Synchronize(EntityManager, identities);

            using NativeArray<Entity> values = ferries.ToEntityArray(Allocator.Temp);
            foreach (Entity ferry in values)
            {
                if (!EntityManager.GetComponentData<C3LifeState>(ferry).IsAlive ||
                    !EntityManager.GetBuffer<C3LifeRequest>(ferry, true).IsEmpty)
                {
                    Unmoor(ferry, clock.Tick);
                    Sink(ferry, clock.Tick);
                    continue;
                }

                DropLostPassengers(ferry);
                ReleaseSeats(ferry);
                UpdateMooring(ferry, clock);
                FollowHull(ferry);
                ProcessUnloadRequests(ferry);
                ProcessExits(ferry, clock);
                MarkLeaving(ferry, clock.Tick);
            }

            AdvanceCorridors(clock.Tick);
            Board(clock.Tick);
            CallFollowersAshore(values);
            KeepSquadsWhole(values);
        }

        // A squad is aboard a ferry whole, or its members still ashore are on
        // their way aboard: one left ashore otherwise (the ferry cast off,
        // an order called it back) ends the squad, so no part of it waits on
        // the other.
        private void KeepSquadsWhole(NativeArray<Entity> ferryEntities)
        {
            squadsAtFerries.Clear();
            foreach (Entity ferry in ferryEntities)
            {
                if (!EntityManager.Exists(ferry) || !EntityManager.GetComponentData<C3LifeState>(ferry).IsAlive) continue;
                ulong ferryId = EntityManager.GetComponentData<WorldEntityIdentity>(ferry).Id.Value;
                DynamicBuffer<C3TransportExit> exits = EntityManager.GetBuffer<C3TransportExit>(ferry);
                foreach (C3TransportPassenger passenger in EntityManager.GetBuffer<C3TransportPassenger>(ferry))
                {
                    ulong squad = SquadOf(passenger.UnitEntityId);
                    if (squad == 0 || Leaving(exits, passenger.UnitEntityId)) continue;
                    squadsAtFerries.TryGetValue((squad, ferryId), out var count);
                    squadsAtFerries[(squad, ferryId)] = (count.Aboard + 1, count.Boarding);
                }
            }
            if (squadsAtFerries.Count == 0) return;

            using (NativeArray<Entity> units = seatHolders.ToEntityArray(Allocator.Temp))
                foreach (Entity unit in units)
                    CountBoarding(unit, EntityManager.GetComponentData<C3TransportBoarder>(unit).FerryEntityId);
            using (NativeArray<Entity> units = corridors.ToEntityArray(Allocator.Temp))
                foreach (Entity unit in units)
                    if (EntityManager.GetComponentData<C3TransportCorridor>(unit) is { Boarding: not 0 } corridor)
                        CountBoarding(unit, corridor.HostEntityId);

            NativeHashMap<ulong, int> members = World.GetExistingSystemManaged<C3SquadSystem>().MemberCounts;
            splitSquads.Clear();
            foreach (var pair in squadsAtFerries)
                if (pair.Value.Aboard != 0 && members.TryGetValue(pair.Key.Squad, out int count) &&
                    pair.Value.Aboard + pair.Value.Boarding < count)
                    splitSquads.Add(pair.Key.Squad);
            Dissolve(splitSquads);
        }

        // The members of a following squad aboard a moored ferry queue to go
        // ashore; one on the ladder does once it is aboard.
        private void CallFollowersAshore(NativeArray<Entity> ferryEntities)
        {
            if (FollowingSquads.Count == 0) return;
            stillAboard.Clear();
            foreach (Entity ferry in ferryEntities)
            {
                if (!EntityManager.Exists(ferry) || !EntityManager.GetComponentData<C3LifeState>(ferry).IsAlive) continue;
                bool moored = EntityManager.GetComponentData<C3Transport>(ferry).Moored != 0;
                foreach (C3TransportPassenger passenger in EntityManager.GetBuffer<C3TransportPassenger>(ferry))
                {
                    ulong squad = SquadOf(passenger.UnitEntityId);
                    if (squad == 0 || !FollowingSquads.Contains(squad)) continue;
                    stillAboard.Add(squad);
                    DynamicBuffer<C3TransportExit> exits = EntityManager.GetBuffer<C3TransportExit>(ferry);
                    if (moored && !Leaving(exits, passenger.UnitEntityId))
                        exits.Add(new C3TransportExit { UnitEntityId = passenger.UnitEntityId });
                }
            }
            using (NativeArray<Entity> units = corridors.ToEntityArray(Allocator.Temp))
                foreach (Entity unit in units)
                    if (EntityManager.HasComponent<C3SquadRuntime>(unit) &&
                        EntityManager.GetComponentData<C3SquadRuntime>(unit).SquadId is var squad and not 0)
                        stillAboard.Add(squad);
            FollowingSquads.RemoveWhere(squad =>
            {
                if (stillAboard.Contains(squad)) return false;
                LandedSquads.Add(squad);
                return true;
            });
        }

        private void CountBoarding(Entity unit, ulong ferryId)
        {
            if (!EntityManager.GetComponentData<C3LifeState>(unit).IsAlive) return;
            ulong squad = EntityManager.GetComponentData<C3SquadRuntime>(unit).SquadId;
            if (squad == 0 || !squadsAtFerries.TryGetValue((squad, ferryId), out var count)) return;
            squadsAtFerries[(squad, ferryId)] = (count.Aboard, count.Boarding + 1);
        }

        private ulong SquadOf(ulong unitId) =>
            IsAlive(unitId, out Entity unit) && EntityManager.HasComponent<C3SquadRuntime>(unit)
                ? EntityManager.GetComponentData<C3SquadRuntime>(unit).SquadId
                : 0;

        // Every member leaves the squad and keeps its orders.
        private void Dissolve(HashSet<ulong> squads)
        {
            if (squads.Count == 0) return;
            C3SquadSystem.SquadMembersIndex index = World.GetOrCreateSystemManaged<C3SquadSystem>().Members;
            foreach (ulong squad in squads)
            foreach (Entity unit in index.Of(squad))
                if (EntityManager.Exists(unit) && !EntityManager.HasComponent<Disabled>(unit) &&
                    EntityManager.GetComponentData<C3SquadRuntime>(unit).SquadId == squad)
                    EntityManager.GetBuffer<C3SquadRequest>(unit).Add(new C3SquadRequest { Disband = 1 });
        }

        public int Capacity(Entity ferry)
        {
            C3NationUnitId id = C3WorldCatalogAccess.IdOf(EntityManager, ferry);
            int added = EntityManager.HasComponent<C3ResearchHostState>(ferry)
                ? EntityManager.GetComponentData<C3ResearchHostState>(ferry).AddedTransport
                : 0;
            return C3WorldCatalogAccess.Get(EntityManager).NationUnits.TryGet(id, out var definition) &&
                definition.Definition.Transport is C3TransportDefinition transport
                    ? transport.Capacity + added
                    : 0;
        }

        // A passenger that died aboard or is gone leaves the ferry's lists:
        // exits write its pose and components.
        private void DropLostPassengers(Entity ferry)
        {
            DynamicBuffer<C3TransportPassenger> passengers = EntityManager.GetBuffer<C3TransportPassenger>(ferry);
            for (int index = passengers.Length - 1; index >= 0; index--)
                if (!IsAlive(passengers[index].UnitEntityId)) passengers.RemoveAt(index);
            DynamicBuffer<C3TransportExit> exits = EntityManager.GetBuffer<C3TransportExit>(ferry);
            for (int index = exits.Length - 1; index >= 0; index--)
                if (!IsAlive(exits[index].UnitEntityId)) exits.RemoveAt(index);
        }

        // A seat goes with its board order, whether it was cancelled or
        // replaced, its unit died, or the ferry cast off.
        private void ReleaseSeats(Entity ferry)
        {
            DynamicBuffer<C3TransportReservedBoarder> seats = EntityManager.GetBuffer<C3TransportReservedBoarder>(ferry);
            ulong ferryId = EntityManager.GetComponentData<WorldEntityIdentity>(ferry).Id.Value;
            for (int index = seats.Length - 1; index >= 0; index--)
            {
                bool held = IsAlive(seats[index].UnitEntityId, out Entity unit) &&
                    !EntityManager.HasComponent<C3Interior>(unit) &&
                    (EntityManager.HasComponent<C3TransportBoarder>(unit) &&
                        EntityManager.GetComponentData<C3TransportBoarder>(unit).FerryEntityId == ferryId ||
                    EntityManager.HasComponent<C3TransportCorridor>(unit) &&
                        EntityManager.GetComponentData<C3TransportCorridor>(unit) is { Boarding: not 0 } corridor &&
                        corridor.HostEntityId == ferryId);
                if (!held) seats.RemoveAt(index);
            }
        }

        private bool IsAlive(ulong id) => IsAlive(id, out _);

        private bool IsAlive(ulong id, out Entity entity) =>
            entitiesById.TryGetValue(id, out entity) && EntityManager.GetComponentData<C3LifeState>(entity).IsAlive;

        // The newest matching passengers queue to go ashore.
        private void ProcessUnloadRequests(Entity ferry)
        {
            DynamicBuffer<C3TransportUnloadRequest> requests = EntityManager.GetBuffer<C3TransportUnloadRequest>(ferry);
            if (requests.Length == 0) return;
            using NativeArray<C3TransportUnloadRequest> pending = requests.ToNativeArray(Allocator.Temp);
            requests.Clear();
            if (EntityManager.GetComponentData<C3Transport>(ferry).Moored == 0) return;
            foreach (C3TransportUnloadRequest request in pending)
                Unload(ferry, request.Product, request.Amount);
        }

        private void Unload(Entity ferry, C3NationUnitIndex product, int amount)
        {
            DynamicBuffer<C3TransportPassenger> passengers = EntityManager.GetBuffer<C3TransportPassenger>(ferry);
            DynamicBuffer<C3TransportExit> exits = EntityManager.GetBuffer<C3TransportExit>(ferry);
            for (int index = passengers.Length - 1; index >= 0 && amount != 0; index--)
            {
                ulong unit = passengers[index].UnitEntityId;
                if (Leaving(exits, unit) ||
                    product.IsResolved && EntityManager.GetComponentData<C3NationUnitIndex>(entitiesById[unit]).Value != product.Value)
                {
                    continue;
                }

                exits.Add(new C3TransportExit { UnitEntityId = unit });
                amount--;
                // A squad kept aboard goes ashore whole.
                ulong squad = SquadOf(unit);
                if (squad == 0) continue;
                foreach (C3TransportPassenger mate in passengers)
                {
                    if (SquadOf(mate.UnitEntityId) != squad || Leaving(exits, mate.UnitEntityId)) continue;
                    exits.Add(new C3TransportExit { UnitEntityId = mate.UnitEntityId });
                    if (amount > 0) amount--;
                }
            }
        }

        // A passenger queued to go ashore, or no longer, replicates the change.
        private void MarkLeaving(Entity ferry, ulong tick)
        {
            // Structural changes invalidate the buffers, so each step reads them anew.
            for (int index = 0; index < EntityManager.GetBuffer<C3TransportPassenger>(ferry).Length; index++)
            {
                ulong id = EntityManager.GetBuffer<C3TransportPassenger>(ferry)[index].UnitEntityId;
                Entity unit = entitiesById[id];
                bool leaving = Leaving(EntityManager.GetBuffer<C3TransportExit>(ferry), id);
                if (leaving == EntityManager.HasComponent<C3TransportLeaving>(unit)) continue;
                if (leaving) EntityManager.AddComponent<C3TransportLeaving>(unit);
                else EntityManager.RemoveComponent<C3TransportLeaving>(unit);
                MarkActivity(unit, tick);
            }
        }

        private static bool Leaving(DynamicBuffer<C3TransportExit> exits, ulong unit)
        {
            foreach (C3TransportExit exit in exits)
                if (exit.UnitEntityId == unit) return true;
            return false;
        }

        // Passengers stay with the hull, so the owner's interest, the panel
        // and a drowned body all find them there.
        private void FollowHull(Entity ferry)
        {
            DynamicBuffer<C3TransportPassenger> passengers = EntityManager.GetBuffer<C3TransportPassenger>(ferry);
            if (passengers.Length == 0) return;
            C3Transport transport = EntityManager.GetComponentData<C3Transport>(ferry);
            float3 hull = EntityManager.GetComponentData<LocalTransform>(ferry).Position;
            if (math.distancesq(hull.xz, transport.PassengerAnchor) < PassengerStep * PassengerStep) return;
            MovePassengers(passengers, hull);
            transport.PassengerAnchor = hull.xz;
            EntityManager.SetComponentData(ferry, transport);
        }

        private void MovePassengers(DynamicBuffer<C3TransportPassenger> passengers, float3 hull)
        {
            using NativeArray<C3TransportPassenger> aboard = passengers.ToNativeArray(Allocator.Temp);
            C3UnitSystem? unitSystem = World.GetExistingSystemManaged<C3UnitSystem>();
            foreach (C3TransportPassenger passenger in aboard)
                if (entitiesById.TryGetValue(passenger.UnitEntityId, out Entity unit))
                {
                    C3PoseCommands.Teleport(EntityManager, unit, hull);
                    unitSystem?.QueuePositionCommit(unit);
                }
        }

        private void UpdateMooring(Entity ferry, C3SimulationClock clock)
        {
            C3Transport transport = EntityManager.GetComponentData<C3Transport>(ferry);
            C3Transport before = transport;
            DynamicBuffer<C3UnitOrder> orders = EntityManager.GetBuffer<C3UnitOrder>(ferry);
            if (orders.Length > 0 || EntityManager.GetBuffer<C3OrderRequest>(ferry).Length > 0)
            {
                // Any order closes the ladder.
                transport.Landing = 0;
                transport.Moored = 0;
                transport.OpenTick = 0;
                EntityManager.GetBuffer<C3TransportExit>(ferry).Clear();
            }
            else if (transport.Landing != 0)
            {
                transport.Landing = 0;
                // A ferry already within its angular tolerance keeps its
                // arrival heading, so the ladder follows its actual hull.
                LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(ferry);
                float2 point = pose.Position.xz + math.normalizesafe(math.forward(pose.Rotation).xz) *
                    LandingDistance(ferry);
                if (IsFreeLand(point))
                {
                    transport.LandingPoint = point;
                    // The ladder opens the rules' open-trap time before boarding.
                    transport.OpenTick = clock.Tick + (ulong)math.ceil(
                        C3WorldCatalogAccess.Get(EntityManager).Rules.TransportOpenSeconds * clock.TicksPerSecond);
                    // Passengers follow a sailing hull only in steps.
                    DynamicBuffer<C3TransportPassenger> passengers = EntityManager.GetBuffer<C3TransportPassenger>(ferry);
                    if (passengers.Length != 0) MovePassengers(passengers, pose.Position);
                    transport.PassengerAnchor = pose.Position.xz;
                }
            }
            else if (transport.OpenTick != 0 && clock.Tick >= transport.OpenTick)
            {
                transport.OpenTick = 0;
                LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(ferry);
                float2 point = pose.Position.xz + math.normalizesafe(math.forward(pose.Rotation).xz) *
                    LandingDistance(ferry);
                // Construction can block the exit while the ladder opens.
                if (IsFreeLand(point))
                {
                    transport.LandingPoint = point;
                    transport.Moored = 1;
                }
            }

            EntityManager.SetComponentData(ferry, transport);
            if (transport.Moored != before.Moored || (transport.OpenTick != 0) != (before.OpenTick != 0))
                MarkActivity(ferry, clock.Tick);
            // Hold the hull while the ladder opens so its tip stays aligned
            // with the landing point throughout the delay.
            C3UnitCollisionBody body = EntityManager.GetComponentData<C3UnitCollisionBody>(ferry);
            byte movable = (byte)(transport.Moored != 0 || transport.OpenTick != 0 ? 0 : 1);
            if (body.Movable != movable)
            {
                body.Movable = movable;
                EntityManager.SetComponentData(ferry, body);
            }
        }

        // Explicit player stops close a ladder; capture's internal order
        // cleanup leaves it open to return a foreign boarder ashore.
        internal void CastOff(Entity ferry)
        {
            if (!EntityManager.HasComponent<C3Transport>(ferry) ||
                !EntityManager.GetComponentData<C3LifeState>(ferry).IsAlive) return;
            C3Transport transport = EntityManager.GetComponentData<C3Transport>(ferry);
            transport.Landing = 0;
            transport.OpenTick = 0;
            transport.Moored = 0;
            EntityManager.SetComponentData(ferry, transport);
            EntityManager.GetBuffer<C3TransportExit>(ferry).Clear();
            C3UnitCollisionBody body = EntityManager.GetComponentData<C3UnitCollisionBody>(ferry);
            body.Movable = 1;
            EntityManager.SetComponentData(ferry, body);
            MarkActivity(ferry, SystemAPI.GetSingleton<C3SimulationClock>().Tick);
        }

        private float LandingDistance(Entity ferry) =>
            C3WorldCatalogAccess.Get(EntityManager).NationUnits.TryGet(
                C3WorldCatalogAccess.IdOf(EntityManager, ferry), out var definition) &&
            definition.Definition.Transport is C3TransportDefinition transport
                ? transport.LandingDistance
                : 0f;

        private bool IsFreeLand(float2 point)
        {
            C3NavigationMap map = SystemAPI.GetSingleton<C3NavigationMap>();
            C3NavigationObstacleSystem? obstacles = World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            return obstacles != null && C3NavigationLanding.IsFreeLand(ref map.Blob.Value, obstacles.DynamicTags, point);
        }

        private void ProcessExits(Entity ferry, C3SimulationClock clock)
        {
            C3Transport transport = EntityManager.GetComponentData<C3Transport>(ferry);
            DynamicBuffer<C3TransportExit> exits = EntityManager.GetBuffer<C3TransportExit>(ferry);
            if (transport.Moored == 0 || exits.Length == 0 || clock.Tick < transport.NextExitTick) return;
            ulong unitId = exits[0].UnitEntityId;
            Entity unit = entitiesById[unitId];
            exits.RemoveAt(0);
            DynamicBuffer<C3TransportPassenger> passengers = EntityManager.GetBuffer<C3TransportPassenger>(ferry);
            for (int index = 0; index < passengers.Length; index++)
            {
                if (passengers[index].UnitEntityId != unitId) continue;
                passengers.RemoveAt(index);
                break;
            }

            EntityManager.RemoveComponent<C3Interior>(unit);
            EntityManager.RemoveComponent<C3TransportLeaving>(unit);
            float3 hull = EntityManager.GetComponentData<LocalTransform>(ferry).Position;
            // A land unit's walk keeps its height over the ground, so it leaves
            // on the ground under the hull, not at the waterline over it.
            if (SystemAPI.TryGetSingleton(out C3CombatTerrain terrain))
            {
                C3NavigationMap map = SystemAPI.GetSingleton<C3NavigationMap>();
                hull.y = C3ConstructionPlacement.GroundHeight(ref terrain.Blob.Value, ref map.Blob.Value, hull.xz);
            }
            // The original sets the exit direction before revealing a passenger.
            C3PoseCommands.Teleport(EntityManager, unit, hull, transport.LandingPoint - hull.xz);
            World.GetExistingSystemManaged<C3UnitSystem>().CommitPose(unit);
            BeginCorridor(unit, ferry, transport.LandingPoint, boarding: false);
            MarkActivity(unit, clock.Tick);
            transport.NextExitTick = clock.Tick + (ulong)math.max(1,
                math.ceil(ExitDelay(ferry) * clock.TicksPerSecond));
            EntityManager.SetComponentData(ferry, transport);
        }

        private float ExitDelay(Entity ferry) =>
            C3WorldCatalogAccess.Get(EntityManager).NationUnits.TryGet(
                C3WorldCatalogAccess.IdOf(EntityManager, ferry), out var definition) &&
            definition.Definition.Transport is C3TransportDefinition transport
                ? transport.ExitDelaySeconds
                : 0f;

        // A board order approaches the shore marker, then walks to the hull.
        // Only the owner orders it there; the ferry or the unit
        // may change hands on the way.
        private void Board(ulong tick)
        {
            if (boarders.IsEmpty) return;
            using NativeArray<Entity> units = boarders.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in units)
            {
                C3TransportBoarder boarder = EntityManager.GetComponentData<C3TransportBoarder>(unit);
                entitiesById.TryGetValue(boarder.FerryEntityId, out Entity ferry);
                DynamicBuffer<C3UnitOrder> orders = EntityManager.GetBuffer<C3UnitOrder>(unit);
                if (EntityManager.GetBuffer<C3OrderRequest>(unit).Length != 0) continue;
                if (orders.Length == 0 || orders[0].Kind != C3UnitOrderKind.Board)
                {
                    // A Shift-queued board order keeps its seat until it comes
                    // up.
                    if (!QueuesBoard(orders, boarder.FerryEntityId))
                    {
                        EntityManager.RemoveComponent<C3TransportBoarder>(unit);
                        MarkActivity(unit, tick);
                    }
                    continue;
                }

                if (!EntityManager.GetComponentData<C3LifeState>(unit).IsAlive ||
                    ferry == Entity.Null ||
                    !EntityManager.GetComponentData<C3LifeState>(ferry).IsAlive ||
                    EntityManager.GetComponentData<C3Transport>(ferry).Moored == 0)
                {
                    EntityManager.RemoveComponent<C3TransportBoarder>(unit);
                    MarkActivity(unit, tick);
                    C3OrderCommands.RequestClear(EntityManager, unit);
                    continue;
                }

                C3Transport transport = EntityManager.GetComponentData<C3Transport>(ferry);
                C3NavigationGoal goal = EntityManager.GetComponentData<C3NavigationGoal>(unit);
                C3NavigationCompletion completion = EntityManager.GetComponentData<C3NavigationCompletion>(unit);
                // Turning to the hull cancels the walk, and a push may then
                // move the unit off the point: it has arrived all the same.
                bool arrived = math.distance(EntityManager.GetComponentData<LocalTransform>(unit).Position.xz,
                        transport.LandingPoint) <= BoardDistance ||
                    goal.Kind == C3NavigationGoalKind.Board && completion.Revision == goal.Revision &&
                    (completion.Outcome == C3NavigationOutcome.Reached ||
                        boarder.Turning != 0 && completion.Outcome == C3NavigationOutcome.Cancelled);
                if (!arrived) continue;
                LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(unit);
                float2 direction = math.normalizesafe(
                    EntityManager.GetComponentData<LocalTransform>(ferry).Position.xz - transform.Position.xz,
                    new float2(0f, 1f));
                if (!C3PoseCommands.AlignFacing(EntityManager, unit, transform.Rotation, direction, SystemAPI.Time.DeltaTime))
                {
                    C3NavigationCommands.ClearGoal(EntityManager, unit);
                    C3UnitActivityCommands.SetKind(EntityManager, unit, C3UnitActivityKind.Turning);
                    boarder.Turning = 1;
                    EntityManager.SetComponentData(unit, boarder);
                    continue;
                }
                // The board order reserved the seat; the corridor keeps it.
                EntityManager.RemoveComponent<C3TransportBoarder>(unit);
                BeginCorridor(unit, ferry, EntityManager.GetComponentData<LocalTransform>(ferry).Position.xz, boarding: true);
            }
        }

        // A queued board order to another ferry holds no seat on this one.
        private static bool QueuesBoard(DynamicBuffer<C3UnitOrder> orders, ulong id)
        {
            foreach (C3UnitOrder order in orders)
                if (order.Kind == C3UnitOrderKind.Board && order.TargetEntityId == id) return true;
            return false;
        }

        private void BeginCorridor(Entity unit, Entity ferry, float2 destination, bool boarding)
        {
            uint revision = EntityManager.GetComponentData<C3NavigationGoal>(unit).Revision;
            if (revision == uint.MaxValue)
                throw new InvalidOperationException("The transport corridor navigation revision space is exhausted.");
            revision++;
            C3NavigationCommands.SetDirectGoal(EntityManager, unit, new C3NavigationGoal
            {
                Kind = boarding ? C3NavigationGoalKind.Board : C3NavigationGoalKind.InteriorExit,
                WaypointPolicy = C3NavigationWaypointPolicy.PreserveAll,
                Destination = destination,
                TargetDirection = default,
                Revision = revision
            }, destination);
            EntityManager.AddComponentData(unit, new C3TransportCorridor
            {
                HostEntityId = EntityManager.GetComponentData<WorldEntityIdentity>(ferry).Id.Value,
                GoalRevision = revision,
                Boarding = boarding ? (byte)1 : (byte)0
            });
            // Boarding keeps Navigating, but its new host must reach replicas.
            MarkActivity(unit, SystemAPI.GetSingleton<C3SimulationClock>().Tick);
            C3UnitActivityCommands.SetKind(EntityManager, unit,
                boarding ? C3UnitActivityKind.Navigating : C3UnitActivityKind.LeavingInterior);
        }

        private void AdvanceCorridors(ulong tick)
        {
            using NativeArray<Entity> units = corridors.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in units)
            {
                var corridor = EntityManager.GetComponentData<C3TransportCorridor>(unit);
                bool alive = EntityManager.GetComponentData<C3LifeState>(unit).IsAlive;
                bool open = IsAlive(corridor.HostEntityId, out Entity ferry) &&
                    EntityManager.GetComponentData<C3Transport>(ferry).Moored != 0;
                var completion = EntityManager.GetComponentData<C3NavigationCompletion>(unit);
                if (alive && open && (completion.Revision != corridor.GoalRevision || completion.Outcome == C3NavigationOutcome.None))
                    continue;
                EntityManager.RemoveComponent<C3TransportCorridor>(unit);
                if (!alive) continue;
                if (!open)
                {
                    C3OrderCommands.RequestClear(EntityManager, unit);
                    C3NavigationCommands.ClearGoal(EntityManager, unit);
                    float3 position = EntityManager.GetComponentData<LocalTransform>(unit).Position;
                    C3NavigationMap map = SystemAPI.GetSingleton<C3NavigationMap>();
                    // Water and either side of the shore band drown.
                    if (C3NavigationMapQueries.TryWorldToCell(ref map.Blob.Value, position, out C3NavigationCell cell) &&
                        C3NavigationMapQueries.GetTag(ref map.Blob.Value, cell) is C3NavigationTraversalProfiles.WaterTag
                            or C3NavigationTraversalProfiles.LandBorderTag or C3NavigationTraversalProfiles.WaterBorderTag)
                        Kill(unit, entitiesById.TryGetValue(corridor.HostEntityId, out _) ? corridor.HostEntityId : 0,
                            tick, C3UnitActivityKind.LeavingInterior);
                    else
                        C3UnitActivityCommands.SetKind(EntityManager, unit, C3UnitActivityKind.Idle);
                }
                else if (corridor.Boarding != 0 && completion.Outcome == C3NavigationOutcome.Reached)
                    HideAboard(unit, ferry, tick);
                else
                {
                    C3OrderCommands.RequestClear(EntityManager, unit);
                    C3NavigationCommands.ClearGoal(EntityManager, unit);
                    C3UnitActivityCommands.SetKind(EntityManager, unit, C3UnitActivityKind.Idle);
                }
                MarkActivity(unit, tick);
            }
        }

        // A boarder hides aboard the ferry.
        private void HideAboard(Entity unit, Entity ferry, ulong tick)
        {
            ulong unitId = EntityManager.GetComponentData<WorldEntityIdentity>(unit).Id.Value;
            C3OrderCommands.RequestClear(EntityManager, unit);
            // A board order to another ferry ends here with its seat.
            if (EntityManager.HasComponent<C3TransportBoarder>(unit))
                EntityManager.RemoveComponent<C3TransportBoarder>(unit);
            float3 hull = EntityManager.GetComponentData<LocalTransform>(ferry).Position;
            C3PoseCommands.Teleport(EntityManager, unit, hull);
            World.GetExistingSystemManaged<C3UnitSystem>()?.QueuePositionCommit(unit);
            EntityManager.GetBuffer<C3TransportPassenger>(ferry).Add(new C3TransportPassenger { UnitEntityId = unitId });
            DynamicBuffer<C3TransportReservedBoarder> seats = EntityManager.GetBuffer<C3TransportReservedBoarder>(ferry);
            for (int index = 0; index < seats.Length; index++)
            {
                if (seats[index].UnitEntityId != unitId) continue;
                seats.RemoveAt(index);
                break;
            }
            C3Transport transport = EntityManager.GetComponentData<C3Transport>(ferry);
            transport.PassengerAnchor = hull.xz;
            EntityManager.SetComponentData(ferry, transport);
            EntityManager.AddComponentData(unit, new C3Interior
            {
                HostEntityId = EntityManager.GetComponentData<WorldEntityIdentity>(ferry).Id.Value
            });
            C3UnitActivityCommands.SetKind(EntityManager, unit, C3UnitActivityKind.Interior);
            if (EntityManager.HasComponent<C3CombatDecisionQueued>(unit))
                EntityManager.SetComponentEnabled<C3CombatDecisionQueued>(unit, false);
            MarkActivity(unit, tick);
            // Another player's unit is put straight back out, first in line.
            if (EntityManager.GetComponentData<WorldEntityOwner>(ferry).SlotId.Value !=
                EntityManager.GetComponentData<WorldEntityOwner>(unit).SlotId.Value)
                EntityManager.GetBuffer<C3TransportExit>(ferry).Insert(0, new C3TransportExit { UnitEntityId = unitId });
        }

        // A dead ferry's ladder comes up.
        private void Unmoor(Entity ferry, ulong tick)
        {
            C3Transport transport = EntityManager.GetComponentData<C3Transport>(ferry);
            if (transport.Moored == 0 && transport.OpenTick == 0) return;
            transport.Moored = 0;
            transport.OpenTick = 0;
            EntityManager.SetComponentData(ferry, transport);
            MarkActivity(ferry, tick);
        }

        private void Sink(Entity ferry, ulong tick)
        {
            DynamicBuffer<C3TransportPassenger> passengers = EntityManager.GetBuffer<C3TransportPassenger>(ferry);
            if (passengers.Length == 0) return;
            // The bodies go down where the hull is.
            MovePassengers(passengers, EntityManager.GetComponentData<LocalTransform>(ferry).Position);
            using NativeArray<C3TransportPassenger> aboard = passengers.ToNativeArray(Allocator.Temp);
            passengers.Clear();
            EntityManager.GetBuffer<C3TransportExit>(ferry).Clear();
            // The members ashore of a squad that goes down are no squad.
            splitSquads.Clear();
            foreach (C3TransportPassenger passenger in aboard)
                if (SquadOf(passenger.UnitEntityId) is var squad and not 0) splitSquads.Add(squad);
            Dissolve(splitSquads);
            foreach (C3TransportPassenger passenger in aboard)
            {
                if (!IsAlive(passenger.UnitEntityId, out Entity unit)) continue;
                Kill(unit, EntityManager.GetComponentData<WorldEntityIdentity>(ferry).Id.Value, tick,
                    C3UnitActivityKind.Interior);
            }
        }

        private void Kill(Entity unit, ulong ferryId, ulong tick, C3UnitActivityKind activity)
        {
            ulong unitId = EntityManager.GetComponentData<WorldEntityIdentity>(unit).Id.Value;
            uint seed = C3CombatMath.Seed(unitId << 32 ^ tick);
            C3NationUnitCatalog units = C3WorldCatalogAccess.Get(EntityManager).NationUnits;
            C3CorpseProfile profile = units.TryGet(
                C3WorldCatalogAccess.IdOf(EntityManager, unit), out var definition)
                ? definition.Definition.Combat.CorpseProfile
                : throw new InvalidOperationException($"Unit {unitId} has no definition.");
            EntityManager.GetBuffer<C3LifeRequest>(unit).Add(new C3LifeRequest
            {
                Kind = C3LifeRequestKind.Kill,
                Tick = tick,
                SourceEntityId = ferryId,
                DespawnTick = tick + C3CorpseStages.Of(profile, seed, units.Death).LifetimeTicks,
                CorpseSeed = seed,
                Activity = activity
            });
        }

        private void MarkActivity(Entity entity, ulong tick)
        {
            if (!EntityManager.HasComponent<C3ActivityReplication>(entity)) return;
            EntityManager.SetComponentEnabled<C3ActivityReplication>(entity, true);
        }
    }
}
