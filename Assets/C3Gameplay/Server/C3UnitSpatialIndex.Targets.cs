// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    internal sealed partial class C3UnitSpatialIndex
    {
        public bool TryGetEntity(ulong id, out Entity entity) =>
            entitiesById.TryGetValue(id, out entity);

        public bool TryGetEntry(Entity entity, out C3UnitSpatialEntry entry) =>
            Grid.entries.TryGetValue(entity, out entry);

        public void CollectCircle(
            float2 center,
            float radius,
            HashSet<Entity> candidates)
        {
            CollectBounds(center - radius, center + radius, candidates);
        }

        public void CollectRectangle(
            float2 minimum,
            float2 maximum,
            HashSet<Entity> candidates)
        {
            CollectBounds(minimum, maximum, candidates);
        }
    }

    // A projectile's hull sweep: only buildings and ships carry hulls it
    // strikes, and the units filling its padded box (hundreds under
    // massed fire) are dropped here rather than gathered.
    internal static class C3HullSweep
    {
        public static void Collect(
            float3 start,
            float3 end,
            float radius,
            in C3UnitSpatialTargetCells targetCells,
            in NativeParallelHashMap<Entity, C3UnitSpatialIndex.C3UnitSpatialEntry> entries,
            ref ComponentLookup<C3NationUnitIndex> definitions,
            ref C3NationUnitCatalogBlob catalog,
            ref NativeList<Entity> candidates)
        {
            candidates.Clear();
            // The padded box spans hundreds of fine cells, nearly all empty:
            // walk the coarse target cells instead and keep the members whose
            // fine range meets the box.
            C3UnitSpatialIndex.C3UnitSpatialCellRange range = C3UnitSpatialIndex.C3UnitSpatialCellRange.From(
                math.min(start.xz, end.xz) - radius,
                math.max(start.xz, end.xz) + radius);
            int2 first = C3UnitSpatialIndex.C3UnitSpatialTarget.First(range);
            int2 last = C3UnitSpatialIndex.C3UnitSpatialTarget.Last(range);
            for (int row = first.y; row <= last.y; row++)
            for (int column = first.x; column <= last.x; column++)
            {
                if (!targetCells.TryGetCell(new int2(column, row), out var list)) continue;
                for (int item = list.Length - 1; item >= 0; item--)
                {
                    C3UnitSpatialIndex.C3UnitSpatialTarget member = list[item];
                    // Visit a member in the first of its cells the box covers.
                    if (math.any(math.max(member.FirstCell, first) != new int2(column, row))) continue;
                    C3UnitSpatialIndex.C3UnitSpatialCellRange occupied = entries[member.Entity].Range;
                    if (!math.all(occupied.Minimum <= range.Maximum) || !math.all(occupied.Maximum >= range.Minimum) ||
                        !definitions.TryGetComponent(member.Entity, out C3NationUnitIndex index) || !index.IsResolved)
                        continue;
                    ref C3GameplayDefinitionBlob definition = ref catalog.DefinitionAt(index.BlobArrayIndex);
                    if ((definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0 ||
                        definition.CorpseProfile == C3CorpseProfile.Ship)
                        candidates.Add(member.Entity);
                }
            }
        }
    }
}
