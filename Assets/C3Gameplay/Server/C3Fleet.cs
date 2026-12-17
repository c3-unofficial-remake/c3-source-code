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
    internal static class C3Fleet
    {
        // An entity-scoped stream for one decision at one tick.
        public static Random Random(ulong entityId, ulong tick) =>
            new(math.max(1u, C3CombatMath.Seed(entityId << 32 ^ tick)));

        // Autonomous destinations must stay on the ship's side of peace
        // borders; neutral water remains available.
        public static bool TryRandomWaterPoint(ref C3NavigationMapBlob map, float2 center, float radius,
            BlobAssetReference<C3CombatTerritoryBlob> peaceTerritory, PlayerSlotId owner,
            ref Random random, out float2 point)
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                math.sincos(random.NextFloat(2f * math.PI), out float sin, out float cos);
                point = center + new float2(cos, sin) * radius;
                if (C3NavigationMapQueries.TryWorldToCell(ref map, new float3(point.x, 0f, point.y),
                        out C3NavigationCell cell) &&
                    C3NavigationMapQueries.GetTag(ref map, cell) == C3NavigationTraversalProfiles.WaterTag &&
                    (!peaceTerritory.IsCreated || !peaceTerritory.Value.TryGetOwner(point, out uint cellOwner) ||
                        cellOwner == peaceTerritory.Value.Region(owner.Value)))
                {
                    return true;
                }
            }

            point = center;
            return false;
        }
    }

    // An idle ship standing off open water sails back to a random water
    // point 5, else 15, away. It sails there straight, as no path leads off
    // the land.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3UnitSimulationGroup))]
    [UpdateBefore(typeof(C3UnitSystem))]
    public partial class C3ShipAshoreSystem : SystemBase
    {
        // Each ship looks as often as the rules' ship-ashore check says.

        private EntityQuery ships;

        protected override void OnCreate()
        {
            ships = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Ship, C3UnitOrder, C3UnitActivity, C3LifeState>()
                .WithAll<LocalTransform, WorldEntityIdentity, WorldEntityOwner, C3NavigationRequest>()
                .WithPresent<C3NavigationGoal>()
                .WithNone<C3Interior, C3ExitCorridor>()
                .Build(this);
            RequireForUpdate<C3SimulationClock>();
            RequireForUpdate<C3NavigationMap>();
        }

        protected override void OnUpdate()
        {
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            ulong period = (ulong)math.max(1, math.ceil(
                C3WorldCatalogAccess.Get(EntityManager).Rules.ShipAshoreCheckSeconds * clock.TicksPerSecond));
            C3NavigationMap map = SystemAPI.GetSingleton<C3NavigationMap>();
            BlobAssetReference<C3CombatTerritoryBlob> peaceTerritory =
                SystemAPI.TryGetSingleton(out C3PeacePeriod peace) && peace.IsActive(clock.Tick) &&
                SystemAPI.TryGetSingleton(out C3CombatTerritoryGrid territory) ? territory.Blob : default;
            using NativeArray<Entity> values = ships.ToEntityArray(Allocator.Temp);
            foreach (Entity ship in values)
            {
                ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(ship).Id.Value;
                // Each ship on its own beat, as the original staggers the first look.
                if ((clock.Tick + math.hash(new uint2((uint)id, (uint)(id >> 32)))) % period != 0 ||
                    !EntityManager.GetComponentData<C3LifeState>(ship).IsAlive ||
                    EntityManager.GetBuffer<C3UnitOrder>(ship).Length != 0 ||
                    EntityManager.GetComponentData<C3UnitActivity>(ship).Kind != C3UnitActivityKind.Idle ||
                    EntityManager.GetBuffer<C3NavigationRequest>(ship).Length != 0)
                    continue;
                float2 position = EntityManager.GetComponentData<LocalTransform>(ship).Position.xz;
                if (C3NavigationMapQueries.TryWorldToCell(ref map.Blob.Value, new float3(position.x, 0f, position.y),
                        out C3NavigationCell cell) &&
                    C3NavigationMapQueries.GetTag(ref map.Blob.Value, cell) == C3NavigationTraversalProfiles.WaterTag)
                    continue;
                Random random = C3Fleet.Random(id, clock.Tick);
                PlayerSlotId owner = EntityManager.GetComponentData<WorldEntityOwner>(ship).SlotId;
                if (!C3Fleet.TryRandomWaterPoint(ref map.Blob.Value, position, 5f, peaceTerritory, owner,
                        ref random, out float2 water) &&
                    !C3Fleet.TryRandomWaterPoint(ref map.Blob.Value, position, 15f, peaceTerritory, owner,
                        ref random, out water))
                    continue;
                uint revision = EntityManager.GetComponentData<C3NavigationGoal>(ship).Revision;
                if (revision == uint.MaxValue)
                    throw new System.InvalidOperationException("The navigation goal revision space is exhausted.");
                C3NavigationCommands.SetDirectGoal(EntityManager, ship, new C3NavigationGoal
                {
                    Kind = C3NavigationGoalKind.Move,
                    Destination = water,
                    TargetDirection = math.normalizesafe(water - position, new float2(0f, 1f)),
                    Revision = revision + 1
                }, water);
                C3UnitActivityCommands.SetKind(EntityManager, ship, C3UnitActivityKind.Navigating);
            }
        }
    }
}
