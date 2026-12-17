// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3Water;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // The original's peace-time border markers: ptborder and ptborderwater
    // along the territory borders (C3CombatTerritory.PeaceBorderMarkers),
    // destroyed when peace ends. Every client holds the territory and the
    // peace end tick, so the markers are presentation alone: no entity, no
    // replication, nothing saved, and joiners, replays and continued matches
    // derive the same ones. The original gives them a tiny unit-push radius;
    // nothing collides here.
    // Both props spin at random about the vertical (RandomRollAngle,
    // DeltaRollAngle 1: a whole turn, in whole degrees, as stock maps save
    // their trees); the spin hashes the position, so every client agrees.
    // The map edge markers (C3MapEdgeMarkers) share the models and stand
    // the whole match while the edge world setting is on.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(Unity.Rendering.UpdatePresentationSystemGroup))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    internal partial class C3PeaceBorderSystem : SystemBase
    {
        private const int MaximumInstancesPerDraw = 1023;
        // Batches are culled by tile.
        private const float TileSize = 64f;

        private readonly List<Batch> batches = new();
        private readonly Plane[] frustumPlanes = new Plane[6];
        private C3ObjectRenderResources? resources;
        private C3ClientSession? client;
        private EntityQuery clocks;

        // Every peace marker, for the minimap; empty without peace.
        public IReadOnlyList<C3BorderMarker> Markers { get; private set; } =
            System.Array.Empty<C3BorderMarker>();
        // Whether peace still holds at the presented tick.
        public bool Shown { get; private set; }
        // The map edge markers; the minimap draws the map's bounds instead.
        public IReadOnlyList<C3BorderMarker> EdgeMarkers { get; private set; } =
            System.Array.Empty<C3BorderMarker>();
        // Whether the edge world setting shows them.
        public bool EdgeShown { get; private set; }
        private C3Settings? settings;

        public async ValueTask ConfigureAsync(C3Process process, string gameRoot, C3ObjectVisualResolver visualResolver,
            C3ObjectSeason season, WorldBootstrap bootstrap, C3ClientSession session, C3Heightmap heightmap,
            C3FrameBudget budget, CancellationToken cancellationToken)
        {
            settings = process.Settings;
            client = session;
            using var timing = C3LoadProfiler.Measure(budget.Progress, "preload/border markers");
            WorldTerrainBlueprint terrain = bootstrap.Blueprint.Terrain;
            bool peace = bootstrap.Catalogs.Presets.PeaceTimes[bootstrap.StartRules.PeaceTime].Minutes != 0;
            (List<C3BorderMarker> peaceMarkers, List<C3BorderMarker> edgeMarkers,
                Dictionary<(int, int), List<WorldWaterField>> waterTiles) = await Task.Run(() => (
                peace ? bootstrap.Territory.PeaceBorderMarkers(position => IsWater(terrain, position)) : new(),
                C3MapEdgeMarkers.Place(terrain.NavigationWidth * terrain.NavigationCellSize,
                    terrain.NavigationHeight * terrain.NavigationCellSize, position => IsWater(terrain, position)),
                WaterTiles(terrain)), cancellationToken);
            Markers = peaceMarkers;
            EdgeMarkers = edgeMarkers;
            if (peaceMarkers.Count == 0 && edgeMarkers.Count == 0) return;

            resources = await C3ObjectRenderResources.CreateAsync(process, gameRoot, C3MapObjectBuilder.ResolveShader(null),
                new[] { Color.white }, budget, cancellationToken);
            C3Assets.C3AssetSet assets = C3Assets.C3AssetSet.ForGameRoot(gameRoot);
            Model land = await LoadAsync(assets.NamedValue("peace border"));
            Model water = await LoadAsync(assets.NamedValue("peace border water"));
            resources.MarkGenerated();

            AddBatches(peaceMarkers, false);
            AddBatches(edgeMarkers, true);

            void AddBatches(List<C3BorderMarker> markers, bool edge)
            {
                Dictionary<(int, int, bool), List<Matrix4x4>> tiles = new();
                foreach (C3BorderMarker marker in markers)
                {
                    Model model = marker.Water ? water : land;
                    float height = GroundHeight(heightmap, marker.Position);
                    // ptborderwater stands on the water (OffsetCollideOption ocoTerrainWater);
                    // SetWater lifts it to where the water draws.
                    if (marker.Water && WaterHeight(terrain, waterTiles, marker.Position) is float surface)
                        height = math.max(height, surface);
                    var key = ((int)math.floor(marker.Position.x / TileSize),
                        (int)math.floor(marker.Position.y / TileSize), marker.Water);
                    if (!tiles.TryGetValue(key, out List<Matrix4x4> matrices)) tiles.Add(key, matrices = new());
                    float spin = math.hash(marker.Position) % 360;
                    matrices.Add(model.Basis.ModelToWorld(new Vector3(marker.Position.x, height, marker.Position.y),
                        C3ObjectTransform.RollOrientation(model.Basis.RollAngle + spin)));
                }
    
                foreach (((int, int, bool Water) key, List<Matrix4x4> matrices) in tiles)
                {
                    Model model = key.Water ? water : land;
                    for (int offset = 0; offset < matrices.Count; offset += MaximumInstancesPerDraw)
                    {
                        Matrix4x4[] chunk = matrices.GetRange(offset,
                            math.min(MaximumInstancesPerDraw, matrices.Count - offset)).ToArray();
                        foreach ((Mesh mesh, Material material) in model.Parts)
                        {
                            Bounds bounds = new(chunk[0].MultiplyPoint3x4(mesh.bounds.center), Vector3.zero);
                            foreach (Matrix4x4 matrix in chunk) bounds.Encapsulate(WorldBounds(mesh.bounds, matrix));
                            batches.Add(new Batch(mesh, material, chunk, bounds, key.Water, edge));
                        }
                    }
                }
            }

            async ValueTask<Model> LoadAsync(string name)
            {
                C3ResolvedObject definition = await visualResolver.ResolveAsync(C3MapObjectKind.Miscellaneous, name,
                    season, null, null, cancellationToken, budget.Progress);
                var parts = new (Mesh, Material)[definition.Parts.Count];
                for (int index = 0; index < parts.Length; index++)
                {
                    C3ObjectRenderAsset asset = await resources!.ResolveAsync(definition.Parts[index], 0, budget,
                        cancellationToken);
                    parts[index] = (resources.Meshes[asset.MeshIndex], resources.Materials[asset.MaterialIndex]);
                }

                return new Model(definition.Basis, parts);
            }
        }

        // The water draws above its field's level; a buoy left at the level
        // would sink out of sight.
        public void SetWater(C3WaterInstance? water)
        {
            if (water == null || !water.HasWater) return;
            float offset = water.SurfaceOffset;
            for (int index = 0; index < batches.Count; index++)
            {
                Batch batch = batches[index];
                if (!batch.Water) continue;
                for (int instance = 0; instance < batch.Matrices.Length; instance++)
                    batch.Matrices[instance].m13 += offset;
                Bounds bounds = batch.Bounds;
                bounds.center += Vector3.up * offset;
                batches[index] = new Batch(batch.Mesh, batch.Material, batch.Matrices, bounds, true, batch.Edge);
            }
        }

        protected override void OnCreate()
        {
            clocks = GetEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
        }

        protected override void OnUpdate()
        {
            // A replay seek zeroes the clock until the target's snapshot: peace
            // holds as it was shown meanwhile.
            if (!clocks.IsEmptyIgnoreFilter && clocks.GetSingleton<C3ReplicaClock>() is { IsSynchronized: not 0 } clock)
                Shown = Markers.Count != 0 && client?.Bootstrap is { } bootstrap &&
                    clock.PresentedTick < bootstrap.PeaceEndTick;
            EdgeShown = EdgeMarkers.Count != 0 && settings?.Current.Enhancement(C3Enhancements.EdgeWorld) == true;
            if (!Shown && !EdgeShown) return;

            // Culled against the main camera, drawn for every camera: the
            // director capture misses draws limited to Camera.main.
            Camera camera = Camera.main;
            if (camera == null) return;
            GeometryUtility.CalculateFrustumPlanes(camera, frustumPlanes);
            foreach (Batch batch in batches)
            {
                if (!(batch.Edge ? EdgeShown : Shown)) continue;
                if (!GeometryUtility.TestPlanesAABB(frustumPlanes, batch.Bounds)) continue;
                Graphics.DrawMeshInstanced(batch.Mesh, 0, batch.Material, batch.Matrices, batch.Matrices.Length,
                    null, ShadowCastingMode.On, true, 0, null, LightProbeUsage.Off);
            }
        }

        protected override void OnDestroy()
        {
            batches.Clear();
            resources?.Destroy();
            resources = null;
        }

        // The ground under a marker. Edge markers stand just past the map,
        // where the edge world carries the border's slope on
        // (C3EdgeWorldShape): an odd reflection across the border.
        private static float GroundHeight(C3Heightmap heightmap, float2 position)
        {
            float2 half = new(heightmap.Width * 0.5f, heightmap.Height * 0.5f);
            float2 border = math.clamp(position, -half, half);
            float2 inside = 2f * border - position;
            return math.all(border == position)
                ? heightmap.SampleHeight(position.x, position.y)
                : 2f * heightmap.SampleHeight(border.x, border.y) - heightmap.SampleHeight(inside.x, inside.y);
        }

        // GetMapCollisionTag is water where the original placed them: the
        // shore band (water border) is stamped after. A point past the map
        // takes the nearest cell inside it.
        private static bool IsWater(WorldTerrainBlueprint terrain, float2 position)
        {
            float halfWidth = terrain.NavigationWidth * terrain.NavigationCellSize * 0.5f;
            float halfHeight = terrain.NavigationHeight * terrain.NavigationCellSize * 0.5f;
            position = math.clamp(position, -new float2(halfWidth, halfHeight) + 0.001f,
                new float2(halfWidth, halfHeight) - 0.001f);
            int column = (int)math.floor((position.x + halfWidth) / terrain.NavigationCellSize);
            int row = terrain.NavigationRowDirection == WorldNavigationRowDirection.NegativeZ
                ? (int)math.floor((halfHeight - position.y) / terrain.NavigationCellSize)
                : (int)math.floor((position.y + halfHeight) / terrain.NavigationCellSize);
            if ((uint)column >= (uint)terrain.NavigationWidth || (uint)row >= (uint)terrain.NavigationHeight)
                return false;
            int tag = terrain.GetNavigationTag(column, row);
            return tag is C3Navigation.C3NavigationTraversalProfiles.WaterTag or
                C3Navigation.C3NavigationTraversalProfiles.WaterBorderTag;
        }

        // The water fields by marker tile: a large map holds hundreds of
        // thousands, too many to scan for every marker.
        private static Dictionary<(int, int), List<WorldWaterField>> WaterTiles(WorldTerrainBlueprint terrain)
        {
            Dictionary<(int, int), List<WorldWaterField>> tiles = new();
            foreach (WorldWaterField field in terrain.WaterFields)
            {
                int4 range = (int4)math.floor(field.Bounds / TileSize);
                for (int x = range.x; x <= range.z; x++)
                {
                    for (int y = range.y; y <= range.w; y++)
                    {
                        if (!tiles.TryGetValue((x, y), out List<WorldWaterField> fields)) tiles.Add((x, y), fields = new());
                        fields.Add(field);
                    }
                }
            }

            return tiles;
        }

        private static float? WaterHeight(WorldTerrainBlueprint terrain,
            Dictionary<(int, int), List<WorldWaterField>> tiles, float2 position)
        {
            float2 half = new(terrain.NavigationWidth * terrain.NavigationCellSize * 0.5f,
                terrain.NavigationHeight * terrain.NavigationCellSize * 0.5f);
            position = math.clamp(position, -half, half);
            if (!tiles.TryGetValue(((int)math.floor(position.x / TileSize), (int)math.floor(position.y / TileSize)),
                    out List<WorldWaterField> fields))
                return null;
            float? height = null;
            foreach (WorldWaterField field in fields)
            {
                float4 bounds = field.Bounds;
                if (position.x >= bounds.x && position.x <= bounds.z && position.y >= bounds.y &&
                    position.y <= bounds.w)
                    height = math.max(height ?? float.NegativeInfinity, field.Height);
            }

            return height;
        }

        private static Bounds WorldBounds(Bounds local, Matrix4x4 matrix)
        {
            Vector3 extents = local.extents;
            Vector3 x = matrix.MultiplyVector(new Vector3(extents.x, 0f, 0f));
            Vector3 y = matrix.MultiplyVector(new Vector3(0f, extents.y, 0f));
            Vector3 z = matrix.MultiplyVector(new Vector3(0f, 0f, extents.z));
            return new Bounds(matrix.MultiplyPoint3x4(local.center), 2f * new Vector3(
                Mathf.Abs(x.x) + Mathf.Abs(y.x) + Mathf.Abs(z.x),
                Mathf.Abs(x.y) + Mathf.Abs(y.y) + Mathf.Abs(z.y),
                Mathf.Abs(x.z) + Mathf.Abs(y.z) + Mathf.Abs(z.z)));
        }

        private readonly struct Model
        {
            public Model(C3ObjectBasis basis, (Mesh, Material)[] parts)
            {
                Basis = basis;
                Parts = parts;
            }

            public C3ObjectBasis Basis { get; }
            public (Mesh Mesh, Material Material)[] Parts { get; }
        }

        private readonly struct Batch
        {
            public Batch(Mesh mesh, Material material, Matrix4x4[] matrices, Bounds bounds, bool water, bool edge)
            {
                Edge = edge;
                Mesh = mesh;
                Material = material;
                Matrices = matrices;
                Bounds = bounds;
                Water = water;
            }

            public Mesh Mesh { get; }
            public Material Material { get; }
            public Matrix4x4[] Matrices { get; }
            public Bounds Bounds { get; }
            public bool Water { get; }
            public bool Edge { get; }
        }
    }
}
