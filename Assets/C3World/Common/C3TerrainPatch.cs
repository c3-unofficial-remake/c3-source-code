// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    public enum C3TerrainBrushMode : byte
    {
        Raise,
        Lower,
        Flatten,
        Smooth,
        Paint,
        Block,
        Unblock,
        Reset,
        Water,
        Dry,
        Season
    }

    // One step of the editor's terrain brush: what the brush does around
    // its centre (world metres) within its radius, by an amount the client
    // scales by the time since its last step. Flatten pulls towards Level;
    // Paint gives each vertex one of Materials (a bit per season palette
    // index) at random where its height (metres) and slope (degrees) fall
    // within the ranges; Block and Unblock set land navigation cells' tags by
    // hand, Reset puts back the ones the terrain derives. Water pulls the
    // ground down towards Level, its floor, and floods it at the main water
    // level, Dry raises it back; with PaintsShore both lay the generator's
    // coast tiles again. Season gives the cells under it Painting's season,
    // which their tiles, scenery and decals show. Joins continues the
    // stroke as one undo entry.
    public readonly struct C3TerrainBrush
    {
        public const float MaximumRadius = 32f;
        // The season palette's size (C3TerrainMaterialRegistry).
        public const int Materials = 124;

        public C3TerrainBrush(C3TerrainBrushMode mode, float2 center, float radius, float amount, float level,
            uint4 materials = default, float2 heights = default, float2 slopes = default, bool joins = false,
            bool paintsShore = false, C3CellSeason painting = C3CellSeason.Winter)
        {
            Painting = painting;
            PaintsShore = paintsShore;
            Mode = mode;
            Center = center;
            Radius = radius;
            Amount = amount;
            Level = level;
            Painted = materials;
            Heights = heights;
            Slopes = slopes;
            Joins = joins;
        }

        public C3TerrainBrushMode Mode { get; }
        public float2 Center { get; }
        public float Radius { get; }
        public float Amount { get; }
        public float Level { get; }
        public uint4 Painted { get; }
        public float2 Heights { get; }
        public float2 Slopes { get; }
        public bool Joins { get; }
        public bool PaintsShore { get; }
        public C3CellSeason Painting { get; }
    }

    // The terrain as a brush step left it, from Tick on: the heights of a
    // rectangle of vertices (data coordinates, x-major as the terrain keeps
    // them) and the navigation cells whose tag changed (map indices, rising)
    // with their tags, and the materials of a rectangle of terrain cells
    // (rows from the north, x-major as the blueprint keeps them), and, when
    // the water changed, all its fields. Every peer applies the same patch,
    // so server and clients keep the one static map movement keys are
    // evaluated on.
    public readonly struct C3TerrainPatch
    {
        public C3TerrainPatch(ulong tick, int2 vertex, int2 vertices, float[] heights, int[] cells, int[] tags,
            int2 cell = default, int2 painted = default, WorldTerrainCell[]? materials = null, WorldWaterField[]? water = null,
            bool shiftsGround = true)
        {
            ShiftsGround = shiftsGround;
            Water = water;
            Tick = tick;
            Vertex = vertex;
            Vertices = vertices;
            Heights = heights;
            Cells = cells;
            Tags = tags;
            Cell = cell;
            Painted = painted;
            Materials = materials ?? Array.Empty<WorldTerrainCell>();
        }

        public ulong Tick { get; }
        public int2 Vertex { get; }
        public int2 Vertices { get; }
        public float[] Heights { get; }
        public int[] Cells { get; }
        public int[] Tags { get; }
        public int2 Cell { get; }
        public int2 Painted { get; }
        public WorldTerrainCell[] Materials { get; }
        public WorldWaterField[]? Water { get; }
        // Grounded replicas move with the surface. A replay's seek sets the
        // terrain under a replica whose poses already stand on it, and they stay.
        public bool ShiftsGround { get; }

        // The same patch, from another tick, moving grounded replicas or not.
        public C3TerrainPatch At(ulong tick, bool shiftsGround) =>
            new(tick, Vertex, Vertices, Heights, Cells, Tags, Cell, Painted, Materials, Water, shiftsGround);
    }

    // The server's terrain as the editor left it, which the world keeps
    // apart from its entities and C3MapFiles.Edited saves: until the editor
    // paints or floods, the blueprint's materials and water stand. It never
    // updates.
    [DisableAutoCreation]
    public sealed partial class C3TerrainEdits : SystemBase
    {
        // The navigation cells the passability brush set: each one's tag (x)
        // and the derived one under it (y), which height edits keep deriving
        // and Reset puts back.
        public readonly Dictionary<int, int2> NavigationOverrides = new();
        public WorldTerrainCell[]? Materials { get; set; }
        public WorldWaterField[]? Water { get; set; }

        public static C3TerrainEdits Of(EntityManager entities) =>
            entities.World.GetOrCreateSystemManaged<C3TerrainEdits>();

        // Null while the editor changed nothing.
        public static C3TerrainEdits? Existing(EntityManager entities) =>
            entities.World.GetExistingSystemManaged<C3TerrainEdits>();

        protected override void OnCreate() => Enabled = false;

        protected override void OnUpdate()
        {
        }
    }

    // A client's terrain patches, kept until its presented tick reaches
    // theirs (C3ClientTemporalSamplingSystem); the presentation gets each
    // applied one, and on subscribing those it missed while it was building.
    // It never updates.
    [DisableAutoCreation]
    public sealed partial class C3TerrainPatchQueue : SystemBase
    {
        public readonly Queue<C3TerrainPatch> Pending = new();
        private readonly List<C3TerrainPatch> unpresented = new();
        private Action<C3TerrainPatch>? applied;

        public void Subscribe(Action<C3TerrainPatch> presentation)
        {
            applied += presentation;
            foreach (C3TerrainPatch patch in unpresented) presentation(patch);
            unpresented.Clear();
        }

        public void Unsubscribe(Action<C3TerrainPatch> presentation) => applied -= presentation;

        // How many patches the client applied, for views that redraw on change.
        public int Applied { get; private set; }

        public void RaiseApplied(in C3TerrainPatch patch)
        {
            Applied++;
            if (applied == null) unpresented.Add(patch);
            else applied(patch);
        }

        public static C3TerrainPatchQueue Of(EntityManager entities) =>
            entities.World.GetOrCreateSystemManaged<C3TerrainPatchQueue>();

        protected override void OnCreate() => Enabled = false;

        protected override void OnUpdate()
        {
        }
    }
}
