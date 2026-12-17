// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using C3Runtime;
using C3UI.Assets;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;
using Key = C3World.C3ReplayMinimapSamples.Key;
using Sample = C3World.C3ReplayMinimapSamples.Sample;

namespace C3Presentation
{
    // One independent read/render at a time; only the latest requested sample
    // advances. Completed GPU images are bounded and reused across hovers.
    internal sealed class C3ReplayMinimapPreview : IDisposable
    {
        private const int ImageSize = 256;
        private const int CacheSize = 16;
        private const double DebounceSeconds = .075;
        private readonly C3ReplayMinimapSamples samples;
        private readonly Func<Key, bool, Task<Sample>> read;
        private readonly Func<double> clock;
        private readonly string gameRoot;
        // The playing client's minimap terrain, for recordings without a
        // stored background; never owned here.
        private readonly Func<Texture?> liveTerrain;
        private readonly LinkedList<(Key Key, RenderTexture? Image, IReadOnlyDictionary<uint, int>? Scores)> cache = new();
        private readonly C3MinimapState state = new(Array.Empty<Vector2>());
        private NativeList<C3MinimapObject> markers;
        private C3MinimapElement? minimap;
        private GameObject? host;
        private UIDocument? document;
        private PanelSettings? panel;
        private RenderTexture? target;
        private Texture2D? terrain;
        private string? background;
        private Key? wanted, loading, rendering;
        private IReadOnlyDictionary<uint, int>? renderingScores;
        private Task<(Sample Sample, C3MinimapObject[] Markers, Color[]? Palette, int AssetRevision)>? pending;
        private C3InterfaceAssetCatalog? interfaceAssets;
        // The recording's addons, whose markers and palette the live minimap
        // shows too; the menu's when null.
        private readonly C3AddonSet? addons;
        internal C3AddonSet? AssetAddons => interfaceAssets?.Addons;
        private int assetRevision;
        private double requestedAt;
        private int generatedFrame = -1;
        private bool disposed;

        private readonly C3Process process;

        internal C3ReplayMinimapPreview(C3Process process, C3ReplayMinimapSamples samples,
            Func<Key, bool, Task<Sample>> read, string gameRoot, Func<double>? clock = null,
            Func<Texture?>? liveTerrain = null, C3AddonSet? addons = null)
        {
            this.process = process;
            this.addons = addons;
            this.samples = samples; this.read = read; this.gameRoot = gameRoot;
            this.clock = clock ?? (() => Time.realtimeSinceStartupAsDouble);
            this.liveTerrain = liveTerrain ?? (() => null);
            process.Install.Overrides.Changed += RefreshAssets;
            process.Settings.Changed += RefreshAssets;
        }

        private void RefreshAssets()
        {
            if (interfaceAssets == null || !interfaceAssets.HasAssetChanges(process, addons ?? process.ActiveAddons)) return;
            interfaceAssets = C3InterfaceAssetCatalog.Load(process, gameRoot, addons);
            assetRevision++;
            foreach (var entry in cache) C3GeneratedObject.Destroy(entry.Image);
            cache.Clear();
            rendering = null;
            if (document != null) document.enabled = false;
            minimap?.Dispose();
            minimap = null;
            Show(null, null);
        }

        // A finished image, or null when the requested time has none.
        internal event Action<RenderTexture?>? Changed;
        // The scores shown with it, by slot, as the viewer may see them.
        internal event Action<IReadOnlyDictionary<uint, int>?>? ScoresChanged;
        // The requested image is not ready; the last one stays meanwhile.
        internal event Action? Loading;

        // What a sample draws over: the stored background once one is decoded,
        // otherwise the playing client's terrain.
        internal Texture? Terrain => terrain != null ? terrain : liveTerrain();

        internal void Request(ulong tick, uint player)
        {
            if (disposed) return;
            Key? key = samples.At(tick, player);
            if (Nullable.Equals(wanted, key)) return;
            wanted = key;
            requestedAt = clock();
            if (key is not { } chosen) Show(null, null);
            else if (!ShowCached(chosen)) Loading?.Invoke();
        }

        internal void Hide()
        {
            wanted = null;
            if (document != null) document.enabled = false;
            rendering = null;
        }

        private bool ShowCached(Key key)
        {
            for (var node = cache.First; node != null; node = node.Next)
            {
                if (!node.Value.Key.Equals(key)) continue;
                var result = node.Value;
                cache.Remove(node);
                cache.AddFirst(result);
                Show(result.Image, result.Scores);
                return true;
            }
            return false;
        }

        internal void Update()
        {
            if (disposed) return;
            if (rendering is { } drawn && generatedFrame >= 0 && Time.frameCount > generatedFrame)
            {
                if (Nullable.Equals(wanted, drawn))
                {
                    var image = C3GeneratedObject.Mark(new RenderTexture(ImageSize, ImageSize, 0, RenderTextureFormat.ARGB32,
                            RenderTextureReadWrite.Linear)
                        { name = "C3 Replay Minimap Sample", filterMode = FilterMode.Point });
                    image.Create();
                    Graphics.CopyTexture(target!, image);
                    Remember(drawn, image, renderingScores);
                    Show(image, renderingScores);
                }
                document!.enabled = false;
                rendering = null;
            }
            if (pending is { IsCompleted: true })
            {
                Key key = loading!.Value;
                var finished = pending;
                pending = null;
                loading = null;
                try
                {
                    var prepared = finished.GetAwaiter().GetResult();
                    if (prepared.AssetRevision == assetRevision && Nullable.Equals(wanted, key))
                        Draw(key, prepared.Sample, prepared.Markers, prepared.Palette);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                    C3GameplayDataException or C3WireFormatException or ArgumentException or UnityException)
                {
                    Remember(key, null, null);
                    if (Nullable.Equals(wanted, key)) Show(null, null);
                    Debug.LogWarning($"Could not preview replay minimap: {exception.Message}");
                }
            }
            if (pending != null || rendering != null || wanted is not { } requested ||
                cache.Any(entry => entry.Key.Equals(requested)) || clock() - requestedAt < DebounceSeconds) return;
            interfaceAssets ??= C3InterfaceAssetCatalog.Load(process, gameRoot, addons);
            int revision = assetRevision;
            bool needsPalette = minimap == null;
            C3AddonSet shown = interfaceAssets.Addons;
            var colors = samples.Meta.players.ToDictionary(player => (uint)player.slot, player => player.color);
            float size = Math.Max(samples.Meta.map.width, samples.Meta.map.height);
            loading = requested;
            Task<Sample> reading = read(requested, background != requested.Background);
            pending = Task.Run(async () =>
            {
                Sample sample = await reading.ConfigureAwait(false);
                var geometry = new C3MinimapObject[sample.Markers.Length];
                for (int index = 0; index < geometry.Length; index++)
                {
                    var marker = sample.Markers[index];
                    int color = colors.TryGetValue(marker.Owner, out int assigned) ? assigned : C3MinimapObject.UnlistedColor(marker.Owner);
                    geometry[index] = new C3MinimapObject(math.saturate(marker.Position / size + .5f), color, marker.Building);
                }
                Color[]? palette = needsPalette ? await LoadPaletteAsync(shown).ConfigureAwait(false) : null;
                return (sample, geometry, palette, revision);
            });
        }

        private async Task<Color[]> LoadPaletteAsync(C3AddonSet addons)
        {
            try { return (await C3InterfaceData.ForAsync(gameRoot, addons).ConfigureAwait(false)).PlayerColors; }
            catch (Exception exception) when (exception is C3GameplayDataException or InvalidDataException or
                IOException or UnauthorizedAccessException)
            {
                return (await C3InterfaceData.ForAsync(gameRoot, C3AddonSet.Empty).ConfigureAwait(false)).PlayerColors;
            }
        }

        private void Draw(Key key, Sample sample, C3MinimapObject[] geometry, Color[]? palette)
        {
            if (sample.Background != null)
            {
                var replacement = C3GeneratedObject.Mark(new Texture2D(2, 2, TextureFormat.RGB24, false));
                if (!replacement.LoadImage(sample.Background))
                {
                    C3GeneratedObject.Destroy(replacement);
                    throw new InvalidDataException("Invalid minimap background image.");
                }
                replacement.filterMode = FilterMode.Bilinear;
                C3GeneratedObject.Destroy(terrain);
                terrain = replacement;
                state.Terrain = terrain;
                background = key.Background;
            }
            else if (key.Background.Length == 0)
            {
                C3GeneratedObject.Destroy(terrain);
                terrain = null;
                state.Terrain = liveTerrain();
                background = key.Background;
            }
            if (!markers.IsCreated) markers = new NativeList<C3MinimapObject>(geometry.Length, Allocator.Persistent);
            markers.ResizeUninitialized(geometry.Length);
            markers.AsArray().CopyFrom(geometry);
            state.Objects = markers.AsArray().AsReadOnly();
            if (sample.FogAlpha == null)
            {
                C3GeneratedObject.Destroy(state.Fog);
                state.Fog = null;
            }
            else
            {
                if (state.Fog == null || state.Fog.width != sample.Columns || state.Fog.height != sample.Rows)
                {
                    C3GeneratedObject.Destroy(state.Fog);
                    state.Fog = C3MinimapPresentation.CreateFogOverlay(sample.Columns, sample.Rows);
                }
                state.Fog.LoadRawTextureData(sample.FogAlpha);
                state.Fog.Apply(false, false);
                state.FogBounds = sample.FogBounds;
            }
            if (document == null)
            {
                // Drawn as the screen draws the HUD (C3ScreenFrame): a gamma
                // frame, so the sample shows the minimap's own colours.
                target = C3GeneratedObject.Mark(new RenderTexture(ImageSize, ImageSize, 0, RenderTextureFormat.ARGB32,
                        RenderTextureReadWrite.Linear)
                    { name = "C3 Replay Minimap Render", filterMode = FilterMode.Point });
                target.Create();
                panel = C3GeneratedObject.Mark(ScriptableObject.CreateInstance<PanelSettings>());
                panel.themeStyleSheet = Resources.Load<ThemeStyleSheet>("C3RuntimeTheme");
                panel.targetTexture = target;
                panel.scaleMode = PanelScaleMode.ConstantPixelSize;
                panel.scale = 1;
                panel.clearColor = true;
                panel.forceGammaRendering = true;
                host = C3GeneratedObject.Mark(new GameObject("C3 Replay Minimap Preview"));
                document = host.AddComponent<UIDocument>();
                document.panelSettings = panel;
            }
            if (minimap == null)
            {
                minimap = new C3MinimapElement(state, Layers, process, previewAssets: interfaceAssets!, previewPalette: palette);
                minimap.generateVisualContent += _ => generatedFrame = Time.frameCount;
            }
            document.enabled = true;
            document.rootVisualElement.Add(minimap);
            state.NotifyChanged(C3MinimapLayers.All);
            generatedFrame = -1;
            minimap.MarkDirtyRepaint();
            rendering = key;
            renderingScores = sample.Scores;
        }

        private const C3MinimapLayers Layers = C3MinimapLayers.Terrain | C3MinimapLayers.Objects | C3MinimapLayers.Fog;

        private void Show(RenderTexture? image, IReadOnlyDictionary<uint, int>? scores)
        {
            Changed?.Invoke(image);
            ScoresChanged?.Invoke(scores);
        }

        private void Remember(Key key, RenderTexture? image, IReadOnlyDictionary<uint, int>? scores)
        {
            cache.AddFirst((key, image, scores));
            if (cache.Count <= CacheSize) return;
            C3GeneratedObject.Destroy(cache.Last!.Value.Image);
            cache.RemoveLast();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            process.Install.Overrides.Changed -= RefreshAssets;
            process.Settings.Changed -= RefreshAssets;
            Hide();
            // Observe failed discarded reads without continuing on Unity's thread.
            if (pending != null) _ = pending.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            minimap?.Dispose();
            if (markers.IsCreated) markers.Dispose();
            C3GeneratedObject.Destroy(host);
            C3GeneratedObject.Destroy(panel);
            C3GeneratedObject.Destroy(target);
            C3GeneratedObject.Destroy(terrain);
            C3GeneratedObject.Destroy(state.Fog);
            foreach (var entry in cache) C3GeneratedObject.Destroy(entry.Image);
            cache.Clear();
        }
    }
}
