// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace C3Presentation
{
    // Attacker -> combat target, from the replicated combat state.
    public sealed class C3DebugTargetsLayer : C3DebugOverlayLayer
    {
        private NativeParallelHashMap<ulong, float3> positions;
        private EntityQuery identities;
        private EntityQuery attackers;

        internal C3DebugTargetsLayer() : base("targets", "Attack targets")
        {
        }

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.Client;

        public Color32 Color { get; set; } = new(255, 220, 40, 255);

        // Only these attackers when set (C3Director narrows it).
        public HashSet<ulong>? Attackers { get; set; }

        protected override void CreateQueries(EntityManager entities)
        {
            identities = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>());
            attackers = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatRuntime>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<LocalTransform>());
            positions = new NativeParallelHashMap<ulong, float3>(4096, Allocator.Persistent);
        }

        protected override void ReleaseQueries()
        {
            identities.Dispose();
            attackers.Dispose();
        }

        protected override void ReleaseContainers() => positions.Dispose();

        protected override void DrawLines(World world, C3DebugLines lines)
        {
            positions.Clear();
            using (NativeArray<WorldEntityIdentity> ids = identities.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp))
            using (NativeArray<LocalTransform> transforms = identities.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                if (positions.Capacity < ids.Length) positions.Capacity = ids.Length;
                for (int index = 0; index < ids.Length; index++) positions.TryAdd(ids[index].Id.Value, transforms[index].Position);
            }

            using NativeArray<C3CombatRuntime> combat = attackers.ToComponentDataArray<C3CombatRuntime>(Allocator.Temp);
            using NativeArray<WorldEntityIdentity> sources = attackers.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            using NativeArray<LocalTransform> places = attackers.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            float3 lift = new(0f, 1.6f, 0f);
            for (int index = 0; index < combat.Length; index++)
            {
                ulong target = combat[index].TargetEntityId;
                float3 from = places[index].Position;
                if (target == 0 || !lines.InView(from.xz)) continue;
                if (Attackers != null && !Attackers.Contains(sources[index].Id.Value)) continue;
                if (positions.TryGetValue(target, out float3 to)) lines.Line(from + lift, to + lift, Color);
            }
        }
    }

    // Replicated collision radii: green while a unit collides, grey while it
    // is out of collision (building, or inside a host).
    public sealed class C3DebugCollisionLayer : C3DebugOverlayLayer
    {
        internal static readonly Color32 Colliding = new(80, 230, 90, 255);
        internal static readonly Color32 Exempt = new(160, 160, 160, 255);
        private EntityQuery bodies;

        internal C3DebugCollisionLayer() : base("collision", "Collision")
        {
        }

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.Client;

        // Unit radii are a few decimetres and hide under the models: a post
        // above each unit shows its state from any distance.
        internal static void Marker(C3DebugLines lines, float3 position, Color32 color) =>
            lines.Line(position + new float3(0f, 0.1f, 0f), position + new float3(0f, 2.6f, 0f), color);

        protected override void CreateQueries(EntityManager entities) =>
            bodies = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicatedCollisionShape>(),
                ComponentType.ReadOnly<LocalTransform>());

        protected override void ReleaseQueries() => bodies.Dispose();

        protected override void DrawLines(World world, C3DebugLines lines)
        {
            EntityManager entities = world.EntityManager;
            using NativeArray<Entity> units = bodies.ToEntityArray(Allocator.Temp);
            using NativeArray<C3ReplicatedCollisionShape> shapes = bodies.ToComponentDataArray<C3ReplicatedCollisionShape>(Allocator.Temp);
            using NativeArray<LocalTransform> places = bodies.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            float3 lift = new(0f, 0.1f, 0f);
            for (int index = 0; index < units.Length; index++)
            {
                float3 position = places[index].Position;
                if (!lines.InView(position.xz)) continue;
                bool exempt = entities.HasComponent<C3ReplicatedUnitActivityStep>(units[index]) &&
                    entities.GetComponentData<C3ReplicatedUnitActivityStep>(units[index]) is var step &&
                    (step.HostEntityId != 0 || step.Kind == C3UnitActivityKind.Building);
                Color32 color = exempt ? Exempt : Colliding;
                lines.Circle(position + lift, shapes[index].Radius, color);
                Marker(lines, position, color);
            }
        }
    }

    // The server's collision bodies: movable green, immovable orange, out of
    // collision grey, with the broadphase radius on request.
    public sealed class C3DebugServerCollisionLayer : C3DebugOverlayLayer
    {
        private static readonly Color32 Immovable = new(255, 150, 40, 255);
        private readonly C3DebugOverlayOption broadphase;
        private EntityQuery bodies;

        internal C3DebugServerCollisionLayer() : base("server-collision", "Server collision")
        {
            broadphase = Option("Broadphase radius", false);
        }

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.LocalServer;

        protected override void CreateQueries(EntityManager entities) =>
            bodies = entities.CreateEntityQuery(ComponentType.ReadOnly<C3UnitCollisionBody>(),
                ComponentType.ReadOnly<LocalTransform>());

        protected override void ReleaseQueries() => bodies.Dispose();

        protected override void DrawLines(World world, C3DebugLines lines)
        {
            EntityManager entities = world.EntityManager;
            using NativeArray<Entity> units = bodies.ToEntityArray(Allocator.Temp);
            using NativeArray<C3UnitCollisionBody> shapes = bodies.ToComponentDataArray<C3UnitCollisionBody>(Allocator.Temp);
            using NativeArray<LocalTransform> places = bodies.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            float3 lift = new(0f, 0.12f, 0f);
            for (int index = 0; index < units.Length; index++)
            {
                float3 position = places[index].Position;
                if (!lines.InView(position.xz)) continue;
                C3UnitCollisionBody body = shapes[index];
                bool exempt = entities.HasComponent<C3UnitActivity>(units[index]) &&
                    entities.GetComponentData<C3UnitActivity>(units[index]).Kind is
                        C3UnitActivityKind.Building or C3UnitActivityKind.Interior or C3UnitActivityKind.LeavingInterior;
                Color32 color = exempt ? C3DebugCollisionLayer.Exempt : body.CanMove ? C3DebugCollisionLayer.Colliding : Immovable;
                lines.Circle(position + lift, body.Radius, color);
                C3DebugCollisionLayer.Marker(lines, position, color);
                if (broadphase.Value) lines.Circle(position + lift, body.BroadphaseRadius, new Color32(color.r, color.g, color.b, 90));
            }
        }
    }

    // Navigation topology from the client's navigation map: zone borders,
    // zone centres and the links between them, coloured by region.
    public sealed class C3DebugTopologyLayer : C3DebugOverlayLayer
    {
        [C3Runtime.C3ProcessShared("constant table")]
        internal static readonly Color32[] Regions =
        {
            new(90, 200, 255, 255), new(255, 120, 200, 255), new(160, 255, 120, 255), new(255, 210, 90, 255),
            new(180, 140, 255, 255), new(90, 255, 220, 255), new(255, 140, 90, 255), new(230, 230, 230, 255)
        };
        private readonly C3DebugOverlayOption borders;
        private readonly C3DebugOverlayOption centres;
        private readonly C3DebugOverlayOption links;
        private C3DebugGrid grid;

        internal C3DebugTopologyLayer() : base("topology", "Navigation topology")
        {
            borders = Option("Zone borders", true);
            centres = Option("Zone centres", true);
            links = Option("Links", true);
        }

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.Client;

        protected override void CreateQueries(EntityManager entities) => grid = new C3DebugGrid(entities);

        protected override void ReleaseQueries() => grid.Dispose();

        protected override void DrawLines(World world, C3DebugLines lines)
        {
            if (!grid.TryBegin(lines, out string status) ||
                !C3NavigationTopologyQueries.TryGetSnapshot(world.EntityManager, out C3NavigationTopologySnapshot topology))
            {
                ShowStatus(status.Length > 0 ? status : "No navigation topology yet.");
                return;
            }

            NativeArray<C3NavigationTopologyZone> zones = topology.Zones;
            if (centres.Value || links.Value)
            {
                for (int zone = 0; zone < zones.Length; zone++)
                {
                    float2 centre = zones[zone].Center;
                    if (!lines.InView(centre, 20f)) continue;
                    Color32 color = Region(topology, zone);
                    if (centres.Value) lines.Cross(grid.Ground(centre), 0.6f, color);
                    if (!links.Value) continue;
                    for (int link = zones[zone].FirstLink; link < zones[zone].FirstLink + zones[zone].LinkCount; link++)
                    {
                        int target = topology.Links[link].TargetZoneIndex;
                        // Each pair once.
                        if ((uint)target < (uint)zones.Length && target > zone)
                            lines.Line(grid.Ground(centre), grid.Ground(zones[target].Center), color);
                    }
                }
            }

            if (!borders.Value) return;
            if (!grid.ViewIsSmall)
            {
                ShowStatus("Zone borders: zoom in.");
                return;
            }

            NativeArray<int> zoneByCell = topology.ZoneByCell;
            for (int row = grid.Rows.x; row <= grid.Rows.y; row++)
            for (int column = grid.Columns.x; column <= grid.Columns.y; column++)
            {
                int zone = zoneByCell[grid.Index(column, row)];
                if (zone < 0) continue;
                Color32 color = Region(topology, zone);
                if (column + 1 < grid.Width && zoneByCell[grid.Index(column + 1, row)] != zone)
                    grid.EdgeRight(lines, column, row, color);
                if (row + 1 < grid.Height && zoneByCell[grid.Index(column, row + 1)] != zone)
                    grid.EdgeNextRow(lines, column, row, color);
            }
        }

        private static Color32 Region(in C3NavigationTopologySnapshot topology, int zone)
        {
            int region = topology.RegionByZone.IsCreated && zone < topology.RegionByZone.Length
                ? topology.RegionByZone[zone]
                : zone;
            return Regions[(region % Regions.Length + Regions.Length) % Regions.Length];
        }
    }

    // Navigation tags of the client's map as hatching, one line per cell
    // row: red where land units cannot go, blue water, orange cells raised
    // by dynamic obstacles (buildings, sites).
    public sealed class C3DebugNavigationTagsLayer : C3DebugOverlayLayer
    {
        private static readonly Color32 Blocked = new(255, 70, 60, 200);
        private static readonly Color32 Water = new(60, 140, 255, 200);
        private static readonly Color32 Dynamic = new(255, 160, 40, 220);
        private readonly C3DebugOverlayOption showStatic;
        private readonly C3DebugOverlayOption showWater;
        private readonly C3DebugOverlayOption showDynamic;
        private C3DebugGrid grid;

        internal C3DebugNavigationTagsLayer() : base("navtags", "Navigation tags and obstacles")
        {
            showStatic = Option("Blocked land", true);
            showWater = Option("Water", false);
            showDynamic = Option("Dynamic obstacles", true);
        }

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.Client;

        protected override void CreateQueries(EntityManager entities) => grid = new C3DebugGrid(entities);

        protected override void ReleaseQueries() => grid.Dispose();

        protected override void DrawLines(World world, C3DebugLines lines)
        {
            if (!grid.TryBegin(lines, out string status))
            {
                ShowStatus(status);
                return;
            }

            if (!grid.ViewIsSmall)
            {
                ShowStatus("Zoom in.");
                return;
            }

            C3NavigationObstacleSystem? obstacles = world.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            C3NavigationDynamicTags dynamic = obstacles != null ? obstacles.DynamicTags : default;
            ref C3NavigationMapBlob map = ref grid.Map;
            for (int row = grid.Rows.x; row <= grid.Rows.y; row++)
            {
                int runStart = grid.Columns.x;
                int runKind = 0;
                for (int column = grid.Columns.x; column <= grid.Columns.y + 1; column++)
                {
                    int kind = 0;
                    if (column <= grid.Columns.y)
                    {
                        int index = grid.Index(column, row);
                        int staticTag = map.Tags[index];
                        kind = Kind(staticTag, dynamic.IsCreated ? dynamic.Resolve(index, staticTag) : staticTag);
                    }

                    if (kind == runKind) continue;
                    if (runKind != 0) grid.Run(lines, runStart, column - 1, row, Color(runKind));
                    runKind = kind;
                    runStart = column;
                }
            }
        }

        private int Kind(int staticTag, int tag)
        {
            if (tag > staticTag && showDynamic.Value) return 3;
            if (staticTag == C3NavigationTraversalProfiles.WaterTag) return showWater.Value ? 2 : 0;
            return showStatic.Value && !C3NavigationTraversalProfiles.Land.CanEnterTag(staticTag) ? 1 : 0;
        }

        private static Color32 Color(int kind) => kind switch { 1 => Blocked, 2 => Water, _ => Dynamic };
    }

    // The original's occupied-cells view (Q): every path cell a land unit
    // cannot enter or an obstacle raises, as a flat grey quad on the ground.
    // Past the grid's extent, where units are held back, a band of cells
    // runs out beyond the edge markers so the edge reads as blocked.
    public sealed class C3OccupiedCellsLayer : C3DebugOverlayLayer
    {
        private const float EdgeBand = C3MapEdgeMarkers.Outset * 2f;
        private static readonly Color32 Grey = new Color(0.5f, 0.5f, 0.5f);
        private C3DebugGrid grid;
        private NativeList<int> cells;
        private NativeReference<int> edgeCells;

        internal C3OccupiedCellsLayer() : base("occupied", "Occupied cells")
        {
        }

        // The last frame's view (first column, first row, last column, last
        // row) and the grid indices drawn in it, copied on each read.
        public int4 View { get; private set; }
        public int EdgeCells => edgeCells.IsCreated ? edgeCells.Value : 0;
        public List<int> Cells => cells.IsCreated ? new List<int>(cells.AsArray().ToArray()) : new List<int>();

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.Client;

        public static bool Occupied(int staticTag, int tag) =>
            tag > staticTag || !C3NavigationTraversalProfiles.Land.CanEnterTag(staticTag);

        protected override void CreateQueries(EntityManager entities) => grid = new C3DebugGrid(entities);

        protected override void ReleaseQueries() => grid.Dispose();

        protected override void ReleaseContainers()
        {
            if (cells.IsCreated) cells.Dispose();
            if (edgeCells.IsCreated) edgeCells.Dispose();
        }

        // A sea in view is every cell of it, one quad each, every frame: a
        // Burst job, not a managed loop.
        protected override void DrawLines(World world, C3DebugLines lines)
        {
            if (!cells.IsCreated) cells = new NativeList<int>(4096, Allocator.Persistent);
            if (!edgeCells.IsCreated) edgeCells = new NativeReference<int>(Allocator.Persistent);
            cells.Clear();
            edgeCells.Value = 0;
            if (!grid.TryBegin(lines, out string status, EdgeBand) || !grid.ViewIsSmall)
            {
                ShowStatus(status.Length > 0 ? status : "Zoom in.");
                return;
            }

            int4 band = new(grid.Columns.x, grid.Rows.x, grid.Columns.y, grid.Rows.y);
            View = math.clamp(band, 0, new int4(grid.Width - 1, grid.Height - 1, grid.Width - 1, grid.Height - 1));
            C3NavigationObstacleSystem? obstacles = world.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            int before = lines.Triangles.Length;
            new DrawOccupied
            {
                Map = grid.MapBlob,
                Terrain = grid.Terrain,
                Dynamic = obstacles != null ? obstacles.DynamicTags : default,
                View = band,
                Color = Grey,
                Triangles = lines.Triangles,
                Cells = cells,
                EdgeCells = edgeCells
            }.Run();
            if ((lines.Triangles.Length - before) / 6 < cells.Length + edgeCells.Value) lines.Truncated = true;
        }

        [BurstCompile]
        private struct DrawOccupied : IJob
        {
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly] public BlobAssetReference<C3CombatTerrainBlob> Terrain;
            [ReadOnly] public C3NavigationDynamicTags Dynamic;
            public int4 View;
            public Color32 Color;
            public NativeList<C3DebugLines.Vertex> Triangles;
            public NativeList<int> Cells;
            public NativeReference<int> EdgeCells;

            public void Execute()
            {
                ref C3NavigationMapBlob map = ref Map.Value;
                for (int row = View.y; row <= View.w; row++)
                {
                    for (int column = View.x; column <= View.z; column++)
                    {
                        if (column < 0 || row < 0 || column >= map.Width || row >= map.Height)
                        {
                            EdgeCells.Value++;
                        }
                        else
                        {
                            int index = row * map.Width + column;
                            int staticTag = map.Tags[index];
                            if (!Occupied(staticTag, Dynamic.IsCreated ? Dynamic.Resolve(index, staticTag) : staticTag))
                                continue;
                            Cells.Add(index);
                        }

                        if (Triangles.Length + 6 > C3DebugLines.MaximumVertices) continue;
                        C3DebugGrid.Corners(ref map, Terrain, column, row, out float3 a, out float3 b, out float3 c,
                            out float3 d);
                        Triangles.Add(new C3DebugLines.Vertex { Position = a, Color = Color });
                        Triangles.Add(new C3DebugLines.Vertex { Position = b, Color = Color });
                        Triangles.Add(new C3DebugLines.Vertex { Position = c, Color = Color });
                        Triangles.Add(new C3DebugLines.Vertex { Position = a, Color = Color });
                        Triangles.Add(new C3DebugLines.Vertex { Position = c, Color = Color });
                        Triangles.Add(new C3DebugLines.Vertex { Position = d, Color = Color });
                    }
                }
            }
        }
    }

    // The waypoints of each replica's replicated movement keys.
    public sealed class C3DebugMovementLayer : C3DebugOverlayLayer
    {
        private static readonly Color32 PathColor = new(60, 230, 255, 255);
        private EntityQuery walkers;

        internal C3DebugMovementLayer() : base("movement", "Movement paths")
        {
        }

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.Client;

        protected override void CreateQueries(EntityManager entities) =>
            walkers = entities.CreateEntityQuery(ComponentType.ReadOnly<C3MovementKeyElement>(),
                ComponentType.ReadOnly<C3MovementPathPoint>(), ComponentType.ReadOnly<LocalTransform>());

        protected override void ReleaseQueries() => walkers.Dispose();

        protected override void DrawLines(World world, C3DebugLines lines)
        {
            EntityManager entities = world.EntityManager;
            using NativeArray<Entity> units = walkers.ToEntityArray(Allocator.Temp);
            float3 lift = new(0f, 0.3f, 0f);
            foreach (Entity unit in units)
            {
                float3 previous = entities.GetComponentData<LocalTransform>(unit).Position;
                if (!lines.InView(previous.xz)) continue;
                DynamicBuffer<C3MovementKeyElement> keys = entities.GetBuffer<C3MovementKeyElement>(unit, true);
                DynamicBuffer<C3MovementPathPoint> points = entities.GetBuffer<C3MovementPathPoint>(unit, true);
                foreach (C3MovementKeyElement key in keys)
                {
                    for (int index = key.PathStart; index < key.PathStart + key.PathCount && index < points.Length; index++)
                    {
                        float3 next = new(points[index].Position.x, previous.y, points[index].Position.y);
                        lines.Line(previous + lift, next + lift, PathColor);
                        lines.Cross(next + lift, 0.3f, PathColor);
                        previous = next;
                    }
                }
            }
        }
    }

    // The server's planned waypoints of each moving unit.
    public sealed class C3DebugServerPathsLayer : C3DebugOverlayLayer
    {
        private static readonly Color32 PathColor = new(255, 90, 230, 255);
        private EntityQuery walkers;

        internal C3DebugServerPathsLayer() : base("server-paths", "Server paths")
        {
        }

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.LocalServer;

        protected override void CreateQueries(EntityManager entities) =>
            walkers = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationWaypoint>(),
                ComponentType.ReadOnly<C3NavigationWaypointCursor>(), ComponentType.ReadOnly<LocalTransform>());

        protected override void ReleaseQueries() => walkers.Dispose();

        protected override void DrawLines(World world, C3DebugLines lines)
        {
            EntityManager entities = world.EntityManager;
            using NativeArray<Entity> units = walkers.ToEntityArray(Allocator.Temp);
            float3 lift = new(0f, 0.4f, 0f);
            foreach (Entity unit in units)
            {
                float3 previous = entities.GetComponentData<LocalTransform>(unit).Position;
                if (!lines.InView(previous.xz)) continue;
                DynamicBuffer<C3NavigationWaypoint> waypoints = entities.GetBuffer<C3NavigationWaypoint>(unit, true);
                int cursor = entities.GetComponentData<C3NavigationWaypointCursor>(unit).Index;
                for (int index = math.max(cursor, 0); index < waypoints.Length; index++)
                {
                    float3 next = new(waypoints[index].Position.x, previous.y, waypoints[index].Position.y);
                    lines.Line(previous + lift, next + lift, PathColor);
                    lines.Cross(next + lift, 0.3f, PathColor);
                    previous = next;
                }
            }
        }
    }

    // Lines a script adds (C3Director), redrawn every frame.
    public sealed class C3DebugScriptLayer : C3DebugOverlayLayer
    {
        private readonly List<Action<C3DebugLines>> drawers = new();

        internal C3DebugScriptLayer() : base("script", "Script lines")
        {
        }

        public override C3DebugOverlaySource DataSource => C3DebugOverlaySource.Client;

        public void Add(Action<C3DebugLines> drawer)
        {
            drawers.Add(drawer);
            Enabled = true;
        }

        public void Clear() => drawers.Clear();

        protected override void DrawLines(World world, C3DebugLines lines)
        {
            foreach (Action<C3DebugLines> drawer in drawers) drawer(lines);
        }
    }

    // The navigation grid around the view, with ground heights, for the
    // per-cell layers.
    internal struct C3DebugGrid : IDisposable
    {
        // Past this many cells in view the per-cell layers ask to zoom in.
        private const int MaximumViewCells = 400_000;
        private EntityQuery maps;
        private EntityQuery terrains;
        private BlobAssetReference<C3NavigationMapBlob> map;
        private BlobAssetReference<C3CombatTerrainBlob> terrain;

        public C3DebugGrid(EntityManager entities)
        {
            maps = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            terrains = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            map = default;
            terrain = default;
            Columns = Rows = default;
            Width = Height = 0;
        }

        public int2 Columns { get; private set; }
        public int2 Rows { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public bool ViewIsSmall => (long)(Columns.y - Columns.x + 1) * (Rows.y - Rows.x + 1) <= MaximumViewCells;
        public ref C3NavigationMapBlob Map => ref map.Value;
        public BlobAssetReference<C3NavigationMapBlob> MapBlob => map;
        public BlobAssetReference<C3CombatTerrainBlob> Terrain => terrain;

        // margin: metres past the grid's extent the view may reach.
        public bool TryBegin(C3DebugLines lines, out string status, float margin = 0f)
        {
            status = string.Empty;
            if (maps.IsEmpty)
            {
                status = "No navigation map yet.";
                return false;
            }

            map = maps.GetSingleton<C3NavigationMap>().Blob;
            terrain = terrains.IsEmpty ? default : terrains.GetSingleton<C3CombatTerrain>().Blob;
            ref C3NavigationMapBlob grid = ref map.Value;
            Width = grid.Width;
            Height = grid.Height;
            float halfWidth = grid.Width * grid.CellSize * 0.5f;
            float halfHeight = grid.Height * grid.CellSize * 0.5f;
            float4 view = lines.View;
            int2 columns = (int2)math.floor((new float2(view.x, view.z) + halfWidth) / grid.CellSize);
            int2 rows = grid.RowDirection == C3NavigationGridRowDirection.NegativeZ
                ? (int2)math.floor((halfHeight - new float2(view.w, view.y)) / grid.CellSize)
                : (int2)math.floor((new float2(view.y, view.w) + halfHeight) / grid.CellSize);
            int outside = (int)math.ceil(margin / grid.CellSize);
            Columns = math.clamp(columns, -outside, grid.Width - 1 + outside);
            Rows = math.clamp(rows, -outside, grid.Height - 1 + outside);
            return true;
        }

        public int Index(int column, int row) => row * Width + column;

        public float3 Ground(float2 point) => Ground(terrain, point);

        private static float3 Ground(BlobAssetReference<C3CombatTerrainBlob> terrain, float2 point) =>
            new(point.x, (terrain.IsCreated ? C3ConstructionPlacement.TerrainHeight(ref terrain.Value, point) : 0f) + 0.15f, point.y);

        // The edge between a cell and its right neighbour.
        public void EdgeRight(C3DebugLines lines, int column, int row, Color32 color)
        {
            float x = Left(column + 1);
            float2 span = RowSpan(row);
            lines.Line(Ground(new float2(x, span.x)), Ground(new float2(x, span.y)), color);
        }

        // The edge between a cell and the cell in the next row.
        public void EdgeNextRow(C3DebugLines lines, int column, int row, Color32 color)
        {
            float2 span = RowSpan(row);
            float z = Map.RowDirection == C3NavigationGridRowDirection.NegativeZ ? span.x : span.y;
            float x = Left(column);
            lines.Line(Ground(new float2(x, z)), Ground(new float2(x + Map.CellSize, z)), color);
        }

        // A line through the middle of a row from one column to another.
        public void Run(C3DebugLines lines, int first, int last, int row, Color32 color)
        {
            float2 span = RowSpan(row);
            float z = (span.x + span.y) * 0.5f;
            lines.Line(Ground(new float2(Left(first), z)), Ground(new float2(Left(last + 1), z)), color);
        }

        public void Cell(C3DebugLines lines, int column, int row, Color32 color)
        {
            Corners(ref Map, terrain, column, row, out float3 a, out float3 b, out float3 c, out float3 d);
            lines.Quad(a, b, c, d, color);
        }

        // A cell's corners on the ground, in order around it.
        public static void Corners(ref C3NavigationMapBlob map, BlobAssetReference<C3CombatTerrainBlob> terrain,
            int column, int row, out float3 a, out float3 b, out float3 c, out float3 d)
        {
            float2 span = RowSpan(ref map, row);
            float left = Left(ref map, column);
            float right = left + map.CellSize;
            a = Ground(terrain, new float2(left, span.x));
            b = Ground(terrain, new float2(right, span.x));
            c = Ground(terrain, new float2(right, span.y));
            d = Ground(terrain, new float2(left, span.y));
        }

        private float Left(int column) => Left(ref Map, column);

        private float2 RowSpan(int row) => RowSpan(ref Map, row);

        private static float Left(ref C3NavigationMapBlob map, int column) =>
            column * map.CellSize - map.Width * map.CellSize * 0.5f;

        // The z extent of a row: (low, high).
        private static float2 RowSpan(ref C3NavigationMapBlob map, int row)
        {
            float halfHeight = map.Height * map.CellSize * 0.5f;
            float top = map.RowDirection == C3NavigationGridRowDirection.NegativeZ
                ? halfHeight - row * map.CellSize
                : row * map.CellSize - halfHeight + map.CellSize;
            return new float2(top - map.CellSize, top);
        }

        public void Dispose()
        {
            maps.Dispose();
            terrains.Dispose();
        }
    }
}
