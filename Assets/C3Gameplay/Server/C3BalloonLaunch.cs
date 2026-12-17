// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    internal static class C3BalloonLaunch
    {
        // The original's launch ring starts at the academy's bounding radius
        // and steps round and out as the rules say (C3BalloonLaunchRule); the
        // first try is one step out along +X. The placement probe is tested
        // at the navigation cells.
        private const float ProbeStep = 0.5f;

        public static void Launch(EntityManager entities, Entity academy, uint playerSlot, ulong tick)
        {
            using EntityQuery maps = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            using EntityQuery terrains = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            using EntityQuery catalogs = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            C3BalloonLaunchRule rule = C3WorldCatalogAccess.Get(entities).Rules.Balloon;
            if (!C3WorldCatalogAccess.NamedIds(entities)
                    .TryResolve(new ContentKey(rule.Content), out ContentId content))
                throw new InvalidOperationException("The balloon content entry is unavailable.");
            C3NavigationObstacleSystem obstacles = entities.World.GetExistingSystemManaged<C3NavigationObstacleSystem>() ??
                throw new InvalidOperationException("Balloons need the navigation obstacle system.");
            ref C3NavigationMapBlob navigation = ref maps.GetSingleton<C3NavigationMap>().Blob.Value;

            float2 center = entities.GetComponentData<LocalTransform>(academy).Position.xz;
            float2 position = default;
            int definition = entities.GetComponentData<C3NationUnitIndex>(academy).BlobArrayIndex;
            float radius = catalogs.GetSingleton<C3NationUnitCatalogReference>()
                .Blob.Value.DefinitionAt(definition).BoundingRadius;
            for (int attempt = 0; ; attempt++)
            {
                radius += rule.RingStep;
                // The original's angles turn from its +X toward its +Z, which
                // is Unity -Z, and so does its drift.
                if (attempt > rule.Tries)
                {
                    float last = math.radians(rule.GiveUpAngle);
                    position = center + radius * new float2(math.cos(last), -math.sin(last));
                    break;
                }
                float angle = math.radians(attempt * rule.AngleStep);
                float drift = math.max(0, attempt - rule.DriftAfter) * rule.RingStep;
                position = center + radius * new float2(math.cos(angle), -math.sin(angle)) + new float2(drift, -drift);
                if (IsFree(position, rule.ProbeSize / 2, ref navigation, obstacles.DynamicTags)) break;
            }

            // The original creates it at height 0 and never puts it on the
            // ground (balloon.prop disables the offset property), so it
            // inflates out of the ground and clips through hills. This puts it
            // on the ground (or the water at height 0), and the client keeps
            // its flight there.
            float ground = math.max(C3ConstructionPlacement.TerrainHeight(
                ref terrains.GetSingleton<C3CombatTerrain>().Blob.Value, position), 0f);
            Create(entities, content, new PlayerSlotId(playerSlot), LocalTransform.FromPosition(new float3(position.x, ground, position.y)),
                new C3Balloon { LaunchTick = tick });
        }

        internal static Entity Create(EntityManager entities, ContentId content, PlayerSlotId owner, LocalTransform pose, C3Balloon flight)
        {
            using NativeList<ComponentType> types = C3ObjectSpawner.Types(Allocator.Temp);
            C3ObjectSpawner.Include(types, ComponentType.ReadWrite<WorldEntityOwner>());
            C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3Balloon>());
            Entity balloon = C3ObjectSpawner.Create(entities, types, C3ObjectSpawner.AllocateId(entities), content,
                WorldObjectKind.Miscellaneous, pose);
            // The researcher's: it is no object anyone builds, so it has no
            // definition and nothing of research.
            entities.SetComponentData(balloon, new WorldEntityOwner { SlotId = owner });
            // Clients time the balloon's inflation and flight from its launch.
            entities.SetComponentData(balloon, flight);
            entities.SetName(balloon, "C3 Balloon");
            return balloon;
        }

        private static bool IsFree(float2 position, float half, ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags)
        {
            for (float z = -half; z <= half; z += ProbeStep)
                for (float x = -half; x <= half; x += ProbeStep)
                {
                    if (!C3NavigationMapQueries.TryWorldToCell(ref navigation,
                            new float3(position.x + x, 0f, position.y + z), out C3NavigationCell cell) ||
                        C3NavigationMapQueries.IsBlocked(ref navigation, dynamicTags, cell))
                        return false;
                }
            return true;
        }
    }
}
