// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3EdgeWorld;
using C3Gameplay;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // The weather's precipitation around the view: each
    // drop rain over green ground, snow over winter ground and nothing over
    // the desert, by a mask of the cells' seasons whose filtering blends their
    // borders. Drops live in tiles anchored to the world, so panning and
    // zooming move none of them.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3EnvironmentEntitiesGraphicsSystem))]
    internal sealed partial class C3PrecipitationSystem : SystemBase
    {
        // Drops and flakes a tile at full strength, and a tile's size
        // (metres): the density stays the same in every tile the view needs.
        // Rain's streaks read alone; snow falls slower and lingers, so as few
        // flakes read as snow rather than a field of dots.
        internal const int RainPerTile = 4096, SnowPerTile = 6144;
        // Rain's share of its drops grows as the strength to this power:
        // light rain stays sparse over the ground and units, and only the
        // heaviest fills every tile.
        private const float RainDensityPower = 1.5f;
        // Metres over which rain gives way to snow, and either to nothing,
        // where seasons meet: the kind mask blurs across about this much, so
        // rain thins as snow thickens and the two mix between.
        internal const int SeasonBlend = 24;
        // Past FadeStart metres from the camera drops dim over FadeSpan to
        // their share of full: far rain stays a light haze, far snow faint.
        // Seconds a flake rests where it lands, fading out: a moment on the
        // ground, less on water, where it melts.
        internal const float SnowSettleSeconds = 1.5f, SnowMeltSeconds = 0.35f;
        private const float FadeStart = 30f, FadeSpan = 90f, RainFarAlpha = 0.85f, SnowFarAlpha = 0.55f;
        internal static readonly float3 TilePeriod = new(32f, 12f, 32f);
        // Room for more layers where a column's ground climbs across it
        // (C3Precipitation.shader holds the same).
        internal const int MaximumTiles = 256;
        // Cells past each side of the map the kind mask covers: past the
        // reach of a view centred on the border.
        internal const int KindsMargin = 128;
        // The ground around the view's centre that shows precipitation
        // against the camera's distance (within its bounds, metres), and the
        // band its edge fades over.
        private const float ReachFactor = 1.1f, ReachLeast = 40f, EdgeBand = 0.25f;
        // The farthest reach tiles of TilePeriod cover within MaximumTiles. A
        // view that sees farther, as the editor's high camera does, takes
        // tiles twice, four times as wide, up to MaximumWiden, with as many
        // drops: as many fill the screen as the drops shrink on it.
        internal const float ReachMost = 112f;
        internal const int MaximumWiden = 64;
        // Below the view centre's ground, so a slope keeps its drops, and
        // above it, where they fade out: drops high in the air stand before
        // ground far from their own (metres).
        internal const float BelowGround = 6f, AboveGround = 16f;

        // Metres a second; a drop falls about 8, a flake about 1. The wind,
        // the original's X and Z, carries each as it drifts the clouds.
        private const float RainFall = 8.5f, SnowFall = 1.1f;
        private const float RainWind = 1.6f, SnowWind = 0.9f;
        // A drop shows as the streak a camera's blur leaves, about a quarter
        // of a musketeer's 1.8 m so it reads as rain at the default zoom; a
        // flake is a few centimetres across.
        private const float RainLength = 0.42f, RainWidth = 0.02f, FlakeSize = 0.05f;
        [C3ProcessShared("constant colour")]
        private static readonly Vector4 RainColour = new(0.82f, 0.85f, 0.9f, 0.3f);
        [C3ProcessShared("constant colour")]
        private static readonly Vector4 SnowColour = new(0.96f, 0.97f, 1f, 0.85f);

        private static readonly int ColourId = Shader.PropertyToID("_C3PrecipColor");
        private static readonly int ShapeId = Shader.PropertyToID("_C3PrecipShape");
        private static readonly int FadeId = Shader.PropertyToID("_C3PrecipFade");
        private static readonly int LandId = Shader.PropertyToID("_C3PrecipLand");
        private static readonly int TilesId = Shader.PropertyToID("_C3PrecipTiles");
        private static readonly int PeriodId = Shader.PropertyToID("_C3PrecipPeriod");
        private static readonly int MotionId = Shader.PropertyToID("_C3PrecipMotion");
        private static readonly int FocusId = Shader.PropertyToID("_C3PrecipFocus");
        private static readonly int KindsId = Shader.PropertyToID("_C3PrecipKinds");
        private static readonly int MapId = Shader.PropertyToID("_C3PrecipMap");
        private static readonly int DriftId = Shader.PropertyToID("_C3PrecipDrift");
        private static readonly int EdgeWaterId = Shader.PropertyToID("_C3PrecipEdgeWater");
        private static readonly int SurfaceId = Shader.PropertyToID("_C3PrecipSurface");
        private static readonly int SurfaceKindsId = Shader.PropertyToID("_C3PrecipSurfaceKinds");
        private static readonly int SurfaceKindsSizeId = Shader.PropertyToID("_C3PrecipSurfaceKindsSize");

        private readonly Vector4[] tiles = new Vector4[MaximumTiles];
        private C3Heightmap heightmap = null!;
        // The world past the map's edge, once built: the ground and season
        // drops fall to there.
        private C3EdgeWorldShape? edge;
        // The map's water fields, as the client holds them.
        private BlobAssetReference<C3CombatTerrainBlob> water;
        private C3EnvironmentEntitiesGraphicsSystem environment = null!;
        private C3Settings settings = null!;
        private Material? material;
        private MaterialPropertyBlock? rain;
        private MaterialPropertyBlock? snow;
        private bool enabled;
        private readonly C3PrecipitationMotion motion = new(TilePeriod.xz * MaximumWiden, RainWind, SnowWind);
        private readonly C3PrecipitationSurface surface = new();
        // Rain in red, snow in green, a texel a cell; rebuilt when a cell's
        // season changes (C3Heightmap.SeasonVersion).
        private Texture2D? kinds;
        private int kindsVersion = -1;
        // KindSources, kept while the edge world stands.
        private int[]? kindSources;
        private Func<float, float, float>? groundAt;
        private C3CellSeason kindsSeason;
        private bool anyRain;
        private bool anySnow;
        private Color32[]? texels;

        // For the rain's sound: how heavy the precipitation is (0 to 1, none
        // while it is off), the share of rain over the ground at the view's
        // centre (none under snow or over the desert) and the view's distance
        // from that ground, in metres.
        internal float RainStrength => motion.Strength;
        internal float RainShare { get; private set; }
        internal float ViewDistance { get; private set; }

        internal void Configure(C3Heightmap ground, C3EnvironmentEntitiesGraphicsSystem sky, C3Settings playerSettings)
        {
            heightmap = ground;
            environment = sky;
            settings = playerSettings;
            Shader? shader = Shader.Find("C3/Precipitation");
            if (shader == null || !SystemInfo.supportsInstancing) return;
            material = C3GeneratedObject.Mark(new Material(shader) { name = "C3 precipitation" });
            rain = new MaterialPropertyBlock();
            snow = new MaterialPropertyBlock();
            // Arrays take their size from their first set.
            rain.SetVectorArray(TilesId, tiles);
            snow.SetVectorArray(TilesId, tiles);
            settings.Changed += ReadSettings;
            ReadSettings();
        }

        // The edge world's ground, built anew on each terrain edit.
        internal void Follow(C3EdgeWorldShape shape)
        {
            edge = shape;
            kindsVersion = -1;
            kindSources = null;
        }

        // The height past the map's edge below which nothing falls: the edge
        // world's water, where drops end as on the map's; none on a dry map.
        internal static float EdgeWater(C3EdgeWorldShape? edge) => edge?.WaterLevel ?? float.MinValue;

        private void ReadSettings() => enabled = settings.Current.Enhancement(C3Enhancements.Precipitation);

        protected override void OnDestroy()
        {
            if (settings != null) settings.Changed -= ReadSettings;
            if (material != null) C3GeneratedObject.Destroy(material);
            if (kinds != null) C3GeneratedObject.Destroy(kinds);
            Shader.SetGlobalVector(SurfaceId, Vector4.zero);
            Shader.SetGlobalTexture(SurfaceKindsId, null);
        }

        protected override void OnUpdate()
        {
            if (material == null || rain == null || snow == null) return;
            motion.Step(environment.ShownSky, environment.PresentedSeconds, environment.TicksPerSecond, enabled);
            RainShare = 0f;
            surface.Step(environment.ShownSky, environment.PresentedSeconds, environment.TicksPerSecond, enabled);
            ShowSurface();
            if (motion.Strength < 0.005f) return;
            Camera? camera = Camera.main;
            if (camera == null) return;
            Transform view = camera.transform;
            float down = -view.forward.y;
            if (down < 0.05f) return;
            // The ground at the view's centre, on the plane at its own height.
            water = SystemAPI.TryGetSingleton(out C3CombatTerrain fields) ? fields.Blob : default;
            float groundY = Ground(heightmap, edge, water, view.position.x, view.position.z);
            float distance = math.max(view.position.y - groundY, 1f) / down;
            Vector3 centre = view.position + view.forward * distance;
            float reach = Reach(distance, Footprint(camera, centre));
            float3 period = Period(reach);

            Texture2D mask = Kinds();
            RainShare = RainAt(centre);
            ViewDistance = distance;

            int count = Tiles(centre, reach, period, groundAt ??= (x, z) => Ground(heightmap, edge, water, x, z), tiles);
            if (count == 0) return;
            float seconds = (float)(environment.PresentedSeconds % 3600d);
            float2 wind = environment.Wind * environment.Gust;
            // The clouds' heading (C3EnvironmentEntitiesGraphicsSystem.SetWind).
            float2 heading = new(wind.x, -wind.y);
            var focus = new Vector4(centre.x, reach, centre.z, reach * EdgeBand);
            float bottom = float.MaxValue, top = float.MinValue;
            for (int index = 0; index < count; index++)
            {
                bottom = math.min(bottom, tiles[index].y);
                top = math.max(top, tiles[index].y + period.y);
            }
            var bounds = new Bounds(new Vector3(centre.x, (bottom + top) * 0.5f, centre.z),
                new Vector3(reach * 2f, top - bottom, reach * 2f) + (Vector3)period * 2f);
            if (anyRain) Draw(rain, mask, period, bounds, count, RainPerTile, math.pow(motion.Strength, RainDensityPower), focus, RainColour,
                new Vector4(RainLength, RainWidth, 0f, 0f), RainFarAlpha, new float3(heading.x * RainWind, -RainFall, heading.y * RainWind), motion.RainDrift, seconds);
            if (anySnow) Draw(snow, mask, period, bounds, count, SnowPerTile, motion.Strength, focus, SnowColour,
                new Vector4(FlakeSize, FlakeSize, 1f, 0f), SnowFarAlpha, new float3(heading.x * SnowWind, -SnowFall, heading.y * SnowWind), motion.SnowDrift, seconds);
        }

        // share: of the drops a tile holds, those drawn.
        private void Draw(MaterialPropertyBlock properties, Texture2D mask, float3 period, Bounds bounds, int count, int drops, float share, Vector4 focus,
            Vector4 colour, Vector4 shape, float farAlpha, float3 velocity, float2 drift, float seconds)
        {
            properties.SetTexture(KindsId, mask);
            properties.SetVector(MapId, new Vector4(heightmap.Width + 2 * KindsMargin, heightmap.Height + 2 * KindsMargin, 0f, AboveGround));
            properties.SetVector(ColourId, colour);
            properties.SetVector(ShapeId, shape);
            properties.SetVector(FadeId, new Vector4(FadeStart, FadeSpan, farAlpha, 0f));
            properties.SetVector(LandId, new Vector4(SnowSettleSeconds, SnowMeltSeconds, 0f, 0f));
            properties.SetVectorArray(TilesId, tiles);
            properties.SetVector(PeriodId, new Vector4(period.x, period.y, period.z, share));
            properties.SetVector(MotionId, new Vector4(velocity.x, velocity.y, velocity.z, seconds));
            properties.SetVector(DriftId, new Vector4(drift.x, drift.y, 0f, 0f));
            properties.SetVector(FocusId, focus);
            properties.SetFloat(EdgeWaterId, EdgeWater(edge));
            Graphics.RenderPrimitives(new RenderParams(material)
            {
                renderingLayerMask = C3Rendering.C3ToneRendererFeature.UnreflectedRenderingLayerMask,
                worldBounds = bounds,
                matProps = properties,
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                lightProbeUsage = LightProbeUsage.Off
            }, MeshTopology.Triangles, drops * 6, count);
        }

        // What falls on the water and the ground (C3PrecipitationSurface.hlsl):
        // none, and no mask, once nothing falls and the ground has dried.
        private void ShowSurface()
        {
            bool shown = surface.Strength >= 0.005f || surface.Wetness >= 0.005f;
            Shader.SetGlobalVector(SurfaceId, shown
                ? new Vector4(surface.Strength, surface.Wetness, (float)(environment.PresentedSeconds % 3600d), 0f)
                : Vector4.zero);
            if (!shown) return;
            Shader.SetGlobalTexture(SurfaceKindsId, Kinds());
            Shader.SetGlobalVector(SurfaceKindsSizeId, new Vector4(heightmap.Width + 2 * KindsMargin, heightmap.Height + 2 * KindsMargin, 0f, 0f));
        }

        private Texture2D Kinds()
        {
            if (kinds != null && kindsVersion == heightmap.SeasonVersion && kindsSeason == heightmap.MapSeason) return kinds;
            int width = heightmap.Width + 2 * KindsMargin, height = heightmap.Height + 2 * KindsMargin;
            kinds ??= C3GeneratedObject.Mark(new Texture2D(width, height, TextureFormat.RGBA32, false, linear: true)
            {
                name = "C3 precipitation kinds", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp
            });
            kindSources ??= KindSources(heightmap, edge);
            texels = KindTexels(heightmap, kindSources, out anyRain, out anySnow);
            kinds.SetPixels32(texels);
            kinds.Apply(false);
            kindsVersion = heightmap.SeasonVersion;
            kindsSeason = heightmap.MapSeason;
            return kinds;
        }

        // The share of rain at a world point (Kinds), the texel under it.
        private float RainAt(Vector3 point) =>
            texels == null ? 0f : texels[KindTexel(heightmap, point.x, point.z)].r / 255f;

        // The map cell each texel of the kind mask shows: the map, and
        // KindsMargin cells past each side, rows from the north. Past the
        // edge, the cell the edge world mirrors there, else the nearest.
        internal static int[] KindSources(C3Heightmap heightmap, C3EdgeWorldShape? edge)
        {
            int width = heightmap.Width + 2 * KindsMargin, height = heightmap.Height + 2 * KindsMargin;
            var sources = new int[width * height];
            for (int row = 0; row < height; row++)
                for (int column = 0; column < width; column++)
                {
                    float x = column - KindsMargin - heightmap.Width * 0.5f + 0.5f;
                    float z = heightmap.Height * 0.5f + KindsMargin - row - 0.5f;
                    (int cellX, int cellY) = edge != null && edge.Distance(x, z) > 0f
                        ? edge.MirroredCell(x, z)
                        : (math.clamp(column - KindsMargin, 0, heightmap.Width - 1), math.clamp(row - KindsMargin, 0, heightmap.Height - 1));
                    sources[row * width + column] = cellX * heightmap.Height + cellY;
                }
            return sources;
        }

        // Rain in red, snow in green, for each texel the season of its cell,
        // blended across borders (SeasonBlend).
        internal static Color32[] KindTexels(C3Heightmap heightmap, int[] sources, out bool anyRain, out bool anySnow)
        {
            var texels = new Color32[sources.Length];
            anyRain = anySnow = false;
            for (int index = 0; index < sources.Length; index++)
            {
                int cell = sources[index];
                (bool falls, bool snows) = Kind(heightmap.Shown(heightmap.GetCell(cell / heightmap.Height, cell % heightmap.Height).Season));
                anyRain |= falls && !snows;
                anySnow |= snows;
                texels[index] = new Color32(falls && !snows ? (byte)255 : (byte)0, snows ? (byte)255 : (byte)0, 0, 0);
            }
            Blend(texels, heightmap.Width + 2 * KindsMargin, heightmap.Height + 2 * KindsMargin, SeasonBlend / 2);
            return texels;
        }

        // Blurs the mask in place by two box passes each way, a soft ramp
        // SeasonBlend texels wide across each border, so no cell's own kind
        // shows as a hard or mottled edge.
        private static void Blend(Color32[] texels, int width, int height, int radius)
        {
            if (radius <= 0) return;
            var rain = new float[texels.Length];
            var snow = new float[texels.Length];
            for (int index = 0; index < texels.Length; index++) (rain[index], snow[index]) = (texels[index].r, texels[index].g);
            var scratch = new float[math.max(width, height)];
            for (int pass = 0; pass < 2; pass++)
            {
                BoxRows(rain, width, height, radius, scratch);
                BoxRows(snow, width, height, radius, scratch);
                BoxColumns(rain, width, height, radius, scratch);
                BoxColumns(snow, width, height, radius, scratch);
            }
            for (int index = 0; index < texels.Length; index++)
                texels[index] = new Color32((byte)math.round(rain[index]), (byte)math.round(snow[index]), 0, 0);
        }

        private static void BoxRows(float[] values, int width, int height, int radius, float[] scratch)
        {
            for (int row = 0; row < height; row++)
            {
                int start = row * width;
                for (int column = 0; column < width; column++) scratch[column] = values[start + column];
                float sum = 0f;
                for (int offset = -radius; offset <= radius; offset++) sum += scratch[math.clamp(offset, 0, width - 1)];
                for (int column = 0; column < width; column++)
                {
                    values[start + column] = sum / (2 * radius + 1);
                    sum += scratch[math.min(column + radius + 1, width - 1)] - scratch[math.max(column - radius, 0)];
                }
            }
        }

        private static void BoxColumns(float[] values, int width, int height, int radius, float[] scratch)
        {
            for (int column = 0; column < width; column++)
            {
                for (int row = 0; row < height; row++) scratch[row] = values[row * width + column];
                float sum = 0f;
                for (int offset = -radius; offset <= radius; offset++) sum += scratch[math.clamp(offset, 0, height - 1)];
                for (int row = 0; row < height; row++)
                {
                    values[row * width + column] = sum / (2 * radius + 1);
                    sum += scratch[math.min(row + radius + 1, height - 1)] - scratch[math.max(row - radius, 0)];
                }
            }
        }

        // The texel of KindTexels under a point (Unity world metres, the map centred).
        internal static int KindTexel(C3Heightmap heightmap, float x, float z)
        {
            int width = heightmap.Width + 2 * KindsMargin, height = heightmap.Height + 2 * KindsMargin;
            int column = math.clamp((int)math.floor(x + heightmap.Width * 0.5f + KindsMargin), 0, width - 1);
            int row = math.clamp((int)math.floor(heightmap.Height * 0.5f + KindsMargin - z), 0, height - 1);
            return row * width + column;
        }

        // The season the ground under a point shows: past the map's edge,
        // the map cell the edge world mirrors there, as the map stands now.
        internal static C3CellSeason SeasonAt(C3Heightmap heightmap, C3EdgeWorldShape? edge, float x, float z)
        {
            if (edge == null || edge.Distance(x, z) <= 0f) return heightmap.ShownAt(x, z);
            (int column, int row) = edge.MirroredCell(x, z);
            return heightmap.Shown(heightmap.GetCell(column, row).Season);
        }

        // What drops fall to under a point: the ground, or the water over
        // it, on the map and past its edge (the edge world's).
        internal static float Ground(C3Heightmap heightmap, C3EdgeWorldShape? edge,
            BlobAssetReference<C3CombatTerrainBlob> water, float x, float z)
        {
            if (edge != null && edge.Distance(x, z) > 0f)
            {
                float height = edge.Height(x, z);
                // The edge's water reads its ground above its level where
                // the water does not carry on (C3EdgeWorldShape.WaterHeight).
                return edge.WaterLevel is float level && edge.WaterHeight(x, z) < level ? math.max(height, level) : height;
            }
            float ground = heightmap.SampleHeight(x, z);
            return water.IsCreated && water.Value.TryWaterSurfaceHeight(new float2(x, z), out float surface)
                ? math.max(ground, surface)
                : ground;
        }

        // Autumn and spring rain as summer does; the desert has neither.
        private static (bool Falls, bool Snows) Kind(C3CellSeason season) => season switch
        {
            C3CellSeason.Winter => (true, true),
            C3CellSeason.Desert => (false, false),
            _ => (true, false)
        };

        // The world-anchored tiles that cover the reach around the centre.
        // Each column stacks from just below its lowest ground to above its
        // highest, so a ridge or the edge world's mountains keep their drops;
        // a tile's w is that highest ground, which its drops fade out over.
        internal static int Tiles(Vector3 centre, float reach, float3 period, Func<float, float, float> ground, Vector4[] tiles)
        {
            int x0 = (int)math.floor((centre.x - reach) / period.x);
            int x1 = (int)math.floor((centre.x + reach) / period.x);
            int z0 = (int)math.floor((centre.z - reach) / period.z);
            int z1 = (int)math.floor((centre.z + reach) / period.z);
            int count = 0;
            for (int x = x0; x <= x1; x++)
                for (int z = z0; z <= z1; z++)
                {
                    // A tile wholly outside the reach's circle shows nothing.
                    float nearX = math.clamp(centre.x, x * period.x, (x + 1) * period.x);
                    float nearZ = math.clamp(centre.z, z * period.z, (z + 1) * period.z);
                    if (math.lengthsq(new float2(nearX - centre.x, nearZ - centre.z)) > reach * reach) continue;
                    float low = float.MaxValue, high = float.MinValue;
                    for (int corner = 0; corner < 9; corner++)
                    {
                        float height = ground((x + corner % 3 * 0.5f) * period.x, (z + corner / 3 * 0.5f) * period.z);
                        low = math.min(low, height);
                        high = math.max(high, height);
                    }
                    int bottom = (int)math.floor((low - BelowGround) / period.y);
                    int top = math.max(bottom + 1, (int)math.floor((high + AboveGround) / period.y));
                    for (int y = bottom; y <= top; y++)
                    {
                        if (count == tiles.Length) return count;
                        tiles[count++] = new Vector4(x * period.x, y * period.y, z * period.z, high);
                    }
                }
            return count;
        }

        // The ground around the view's centre precipitation fills: as far as
        // the camera's distance calls for near the ground, and all the
        // screen shows from high up.
        internal static float Reach(float distance, float footprint) =>
            math.max(math.clamp(distance * ReachFactor, ReachLeast, ReachMost), footprint / (1f - EdgeBand));

        // The tile size for a reach: TilePeriod up to ReachMost, widened by
        // a power of two beyond, so its tiles stay within MaximumTiles.
        internal static float3 Period(float reach)
        {
            float widen = math.min(math.exp2(math.max(0f, math.ceil(math.log2(reach / ReachMost)))), MaximumWiden);
            return TilePeriod * new float3(widen, 1f, widen);
        }

        // How far from the view's centre the ground the screen's edges show
        // lies, on the plane at the centre's height; a ray above the horizon
        // counts as far as the camera sees.
        internal static float Footprint(Camera camera, Vector3 centre)
        {
            float farthest = 0f;
            for (int point = 0; point < 9; point++)
            {
                if (point == 4) continue;
                Ray ray = camera.ViewportPointToRay(new Vector3(point % 3 * 0.5f, point / 3 * 0.5f, 0f));
                float along = ray.direction.y < -0.001f
                    ? math.min((centre.y - ray.origin.y) / ray.direction.y, camera.farClipPlane)
                    : camera.farClipPlane;
                Vector3 hit = ray.GetPoint(along);
                farthest = math.max(farthest, math.length(new float2(hit.x - centre.x, hit.z - centre.z)));
            }
            return math.min(farthest, ReachMost * MaximumWiden);
        }
    }
}
