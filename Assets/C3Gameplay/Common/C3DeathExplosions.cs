// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public enum C3DeathExplosionKind : byte { Debris, Blast, Fragment }

    // Authority-only flights are excluded from replication and vision.
    public struct C3ExplosionFlight : IComponentData
    {
        public C3DeathExplosionKind Kind;
    }

    public struct C3SimulatedPoint : IComponentData { }

    public struct C3DeathExplosionEmission
    {
        public float3 Position;
        public float3 Velocity;
        public int Node;
        public uint Seed;
    }

    public static class C3DeathExplosions
    {
        public static float BoundsHeight(ref C3GameplayDefinitionBlob definition, float scale) =>
            math.max(0, definition.AimBoundsMaximum.y * scale - math.min(definition.AimBoundsMinimum.y * scale, 0));

        // turn: the building's quarter turns (C3BuildingTurn).
        public static void Building(NativeList<C3DeathExplosionEmission> emissions,
            float3 origin, C3ConstructionDefinition definition, int turn, float height, uint seed,
            ref C3NationUnitCatalogBlob catalog, float2 halfMap)
        {
            var random = new Random(seed == 0 ? 1 : seed);
            var parameters = catalog.ExplosionParameters;
            int width = (turn & 1) == 0 ? definition.CollisionMaskSize.x : definition.CollisionMaskSize.y;
            foreach (int2 cell in definition.Footprint)
            for (int quarter = 0; quarter < 4; quarter++)
            {
                if (random.NextFloat() >= parameters.DeathCellChance) continue;
                float3 position = AtCell(origin, C3BuildingTurn.Turn(cell, turn), width, quarter, height,
                    random.NextFloat(), parameters);
                position.xz = math.clamp(position.xz, -halfMap, halfMap);
                int node = catalog.BuildingDeathNodes[random.NextInt(catalog.BuildingDeathNodes.Length)];
                Emit(emissions, position, node, ref catalog, ref random);
            }
        }

        public static float3 AtCell(float3 ownerPosition, int2 footprintCell, int collisionMaskWidth,
            int quarter, float aabbHeight, float randomValue, C3ExplosionParameters parameters)
        {
            float cellSize = parameters.CellSize;
            float x = ownerPosition.x + (footprintCell.x + (collisionMaskWidth % 2 == 0 ? 1 : 0)) * cellSize;
            float z = -ownerPosition.z + footprintCell.y * cellSize;
            x = math.floor(x / cellSize) * cellSize + parameters.QuarterOffset + quarter / 2 * parameters.QuarterStride;
            z = math.floor(z / cellSize) * cellSize + parameters.QuarterOffset + quarter % 2 * parameters.QuarterStride;
            float y = ownerPosition.y + parameters.DeathBaseHeight +
                math.max(0, (parameters.DeathHeightOffset - randomValue) * math.max(0, aabbHeight) * parameters.DeathHeightScale) +
                math.max(0, (-ownerPosition.z - z) * parameters.DeathDepthHeightScale);
            return new float3(x, y, -z);
        }

        public static void Ship(NativeList<C3DeathExplosionEmission> emissions, float3 origin, uint seed,
            ref C3NationUnitCatalogBlob catalog, float2 halfMap)
        {
            var random = new Random(seed == 0 ? 1 : seed);
            var parameters = catalog.ExplosionParameters;
            for (int index = 0; index < parameters.ShipEmissionCount; index++)
            {
                float3 position = origin + new float3(parameters.ShipOffset - random.NextFloat() * parameters.ShipSpread,
                    parameters.ShipHeight, -(parameters.ShipOffset - random.NextFloat() * parameters.ShipSpread));
                position.xz = math.clamp(position.xz, -halfMap, halfMap);
                int node = catalog.ShipDeathNodes[random.NextInt(catalog.ShipDeathNodes.Length)];
                Emit(emissions, position, node, ref catalog, ref random);
            }
        }

        public static float3 DebrisVelocity(uint seed, float speed)
        {
            var random = new Random(seed == 0 ? 1 : seed);
            return new float3(random.NextFloat(-1, 1), random.NextFloat(), -random.NextFloat(-1, 1)) * speed;
        }

        private static void Emit(NativeList<C3DeathExplosionEmission> emissions, float3 position, int node,
            ref C3NationUnitCatalogBlob catalog, ref Random random)
        {
            uint seed = random.NextUInt(1, uint.MaxValue);
            emissions.Add(new C3DeathExplosionEmission
            {
                Position = position, Node = node, Seed = seed,
                Velocity = catalog.Projectiles[node].Propagation == C3ProjectilePropagation.Debris
                    ? DebrisVelocity(seed, catalog.Projectiles[node].Speed) : float3.zero
            });
        }
    }
}
