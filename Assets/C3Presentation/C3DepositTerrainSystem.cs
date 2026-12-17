// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace C3Presentation
{
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateBefore(typeof(C3Replication.C3ClientTemporalSamplingSystem))]
    internal partial class C3DepositTerrainSystem : SystemBase
    {
        private EntityQuery deposits;
        private C3TerrainInstance terrain = null!;
        private C3DepositTerrain shapes = null!;
        private NamedIdCatalog catalog = null!;
        private Action<IReadOnlyList<(int Chunk, Mesh? Old)>> changed = null!;
        private readonly Dictionary<Entity, (LocalTransform Pose, int[] Corners)> stamped = new();
        private readonly HashSet<Entity> present = new();
        private readonly List<Entity> removed = new();
        private readonly HashSet<int> dirty = new();
        private readonly Dictionary<int, RectInt> chunks = new();
        private C3MoveOrderFeedback? previewSource;
        private readonly List<(string Model, RigidTransform Pose)> previewPoses = new();
        private readonly Dictionary<(string Model, RigidTransform Pose), int[]> previewStamps = new();
        private readonly HashSet<(string Model, RigidTransform Pose)> previewPresent = new();
        private readonly List<(string Model, RigidTransform Pose)> previewRemoved = new();
        internal C3Heightmap Surface => terrain.Heightmap;
        internal C3TerrainInstance Terrain => terrain;
        // The map's water, for a Landscape template's ghost water (C3PatternTerrainGhost).
        internal C3Water.C3WaterInstance? Water { get; set; }

        // The corners a deposit of this model cuts at this pose, and the tile it cuts them with, as a placed one does.
        internal (int[] Corners, byte Hole) Cutout(string model, in RigidTransform pose) =>
            (shapes.Corners(model, pose, terrain.Heightmap.Width, terrain.Heightmap.Height), shapes.Hole(model));

        internal void SetPreviewSource(C3MoveOrderFeedback? source) => previewSource = source;

        protected override void OnCreate() => deposits = GetEntityQuery(typeof(C3ResourceDeposit), typeof(LocalTransform));

        internal void Configure(NamedIdCatalog catalog, C3Scenery scenery, C3TerrainInstance terrain, IReadOnlyList<C3Objects.C3MapObjectRecord> objects,
            Action<IReadOnlyList<(int Chunk, Mesh? Old)>> changed)
        {
            this.terrain = terrain;
            this.catalog = catalog;
            this.changed = changed;
            shapes = new C3DepositTerrain(terrain.Assets, terrain.Season, scenery);
            C3Heightmap map = terrain.Heightmap;
            shapes.RestoreGround(map.Width, map.Height, map.BaseCell, map.SetBaseCell, objects);
        }

        protected override void OnUpdate()
        {
            if (shapes == null) return;
            C3Heightmap map = terrain.Heightmap;
            present.Clear();
            dirty.Clear();
            using NativeArray<Entity> entities = deposits.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                present.Add(entity);
                LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(entity);
                if (EntityManager.HasComponent<C3EntitiesGraphicsBinding>(entity))
                    pose = EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(entity).GroundedTransform(pose);
                if (stamped.TryGetValue(entity, out var old))
                {
                    if (math.all(pose.Position.xz == old.Pose.Position.xz) && pose.Rotation.Equals(old.Pose.Rotation)) continue;
                    Stamp(old.Corners, -1, 0);
                }
                string content = catalog.Content(EntityManager.GetComponentData<WorldContentReference>(entity).Id).Value;
                string model = content[(content.LastIndexOf('/') + 1)..];
                int[] corners = shapes.Corners(model,
                    new RigidTransform(pose.Rotation, pose.Position), map.Width, map.Height);
                Stamp(corners, 1, shapes.Hole(model));
                stamped[entity] = (pose, corners);
            }
            removed.Clear();
            foreach ((Entity entity, var stamp) in stamped)
                if (!present.Contains(entity)) { Stamp(stamp.Corners, -1, 0); removed.Add(entity); }
            foreach (Entity entity in removed) stamped.Remove(entity);

            previewPoses.Clear();
            previewSource?.CollectObjectPreviews(previewPoses);
            previewPresent.Clear();
            foreach (var preview in previewPoses)
            {
                if (shapes.Scenery.DepositKind(preview.Model) == 0 || !previewPresent.Add(preview)) continue;
                if (previewStamps.ContainsKey(preview)) continue;
                int[] corners = shapes.Corners(preview.Model, preview.Pose, map.Width, map.Height);
                Stamp(corners, 1, shapes.Hole(preview.Model));
                previewStamps.Add(preview, corners);
            }
            previewRemoved.Clear();
            foreach (var preview in previewStamps)
                if (!previewPresent.Contains(preview.Key))
                {
                    Stamp(preview.Value, -1, 0);
                    previewRemoved.Add(preview.Key);
                }
            foreach (var preview in previewRemoved) previewStamps.Remove(preview);

            int size = C3TerrainBuilder.ChunkCellCount;
            int across = (map.Width + size - 1) / size;
            chunks.Clear();
            foreach (int corner in dirty)
            {
                int cell = corner / 4;
                int cx = cell / map.Height, cy = cell % map.Height;
                int chunk = cy / size * across + cx / size;
                if (chunks.TryGetValue(chunk, out RectInt cells))
                {
                    cells.xMin = Math.Min(cells.xMin, cx);
                    cells.yMin = Math.Min(cells.yMin, cy);
                    cells.xMax = Math.Max(cells.xMax, cx + 1);
                    cells.yMax = Math.Max(cells.yMax, cy + 1);
                }
                else cells = new RectInt(cx, cy, 1, 1);
                chunks[chunk] = cells;
            }
            foreach (RectInt cells in chunks.Values)
            {
                var rebuilt = terrain.RebuildArea(cells.xMin, map.Height - cells.yMax,
                    cells.xMax, map.Height - cells.yMin);
                changed(rebuilt);
                foreach ((int _, Mesh? old) in rebuilt) if (old != null) C3Runtime.C3GeneratedObject.Destroy(old);
            }

            void Stamp(int[] corners, int delta, byte hole)
            {
                foreach (int corner in corners)
                {
                    map.DepositHoles.TryGetValue(corner, out var before);
                    int after = before.Count + delta;
                    if (after == 0) map.DepositHoles.Remove(corner);
                    else map.DepositHoles[corner] = (after, before.Count == 0 ? hole : before.Material);
                    if (before.Count == 0 || after == 0) dirty.Add(corner);
                }
            }
        }
    }
}
