// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace C3World
{
    internal sealed class C3ReplicaNavigationObstacleOwner
    {
        public C3ReplicaNavigationObstacleOwner(
            WorldEntityId entityId,
            float3 position,
            int priority,
            float cellSize,
            IReadOnlyList<int2> resolvedCellOffsets)
        {
            if (!entityId.IsValid)
            {
                throw new ArgumentException(
                    "The obstacle owner entity ID is invalid.",
                    nameof(entityId));
            }

            if (!math.all(math.isfinite(position)))
            {
                throw new ArgumentException(
                    "The obstacle owner position is invalid.",
                    nameof(position));
            }

            WorldNavigationObstacle obstacle = new(
                priority,
                cellSize,
                resolvedCellOffsets);
            EntityId = entityId;
            Position = position;
            Priority = obstacle.Priority;
            CellSize = obstacle.CellSize;
            ResolvedCellOffsets = obstacle.CellOffsets;
        }

        public WorldEntityId EntityId { get; }
        public float3 Position { get; }
        public int Priority { get; }
        public float CellSize { get; }
        public IReadOnlyList<int2> ResolvedCellOffsets { get; }

        public static IReadOnlyList<C3ReplicaNavigationObstacleOwner> From(
            CanonicalWorldGenesis genesis)
        {
            List<C3ReplicaNavigationObstacleOwner> owners = new();
            foreach (GenesisEntityDeclaration declaration in genesis.Entities)
            {
                if (declaration is BuildingGenesisEntity
                    {
                        NavigationObstacle: not null
                    } building)
                {
                    owners.Add(new C3ReplicaNavigationObstacleOwner(
                        building.EntityId,
                        building.Pose.Position,
                        building.NavigationObstacle.Priority,
                        building.NavigationObstacle.CellSize,
                        building.NavigationObstacle.CellOffsets));
                }
            }

            return owners.AsReadOnly();
        }
    }
}
