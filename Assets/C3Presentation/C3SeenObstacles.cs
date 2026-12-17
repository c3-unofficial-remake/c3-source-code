// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3Objects;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace C3Presentation
{
    // The dynamic obstacles a placement ghost may weigh: those in cells the
    // player sees, and the player's own wherever they stand, an unfinished
    // site lending no sight. A refusal for something in fog would tell that
    // it stands there, so fogged cells are left to the authority; seen
    // buildings keep their footprint and clearance. Copied again only for
    // another obstacle state or fog view.
    internal sealed class C3SeenObstacles : IDisposable
    {
        private NativeArray<int> seen;
        private ulong revision;
        private int fogChanges = -1;
        private uint controlled;

        // controlled: the sides the player commands; their obstacles, sites
        // it predicted before the authority answers included, count in fog.
        public C3NavigationDynamicTags Of(EntityManager entityManager, C3NavigationObstacleSystem obstacles,
            BlobAssetReference<C3NavigationMapBlob> map, C3ControlSet controlledSlots)
        {
            C3NavigationDynamicTags all = obstacles.DynamicTags;
            C3ClientFogSystem? fog = entityManager.World.GetExistingSystemManaged<C3ClientFogSystem>();
            C3ClientFogView view = fog?.View ?? default;
            if (!view.Pixels.IsCreated || !all.IsCreated || !map.IsCreated) return all;
            NativeArray<int>.ReadOnly tags = all.Tags;
            if (!seen.IsCreated || seen.Length != tags.Length)
            {
                if (seen.IsCreated) seen.Dispose();
                seen = new NativeArray<int>(tags.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                fogChanges = -1;
            }
            ulong current = obstacles.Snapshot.Revision;
            if (current != revision || fog!.Changes != fogChanges || controlledSlots.Mask != controlled)
            {
                new MaskJob { Tags = tags, Seen = seen, Map = map, Fog = view }.Schedule(seen.Length, 4096).Complete();
                RestoreOwn(entityManager, obstacles, tags, controlledSlots);
                revision = current;
                fogChanges = fog!.Changes;
                controlled = controlledSlots.Mask;
            }
            return all.WithTags(seen);
        }

        private void RestoreOwn(EntityManager entityManager, C3NavigationObstacleSystem obstacles, NativeArray<int>.ReadOnly tags,
            C3ControlSet controlledSlots)
        {
            using EntityQuery all = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationObstacle>());
            using NativeArray<Entity> entities = all.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                // A replica says whose it is to the interface; a predicted
                // site carries only its side.
                bool own = entityManager.HasComponent<C3Owner>(entity)
                    ? entityManager.GetComponentData<C3Owner>(entity).PlayerIndex == C3SelectionSystem.InterfacePlayerIndex
                    : entityManager.HasComponent<WorldEntityOwner>(entity) &&
                      controlledSlots.Contains(entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId);
                if (!own || obstacles.CellsOf(entity) is not IReadOnlyList<int> cells) continue;
                foreach (int cell in cells)
                    if (cell >= 0 && cell < seen.Length) seen[cell] = tags[cell];
            }
        }

        public void Dispose()
        {
            if (seen.IsCreated) seen.Dispose();
        }

        [BurstCompile]
        private struct MaskJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int>.ReadOnly Tags;
            public NativeArray<int> Seen;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Map;
            public C3ClientFogView Fog;

            public void Execute(int index)
            {
                int tag = Tags[index];
                if (tag != 0 && !Fog.IsVisible(C3NavigationMapQueries.CellToWorld(ref Map.Value, index).xz)) tag = 0;
                Seen[index] = tag;
            }
        }
    }
}
