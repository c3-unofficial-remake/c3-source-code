// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    // An idle fishing boat takes the fishing order. It catches fish while it
    // sails to a random open water point, picks the next point on arrival,
    // and once full sails to its owner's nearest port and unloads the whole
    // load as food.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3UnitSimulationGroup))]
    [UpdateBefore(typeof(C3UnitSystem))]
    public partial class C3FishingSystem : SystemBase
    {
        // The next point lies 0.5..1.5 times the rules' fishing roam radius
        // away; a boat within their unload distance of its port unloads.
        private float UnloadDistance => C3WorldCatalogAccess.Get(EntityManager).Rules.FishingUnloadDistance;

        private EntityQuery boats;
        private EntityQuery ports;

        protected override void OnCreate()
        {
            boats = new EntityQueryBuilder(Allocator.Temp)
                .WithAllRW<C3FishingBoat>()
                .WithAll<C3UnitOrder, C3OrderRequest, C3LifeState, LocalTransform>()
                .WithAll<WorldEntityOwner, WorldEntityIdentity, C3NationUnitIndex, C3NavigationCompletion>()
                .WithPresent<C3NavigationGoal>()
                .WithNone<C3ExitCorridor>()
                .Build(this);
            ports = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3PortWaterPoint, C3LifeState, LocalTransform, WorldEntityOwner>()
                .Build(this);
            RequireForUpdate<C3SimulationClock>();
            RequireForUpdate<C3NavigationMap>();
        }

        protected override void OnUpdate()
        {
            if (boats.IsEmpty) return;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            float deltaSeconds = 1f / math.max(1, clock.TicksPerSecond);
            C3NavigationMap map = SystemAPI.GetSingleton<C3NavigationMap>();
            BlobAssetReference<C3CombatTerritoryBlob> peaceTerritory =
                SystemAPI.TryGetSingleton(out C3PeacePeriod peace) && peace.IsActive(clock.Tick) &&
                SystemAPI.TryGetSingleton(out C3CombatTerritoryGrid territory) ? territory.Blob : default;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            using NativeArray<Entity> values = boats.ToEntityArray(Allocator.Temp);
            foreach (Entity boat in values)
            {
                if (!EntityManager.GetComponentData<C3LifeState>(boat).IsAlive ||
                    EntityManager.GetBuffer<C3OrderRequest>(boat).Length != 0)
                {
                    continue;
                }

                DynamicBuffer<C3UnitOrder> orders = EntityManager.GetBuffer<C3UnitOrder>(boat);
                if (orders.Length == 0)
                {
                    // An idle fishing boat goes fishing.
                    C3OrderCommands.Fish(EntityManager, boat);
                    continue;
                }

                if (orders[0].Kind != C3UnitOrderKind.Fish) continue;
                uint owner = EntityManager.GetComponentData<WorldEntityOwner>(boat).SlotId.Value;
                C3NationUnitId id = C3WorldCatalogAccess.IdOf(EntityManager, boat);
                if (!catalogs.NationUnits.TryGet(id, out C3NationUnit? definition) ||
                    definition.Definition.Fishing is not C3FishingDefinition fishing ||
                    !C3EconomyAuthority.TryGetPlayer(EntityManager, owner, out Entity player,
                        out C3PlayerEconomyState economy))
                {
                    continue;
                }

                // The fishing research rounds both values.
                float factor = economy.DefinitionResearch(id).FishingFactor;
                int load = (int)math.round(fishing.Load * factor);
                int foodPerSecond = (int)math.round(fishing.FoodPerSecond * factor);
                C3FishingBoat state = EntityManager.GetComponentData<C3FishingBoat>(boat);
                int caught = state.Load;
                float2 position = EntityManager.GetComponentData<LocalTransform>(boat).Position.xz;
                ulong boatId = EntityManager.GetComponentData<WorldEntityIdentity>(boat).Id.Value;
                if (state.Load >= load)
                {
                    state.Load = load;
                    if (clock.Tick < state.RetryTick)
                    {
                        // Waiting out a short leg.
                    }
                    else if (!TryNearestPort(owner, position, out float2 point))
                    {
                        // No port to unload at, so the full boat waits.
                        C3NavigationCommands.ClearGoal(EntityManager, boat);
                    }
                    else if (math.distancesq(position, point) < UnloadDistance * UnloadDistance)
                    {
                        EntityManager.GetBuffer<C3ResourceDeliveryRequest>(player).Add(new C3ResourceDeliveryRequest
                        {
                            Source = C3ResourceStatistic.Fished,
                            Kind = C3ResourceKind.Food,
                            Amount = state.Load
                        });
                        state = default;
                        Roam(boat, boatId, new PlayerSlotId(owner), position, clock.Tick, ref map.Blob.Value, peaceTerritory);
                    }
                    else if (Arrived(boat) && EntityManager.IsComponentEnabled<C3NavigationGoal>(boat))
                    {
                        // The leg ended short of the point (blocked, or
                        // reached beside it): clear it and sail again later.
                        C3NavigationCommands.ClearGoal(EntityManager, boat);
                        state.RetryTick = clock.Tick + clock.TicksPerSecond;
                    }
                    else
                    {
                        Navigate(boat, position, point);
                    }
                }
                else if (Arrived(boat))
                {
                    Roam(boat, boatId, new PlayerSlotId(owner), position, clock.Tick, ref map.Blob.Value, peaceTerritory);
                }
                else
                {
                    float catchAmount = foodPerSecond * deltaSeconds + state.Fraction;
                    int whole = (int)math.floor(catchAmount);
                    state.Load += whole;
                    state.Fraction = catchAmount - whole;
                }

                EntityManager.SetComponentData(boat, state);
                // The unit panel shows the catch.
                if (state.Load != caught && EntityManager.HasComponent<C3CombatReplication>(boat))
                    EntityManager.SetComponentEnabled<C3CombatReplication>(boat, true);
            }
        }

        // The current leg is over: no goal, or its goal completed.
        private bool Arrived(Entity boat)
        {
            if (!EntityManager.IsComponentEnabled<C3NavigationGoal>(boat)) return true;
            C3NavigationGoal goal = EntityManager.GetComponentData<C3NavigationGoal>(boat);
            C3NavigationCompletion completion = EntityManager.GetComponentData<C3NavigationCompletion>(boat);
            return completion.Revision == goal.Revision && completion.Outcome != C3NavigationOutcome.None;
        }

        private void Roam(Entity boat, ulong boatId, PlayerSlotId owner, float2 position, ulong tick,
            ref C3NavigationMapBlob map, BlobAssetReference<C3CombatTerritoryBlob> peaceTerritory)
        {
            var random = C3Fleet.Random(boatId, tick);
            float radius = (0.5f + random.NextFloat()) * C3WorldCatalogAccess.Get(EntityManager).Rules.FishingRoamRadius;
            if (C3Fleet.TryRandomWaterPoint(ref map, position, radius, peaceTerritory, owner, ref random, out float2 point))
            {
                Navigate(boat, position, point);
            }
            else
            {
                C3NavigationCommands.ClearGoal(EntityManager, boat);
            }
        }

        private void Navigate(Entity boat, float2 position, float2 destination)
        {
            C3NavigationGoal current = EntityManager.GetComponentData<C3NavigationGoal>(boat);
            if (EntityManager.IsComponentEnabled<C3NavigationGoal>(boat) &&
                current.Kind == C3NavigationGoalKind.Fishing &&
                math.distancesq(current.Destination, destination) < 0.000001f)
            {
                return;
            }

            C3NavigationCommands.SetGoal(EntityManager, boat, new C3NavigationGoal
            {
                Kind = C3NavigationGoalKind.Fishing,
                Destination = destination,
                TargetDirection = math.normalizesafe(destination - position, new float2(0f, 1f)),
                Revision = current.Revision == uint.MaxValue ? 1u : current.Revision + 1u
            });
            C3UnitActivityCommands.SetKind(EntityManager, boat, C3UnitActivityKind.Navigating);
        }

        // The owner's nearest port by its centre; the boat unloads at that
        // port's water point.
        private bool TryNearestPort(uint owner, float2 position, out float2 point)
        {
            using NativeArray<Entity> candidates = ports.ToEntityArray(Allocator.Temp);
            float best = float.MaxValue;
            point = default;
            bool found = false;
            foreach (Entity port in candidates)
            {
                C3PortWaterPoint water = EntityManager.GetComponentData<C3PortWaterPoint>(port);
                float distance = math.distancesq(EntityManager.GetComponentData<LocalTransform>(port).Position.xz, position);
                if (water.Valid == 0 || distance >= best ||
                    EntityManager.GetComponentData<WorldEntityOwner>(port).SlotId.Value != owner ||
                    !EntityManager.GetComponentData<C3LifeState>(port).IsAlive)
                {
                    continue;
                }

                best = distance;
                point = water.Point;
                found = true;
            }

            return found;
        }
    }
}
