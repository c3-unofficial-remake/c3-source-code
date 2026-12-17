// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Materials;
using C3Runtime;
using C3Assets;
using UnityEngine;
using Unity.Profiling;
using UnityEngine.Rendering;

namespace C3Objects
{
    internal readonly struct C3ObjectRenderAsset
    {
        public C3ObjectRenderAsset(
            int meshIndex,
            int materialIndex,
            bool skinned,
            Bounds selectionBounds,
            int animationIntervalMilliseconds,
            C3ObjectAnimationClipLibrary animations)
        {
            MeshIndex = meshIndex;
            MaterialIndex = materialIndex;
            Skinned = skinned;
            SelectionBounds = selectionBounds;
            AnimationIntervalMilliseconds = animationIntervalMilliseconds;
            Animations = animations;
        }

        public int MeshIndex { get; }
        public int MaterialIndex { get; }
        public bool Skinned { get; }
        public Bounds SelectionBounds { get; }
        public int AnimationIntervalMilliseconds { get; }
        public C3ObjectAnimationClipLibrary Animations { get; }
    }

    internal sealed class C3ObjectRenderResources
    {
        private static readonly ProfilerMarker MaterialRealizeMarker = new(
            "C3.Objects.Material.Realize");
        private readonly C3Process process;
        private readonly string gameRoot;
        private readonly Shader shader;
        private readonly IReadOnlyList<Color> playerColors;
        private readonly Dictionary<string, int> materialIndices;
        private Dictionary<string, Texture2D> textures;
        private Dictionary<string, C3ObjectMaterialDefinition> textureDefinitions = new(StringComparer.OrdinalIgnoreCase);
        private C3SettingsValues appliedSettings;
        private C3AssetSet assetCatalog;
        private C3ObjectMaterialCatalog materialCatalog;
        [C3ProcessShared("parsed material libraries keyed by override roots, game root and content")]
        private static (IReadOnlyList<string> Roots, string GameRoot, C3AssetSet Assets,
            C3ObjectMaterialCatalog Materials)? reloaded;
        private readonly List<(int Index, string Library, string Name,
            C3ObjectShaderDefinition Shader, C3ObjectModelRenderAsset Model, int Player)> materialBindings = new();
        private readonly C3ObjectModelCatalog models;
        private readonly List<Material> materials;
        // Materials of the tree shader profile, which the tree sway bends.
        private readonly HashSet<int> swayingMaterials = new();
        // Blended copies drawn by fading corpses; match loading prepares these.
        private readonly Dictionary<int, Material> corpseMaterials = new();
        private readonly Dictionary<string, Task<C3DecodedObjectTexture>> pendingTextures = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim decodeWorkers = new(Math.Min(4, Environment.ProcessorCount));
        private Texture2D? whiteTexture;
        private int fallbackMaterialIndex = -1;
        // The shared set's entries by the sets (C3SharedObjectResources.SetKey)
        // that were prepared with them, and each set's last use: Trim drops
        // the least recently used sets and the entries no kept set has.
        private readonly Dictionary<int, HashSet<string>> meshSets = new();
        private readonly Dictionary<int, HashSet<string>> materialSets = new();
        private readonly Dictionary<int, string> materialTextures = new();
        private readonly Dictionary<string, HashSet<string>> textureSets = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> setUses = new(StringComparer.Ordinal);
        private long lastUse;

        // C3SharedObjectResources' bookkeeping: whose shared set this is
        // (null: none's), how many preparations and matches hold it, and
        // whether it goes once the last lets go.
        internal C3SharedObjectResources? Shared;
        internal int Users;
        internal bool Orphaned;

        public C3ObjectRenderResources(
            C3Process process,
            string gameRoot,
            Shader shader,
            IReadOnlyList<Color> playerColors,
            C3AssetSet? sourceAssets = null)
            : this(
                process,
                gameRoot,
                shader,
                playerColors,
                sourceAssets == null ? C3AssetSet.ForActiveGameRoot(process, gameRoot) :
                    C3AssetSet.ForActiveContent(process, gameRoot, sourceAssets.Addons),
                sourceMaterialCatalog: null)
        {
        }

        // Dynamic templates share the resident catalog's immutable metadata,
        // while retaining ownership of their own meshes, textures and materials.
        public C3ObjectRenderResources(C3ObjectRenderResources source)
            : this(source.process, source.gameRoot, source.shader, source.playerColors,
                source.assetCatalog, source.materialCatalog)
        {
        }

        private C3ObjectRenderResources(
            C3Process process,
            string gameRoot,
            Shader shader,
            IReadOnlyList<Color> playerColors,
            C3AssetSet sourceAssetCatalog,
            C3ObjectMaterialCatalog? sourceMaterialCatalog)
        {
            this.process = process;
            this.gameRoot = gameRoot;
            this.shader = shader;
            this.playerColors = playerColors;
            materialIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            textures = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
            assetCatalog = sourceAssetCatalog;
            materialCatalog = sourceMaterialCatalog ?? new C3ObjectMaterialCatalog(assetCatalog.Of("materials").Materials);
            models = new C3ObjectModelCatalog(assetCatalog);
            materials = new List<Material>();
            appliedSettings = process.Settings.Current;
            process.Settings.Changed += ApplyGraphicsSettings;
            process.Install.Overrides.Changed += ApplyAssetOverrides;
        }

        public static async ValueTask<C3ObjectRenderResources> CreateAsync(
            C3Process process,
            string gameRoot,
            Shader shader,
            IReadOnlyList<Color> playerColors,
            C3FrameBudget budget,
            CancellationToken cancellationToken,
            C3AssetSet? sourceAssets = null)
        {
            C3AssetSet assetCatalog = await C3AssetSet.ForActiveContentAsync(
                process, gameRoot, sourceAssets?.Addons ?? C3Runtime.C3AddonSet.Empty, budget.Progress);
            C3ObjectMaterialCatalog materialCatalog = await Task.Run(
                () => new C3ObjectMaterialCatalog(assetCatalog.Of("materials").Materials),
                cancellationToken);
            await budget.YieldIfExceededAsync(cancellationToken);
            return new C3ObjectRenderResources(
                process,
                gameRoot,
                shader,
                playerColors,
                assetCatalog,
                materialCatalog);
        }

        public IReadOnlyList<Mesh> Meshes => models.Meshes;

        // Whether the tree sway bends what the material draws as a tree,
        // whatever mesh it shares.
        public bool Sways(int materialIndex) => swayingMaterials.Contains(materialIndex);

        private static readonly int SwayModeId = Shader.PropertyToID("_C3TreeSwayMode");

        // How the tree sway moves a part: by its shader profile, what plant
        // it is, and its model's own extent.
        private C3TreeSwayMode Sway(C3ResolvedObjectPart part, C3ObjectModelRenderAsset model)
        {
            if (part.Shader.Profile != C3ObjectShaderProfile.Tree) return C3TreeSwayMode.Still;
            C3TreeSwayMode sway = C3TreeSwayModes.Of(part.Vegetation, model.SelectionBounds);
            if (sway != C3TreeSwayMode.Still) models.AllowSway(model.MeshIndex, sway == C3TreeSwayMode.Plant);
            return sway;
        }

        private void Sway(Material material, int materialIndex, C3TreeSwayMode sway)
        {
            material.SetFloat(SwayModeId, (float)sway);
            if (sway == C3TreeSwayMode.Tree) swayingMaterials.Add(materialIndex);
        }
        public IReadOnlyList<Material> Materials => materials;

        public C3ObjectModelReader.C3ParsedObjectModel Parse(C3ResolvedObjectPart part) =>
            models.Parse(part);

        public string File(string key) => assetCatalog.File(key);

        // Queue unique CPU work before realization, so ready assets can fill a
        // frame's budget instead of paying a frame continuation per file.
        public void Prefetch(C3ResolvedObjectPart part, CancellationToken token, C3LoadProgress? progress = null)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                models.Prefetch(part, decodeWorkers, token, progress);
                C3ObjectMaterialDefinition definition = materialCatalog.Resolve(part.Material.LibraryName, part.Material.Name);
                if (!definition.Texture.IsValid) return;
                string path = definition.Texture.Path.Value!;
                string key = TextureKey(path, definition);
                if (!textures.ContainsKey(key) && !(pendingTextures.TryGetValue(key, out var queued) && !queued.IsCanceled))
                    pendingTextures[key] = C3ObjectTextureReader.ReadAsync(process.Settings.Current, assetCatalog.File(path), definition, token, decodeWorkers,
                        progress).AsTask();
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException ||
                exception is NotSupportedException || exception is OverflowException)
            {
                // Realization owns the object's existing fallback and child diagnostics.
            }
        }

        public C3ObjectRenderAsset Resolve(C3ResolvedObjectPart part, int playerIndex)
        {
            C3ObjectModelRenderAsset model = models.Resolve(part);
            C3TreeSwayMode sway = Sway(part, model);
            C3ObjectMaterialDefinition definition = materialCatalog.Resolve(part.Material.LibraryName, part.Material.Name);
            bool teamColor = definition.UsesTeamMask && part.Shader.UsesTeamColor;
            int teamIndex = teamColor ? playerIndex : -1;
            string materialKey =
                $"{part.Material.LibraryName}/{part.Material.Name}|" +
                $"{teamIndex}|{teamColor}|{model.UsesVertexColors}|" +
                $"{part.Shader.GameShaderName}|{(model.Skinned ? model.MeshIndex : -1)}|{(int)sway}";
            if (!materialIndices.TryGetValue(materialKey, out int materialIndex))
            {
                Material material = CreateMaterial(
                    definition,
                    part.Shader,
                    teamColor,
                    model,
                    playerIndex);
                materialIndex = materials.Count;
                materials.Add(material);
                Sway(material, materialIndex, sway);
                materialIndices.Add(materialKey, materialIndex);
                materialBindings.Add((materialIndex, definition.LibraryName, definition.Name, part.Shader, model, playerIndex));
            }

            return new C3ObjectRenderAsset(
                model.MeshIndex,
                materialIndex,
                model.Skinned,
                model.SelectionBounds,
                model.AnimationIntervalMilliseconds,
                model.Animations);
        }

        public async ValueTask<C3ObjectRenderAsset> ResolveAsync(
            C3ResolvedObjectPart part,
            int playerIndex,
            C3FrameBudget budget,
            CancellationToken cancellationToken,
            string? set = null)
        {
            C3ObjectModelRenderAsset model = await models.ResolveAsync(
                part,
                budget,
                cancellationToken);
            C3TreeSwayMode sway = Sway(part, model);
            C3ObjectMaterialDefinition definition = materialCatalog.Resolve(
                part.Material.LibraryName,
                part.Material.Name);
            bool teamColor = definition.UsesTeamMask && part.Shader.UsesTeamColor;
            int teamIndex = teamColor ? playerIndex : -1;
            string materialKey =
                $"{part.Material.LibraryName}/{part.Material.Name}|" +
                $"{teamIndex}|{teamColor}|{model.UsesVertexColors}|" +
                $"{part.Shader.GameShaderName}|{(model.Skinned ? model.MeshIndex : -1)}|{(int)sway}";
            if (!materialIndices.TryGetValue(materialKey, out int materialIndex))
            {
                Texture2D texture = await TextureAsync(
                    definition,
                    budget,
                    cancellationToken);
                await budget.YieldIfExceededAsync(cancellationToken);
                // Another preparation into this set may have made it meanwhile.
                if (!materialIndices.TryGetValue(materialKey, out materialIndex))
                {
                    using var timing = C3LoadProfiler.Measure(budget.Progress, "preload/Unity material creation");
                    using var marker = MaterialRealizeMarker.Auto();
                    Material material = CreateMaterial(
                        definition,
                        part.Shader,
                        teamColor,
                        model,
                        playerIndex,
                        texture);
                    materialIndex = materials.Count;
                    materials.Add(material);
                    Sway(material, materialIndex, sway);
                    materialIndices.Add(materialKey, materialIndex);
                    materialBindings.Add((materialIndex, definition.LibraryName,
                        definition.Name, part.Shader, model, playerIndex));
                    if (definition.Texture.IsValid)
                        materialTextures[materialIndex] = TextureKey(definition.Texture.Path.Value!, definition);
                }
            }

            if (set != null)
            {
                Tag(meshSets, model.MeshIndex, set);
                Tag(materialSets, materialIndex, set);
                if (materialTextures.TryGetValue(materialIndex, out string textureKey))
                    Tag(textureSets, textureKey, set);
            }

            return new C3ObjectRenderAsset(
                model.MeshIndex,
                materialIndex,
                model.Skinned,
                model.SelectionBounds,
                model.AnimationIntervalMilliseconds,
                model.Animations);
        }

        public C3ObjectRenderAsset Fallback()
        {
            C3ObjectModelRenderAsset model = models.Fallback();

            if (fallbackMaterialIndex < 0)
            {
                Material material = new(shader)
                {
                    name = "C3 Unsupported Object",
                    enableInstancing = true
                };
                material.SetTexture("_BaseMap", WhiteTexture());
                material.SetVector("_TeamColor", Color.white);
                material.SetFloat("_UseTeamColor", 0f);
                material.SetFloat("_UseVertexColor", 0f);
                material.SetFloat("_UseTextureAlpha", 0f);
                material.SetFloat("_C3SkinEnabled", 0f);
                material.SetVector("_UvTransform", new Vector4(1f, 1f, 0f, 0f));
                material.SetVector("_AmbientColor", Color.white);
                material.SetVector("_DiffuseColor", new Color(1f, 0.05f, 0.7f, 1f));
                material.SetVector("_EmissionColor", new Color(0.3f, 0f, 0.15f, 1f));
                material.SetVector("_SpecularColor", Color.clear);
                material.SetFloat("_Shininess", 16f);
                material.SetFloat("_NoLighting", 0f);
                material.SetFloat("_ShaderProfile", (float)C3ObjectShaderProfile.VertexLit);
                material.SetFloat("_ReceiveShadows", 1f);
                material.SetFloat("_AlphaClip", 0f);
                material.SetFloat("_AlphaCutoff", 0.5f);
                material.SetFloat("_CastShadows", 1f);
                material.SetFloat("_Cull", (float)CullMode.Back);
                material.SetFloat("_SrcBlend", (float)BlendMode.One);
                material.SetFloat("_DstBlend", (float)BlendMode.Zero);
                material.SetFloat("_ZWrite", 1f);
                material.SetFloat("_ZTest", (float)CompareFunction.LessEqual);
                fallbackMaterialIndex = materials.Count;
                materials.Add(material);
            }

            return new C3ObjectRenderAsset(
                model.MeshIndex,
                fallbackMaterialIndex,
                model.Skinned,
                model.SelectionBounds,
                model.AnimationIntervalMilliseconds,
                model.Animations);
        }

        // The original draws a dying unit with transparency blending and
        // depth writes on; the corpse's alpha comes from its C3CorpseFade.
        public Material CorpseMaterial(int materialIndex)
        {
            if (corpseMaterials.TryGetValue(materialIndex, out Material corpse))
            {
                return corpse;
            }

            corpse = new Material(materials[materialIndex]);
            ConfigureCorpse(corpse);
            C3GeneratedObject.Mark(corpse);
            corpseMaterials.Add(materialIndex, corpse);
            return corpse;
        }

        private static void ConfigureCorpse(Material corpse)
        {
            corpse.name += " (corpse)";
            if (corpse.GetFloat("_DstBlend") == (float)BlendMode.Zero)
            {
                corpse.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                corpse.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            }

            corpse.renderQueue = (int)RenderQueue.Transparent;
        }

        internal void Use(string set) => setUses[set] = ++lastUse;

        private static void Tag<TKey>(Dictionary<TKey, HashSet<string>> entries, TKey key, string set)
        {
            if (!entries.TryGetValue(key, out HashSet<string> sets)) entries.Add(key, sets = new HashSet<string>());
            sets.Add(set);
        }

        // Drops the least recently used sets, never the last used, until the
        // entries left fit maximumBytes. Only while no one holds the set.
        internal void Trim(long maximumBytes)
        {
            while (setUses.Count > 1 && MemoryBytes() > maximumBytes)
            {
                string oldest = setUses.OrderBy(use => use.Value).First().Key;
                setUses.Remove(oldest);
                foreach (int index in Untag(materialSets, oldest))
                {
                    C3GeneratedObject.Destroy(materials[index]);
                    materials[index] = null!;
                    if (corpseMaterials.Remove(index, out Material corpse)) C3GeneratedObject.Destroy(corpse);
                    materialTextures.Remove(index);
                    materialBindings.RemoveAll(binding => binding.Index == index);
                    foreach (var key in materialIndices.Where(entry => entry.Value == index).Select(entry => entry.Key).ToArray())
                        materialIndices.Remove(key);
                }

                foreach (string key in Untag(textureSets, oldest))
                {
                    if (textures.Remove(key, out Texture2D texture)) C3GeneratedObject.Destroy(texture);
                    textureDefinitions.Remove(key);
                }

                foreach (int index in Untag(meshSets, oldest)) models.Evict(index);
            }
        }

        // The entries only the set had.
        private static List<TKey> Untag<TKey>(Dictionary<TKey, HashSet<string>> entries, string set)
        {
            var orphans = new List<TKey>();
            foreach (KeyValuePair<TKey, HashSet<string>> entry in entries)
                if (entry.Value.Remove(set) && entry.Value.Count == 0) orphans.Add(entry.Key);
            foreach (TKey key in orphans) entries.Remove(key);
            return orphans;
        }

        // Meshes, their bone poses and textures; materials are small.
        public long MemoryBytes()
        {
            long bytes = models.MemoryBytes();
            foreach (Texture2D texture in textures.Values)
                bytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(texture);
            return bytes;
        }

        public void MarkGenerated()
        {
            foreach (Material material in materials)
            {
                if (material != null) C3GeneratedObject.Mark(material);
            }

            foreach (Texture2D texture in textures.Values)
            {
                C3GeneratedObject.Mark(texture);
            }

            models.MarkGenerated();
            if (whiteTexture != null)
            {
                C3GeneratedObject.Mark(whiteTexture);
            }
        }

        public void Destroy()
        {
            pendingTextures.Clear();
            process.Settings.Changed -= ApplyGraphicsSettings;
            process.Install.Overrides.Changed -= ApplyAssetOverrides;
            foreach (Material material in materials)
            {
                C3GeneratedObject.Destroy(material);
            }

            foreach (Material corpse in corpseMaterials.Values)
            {
                C3GeneratedObject.Destroy(corpse);
            }

            corpseMaterials.Clear();

            models.Destroy();

            foreach (Texture2D texture in textures.Values)
            {
                C3GeneratedObject.Destroy(texture);
            }

            if (whiteTexture != null)
            {
                C3GeneratedObject.Destroy(whiteTexture);
            }
            materials.Clear();
            swayingMaterials.Clear();
            materialIndices.Clear();
            textures.Clear();
            textureDefinitions.Clear();
            whiteTexture = null;
            fallbackMaterialIndex = -1;
        }

        private Material CreateMaterial(
            C3ObjectMaterialDefinition definition,
            C3ObjectShaderDefinition gameShader,
            bool teamColor,
            C3ObjectModelRenderAsset model,
            int playerIndex)
        {
            return CreateMaterial(
                definition,
                gameShader,
                teamColor,
                model,
                playerIndex,
                Texture(definition));
        }

        private Material CreateMaterial(
            C3ObjectMaterialDefinition definition,
            C3ObjectShaderDefinition gameShader,
            bool teamColor,
            C3ObjectModelRenderAsset model,
            int playerIndex,
            Texture2D texture)
        {
            Material material = new(shader)
            {
                name = teamColor
                    ? $"{definition.Name} player {playerIndex} [{gameShader.Profile}]"
                    : $"{definition.Name} [{gameShader.Profile}]",
                enableInstancing = true
            };
            try
            {
                Color color = teamColor
                    ? playerColors[playerIndex % playerColors.Count]
                    : Color.white;
                material.SetTexture("_BaseMap", texture);
                material.SetVector("_TeamColor", color);
                material.SetFloat("_UseTeamColor", teamColor ? 1f : 0f);
                material.SetFloat("_UseVertexColor", model.UsesVertexColors ? 1f : 0f);
                models.ConfigureSkinning(material, model);

                material.SetVector("_UvTransform", new Vector4(
                    definition.UvScale.x,
                    definition.UvScale.y,
                    definition.UvOffset.x,
                    definition.UvOffset.y));
                material.SetVector("_AmbientColor", definition.Ambient);
                material.SetVector("_DiffuseColor", definition.Diffuse);
                material.SetVector("_EmissionColor", definition.Emission);
                material.SetVector("_SpecularColor", definition.Specular);
                material.SetFloat("_Shininess", definition.Shininess);
                bool unlit = definition.NoLighting ||
                    gameShader.Profile == C3ObjectShaderProfile.BoneMask ||
                    gameShader.Profile == C3ObjectShaderProfile.Fx;
                material.SetFloat("_NoLighting", unlit ? 1f : 0f);
                material.SetFloat("_ShaderProfile", (float)gameShader.Profile);
                material.SetFloat("_ReceiveShadows", gameShader.ReceivesShadows ? 1f : 0f);
                material.SetFloat(
                    "_Cull",
                    definition.CullBackFaces
                        ? (float)CullMode.Back
                        : (float)CullMode.Off);
                ConfigureBlend(
                    material,
                    definition.BlendMode,
                    gameShader.Profile);
                return material;
            }
            catch
            {
                C3GeneratedObject.Destroy(material);
                throw;
            }
        }

        private static void ConfigureBlend(
            Material material,
            C3ObjectBlendMode blendMode,
            C3ObjectShaderProfile profile)
        {
            bool alphaClip = blendMode == C3ObjectBlendMode.AlphaTest50 ||
                blendMode == C3ObjectBlendMode.AlphaTest100;
            bool transparent = blendMode == C3ObjectBlendMode.Transparency ||
                blendMode == C3ObjectBlendMode.Additive;
            bool teamShader = profile == C3ObjectShaderProfile.Building ||
                profile == C3ObjectShaderProfile.Unit;
            material.SetFloat("_AlphaClip", alphaClip ? 1f : 0f);
            material.SetFloat(
                "_AlphaCutoff",
                blendMode == C3ObjectBlendMode.AlphaTest100 ? 1f : 0.5f);
            material.SetFloat(
                "_UseTextureAlpha",
                !teamShader && (alphaClip || transparent) ? 1f : 0f);
            bool castsShadows = !transparent &&
                profile != C3ObjectShaderProfile.BoneMask &&
                profile != C3ObjectShaderProfile.Fx;
            material.SetFloat("_CastShadows", castsShadows ? 1f : 0f);
            material.SetFloat("_ZTest", (float)CompareFunction.Less);
            if (blendMode == C3ObjectBlendMode.Additive)
            {
                material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                material.SetFloat("_DstBlend", (float)BlendMode.One);
                material.SetFloat("_ZWrite", 0f);
                material.renderQueue = (int)RenderQueue.Transparent;
                return;
            }

            if (transparent)
            {
                material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                material.SetFloat("_ZWrite", 0f);
                material.renderQueue = (int)RenderQueue.Transparent;
                return;
            }

            material.SetFloat("_SrcBlend", (float)BlendMode.One);
            material.SetFloat("_DstBlend", (float)BlendMode.Zero);
            material.SetFloat("_ZWrite", 1f);
            material.renderQueue = alphaClip
                ? (int)RenderQueue.AlphaTest
                : (int)RenderQueue.Geometry;
        }

        private Texture2D Texture(C3ObjectMaterialDefinition definition)
        {
            if (!definition.Texture.IsValid)
            {
                return WhiteTexture();
            }

            string assetPath = definition.Texture.Path.Value ??
                throw new InvalidDataException("material texture path is missing");
            string key = TextureKey(assetPath, definition);
            if (textures.TryGetValue(key, out Texture2D cached))
            {
                return cached;
            }

            Texture2D texture = ReadTexture(definition, assetCatalog);
            textures.Add(key, texture);
            textureDefinitions.Add(key, definition);
            return texture;
        }

        private async ValueTask<Texture2D> TextureAsync(
            C3ObjectMaterialDefinition definition,
            C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            if (!definition.Texture.IsValid)
            {
                return WhiteTexture();
            }

            string assetPath = definition.Texture.Path.Value ??
                throw new InvalidDataException("material texture path is missing");
            string key = TextureKey(assetPath, definition);
            if (textures.TryGetValue(key, out Texture2D cached))
            {
                return cached;
            }

            C3DecodedObjectTexture decoded;
            try
            {
                decoded = pendingTextures.TryGetValue(key, out var decoding)
                    ? await decoding
                    : await C3ObjectTextureReader.ReadAsync(process.Settings.Current, assetCatalog.File(assetPath), definition, cancellationToken,
                        progress: budget.Progress);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Another preparation queued it and was cancelled.
                decoded = await C3ObjectTextureReader.ReadAsync(process.Settings.Current, assetCatalog.File(assetPath), definition, cancellationToken,
                    progress: budget.Progress);
            }
            pendingTextures.Remove(key);
            await budget.YieldIfExceededAsync(cancellationToken);
            if (textures.TryGetValue(key, out cached))
            {
                return cached;
            }

            Texture2D texture = C3ObjectTextureReader.Realize(decoded, process.Settings.Current, budget.Progress);
            textures.Add(key, texture);
            textureDefinitions.Add(key, definition);
            return texture;
        }

        private static string TextureKey(
            string assetPath,
            C3ObjectMaterialDefinition definition)
        {
            return string.Join(
                "|",
                assetPath,
                definition.FilterMode,
                definition.WrapMode,
                definition.AnisoLevel,
                definition.IgnoreDdsDetailLevel);
        }

        private Texture2D ReadTexture(
            C3ObjectMaterialDefinition definition,
            C3AssetSet assets)
        {
            return C3ObjectTextureReader.Read(process.Settings.Current, assets.File(definition.Texture.Path.Value ??
                throw new InvalidDataException("material texture path is missing")), definition);
        }

        private void ApplyGraphicsSettings()
        {
            C3SettingsValues settings = process.Settings.Current;
            if (settings.TextureQuality != appliedSettings.TextureQuality)
            {
                ReloadTextures(assetCatalog);
            }
            foreach (Texture2D texture in textures.Values)
                process.Graphics.ApplyTextureFiltering(texture);
            appliedSettings = settings;
        }

        private void ApplyAssetOverrides()
        {
            if (!assetCatalog.HasAssetChanges(process))
            {
                return;
            }

            // Every resource set reloads on the same roots change: parse the
            // material libraries once for all that share the content.
            IReadOnlyList<string> roots = process.Install.Overrides.Roots;
            if (reloaded is not { } shared || !ReferenceEquals(shared.Roots, roots) || shared.GameRoot != gameRoot ||
                shared.Assets.Addons.Key != assetCatalog.Addons.Key)
            {
                C3AssetSet assets = C3AssetSet.ForActiveContent(process, gameRoot, assetCatalog.Addons);
                shared = (roots, gameRoot, assets, new C3ObjectMaterialCatalog(assets.Of("materials").Materials));
                reloaded = shared;
            }
            C3AssetSet activeAssets = shared.Assets;
            C3ObjectMaterialCatalog nextCatalog = shared.Materials;
            var previousTextures = textures;
            var previousDefinitions = textureDefinitions;
            C3AssetSet previousAssets = assetCatalog;
            textures = new(StringComparer.OrdinalIgnoreCase);
            textureDefinitions = new(StringComparer.OrdinalIgnoreCase);
            assetCatalog = activeAssets;
            var replacements = new List<Material>();
            try
            {
                foreach (var binding in materialBindings)
                {
                    C3ObjectMaterialDefinition definition = nextCatalog.Resolve(binding.Library, binding.Name);
                    Material replacement = CreateMaterial(definition, binding.Shader,
                        definition.UsesTeamMask && binding.Shader.UsesTeamColor,
                        binding.Model, binding.Player);
                    // The season changes the look, never how the sway moves it.
                    replacement.SetFloat(SwayModeId, materials[binding.Index].GetFloat(SwayModeId));
                    replacements.Add(replacement);
                }
            }
            catch
            {
                foreach (Material replacement in replacements) C3GeneratedObject.Destroy(replacement);
                foreach (Texture2D texture in textures.Values) C3GeneratedObject.Destroy(texture);
                textures = previousTextures;
                textureDefinitions = previousDefinitions;
                assetCatalog = previousAssets;
                throw;
            }
            for (int index = 0; index < materialBindings.Count; index++)
            {
                materials[materialBindings[index].Index].CopyPropertiesFromMaterial(replacements[index]);
                C3GeneratedObject.Destroy(replacements[index]);
            }
            foreach (KeyValuePair<int, Material> corpse in corpseMaterials)
            {
                corpse.Value.CopyPropertiesFromMaterial(materials[corpse.Key]);
                corpse.Value.name = materials[corpse.Key].name;
                ConfigureCorpse(corpse.Value);
            }
            foreach (Texture2D texture in textures.Values) C3GeneratedObject.Mark(texture);
            foreach (Texture2D texture in previousTextures.Values) C3GeneratedObject.Destroy(texture);
            materialCatalog = nextCatalog;
            appliedSettings = process.Settings.Current;
            models.SetAssetCatalog(activeAssets);
        }

        private void ReloadTextures(C3AssetSet assets)
        {
            var replacements = new Dictionary<Texture2D, Texture2D>();
            try
            {
                foreach (var entry in textures)
                {
                    Texture2D replacement = ReadTexture(
                        textureDefinitions[entry.Key],
                        assets);
                    C3GeneratedObject.Mark(replacement);
                    replacements.Add(entry.Value, replacement);
                }
            }
            catch
            {
                foreach (Texture2D replacement in replacements.Values)
                    C3GeneratedObject.Destroy(replacement);
                throw;
            }

            foreach (Material material in materials.Concat(corpseMaterials.Values))
            {
                if (material != null && material.GetTexture("_BaseMap") is Texture2D original &&
                    replacements.TryGetValue(original, out Texture2D replacement))
                    material.SetTexture("_BaseMap", replacement);
            }
            foreach (string key in textureDefinitions.Keys)
                textures[key] = replacements[textures[key]];
            foreach (Texture2D original in replacements.Keys)
                C3GeneratedObject.Destroy(original);
        }

        private Texture2D WhiteTexture()
        {
            return whiteTexture ??= C3ObjectTextureReader.CreateWhite();
        }

    }

    // The process's set of object meshes, textures and materials
    // (C3Process.ObjectResources). The setup screens' previews and
    // warm-ups and the matches they start prepare into it, so Start Game finds what they already built, and the
    // set outlives the match for the next one. Each preparation names its
    // set: a match's nations and season. When the last holder lets go and
    // the set is over MaximumBytes, Trim drops the least recently used sets.
    internal sealed class C3SharedObjectResources
    {
        private Task<C3ObjectRenderResources>? set;
        private string? setRoot;
        private C3AssetSet? setSourceAssets;

        // Several matches of four nations each. Edit-mode tests keep
        // nothing between their matches unless they set the override.
        internal long? MaximumBytesOverride { get; set; }
        private long MaximumBytes => MaximumBytesOverride ?? (Application.isPlaying ? 2L << 30 : 0);

        public static string SetKey(IEnumerable<string> countrySids, C3ObjectSeason season) =>
            season + ":" + string.Join(",", countrySids.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(sid => sid, StringComparer.OrdinalIgnoreCase));

        // The set, held until Return; preparing under setKey marks it used.
        public async ValueTask<C3ObjectRenderResources> AcquireAsync(
            C3Process process,
            string gameRoot,
            string setKey,
            C3FrameBudget budget,
            CancellationToken cancellationToken,
            C3AssetSet? sourceAssets = null)
        {
            string root = Path.GetFullPath(gameRoot);
            C3AssetSet? addonAssets = sourceAssets is { Addons: { Count: > 0 } } ? sourceAssets : null;
            if (set == null || set.IsFaulted || set.IsCanceled ||
                !string.Equals(setRoot, root, StringComparison.OrdinalIgnoreCase) || setSourceAssets != addonAssets)
            {
                Release();
                setRoot = root;
                setSourceAssets = addonAssets;
                // Shared by every caller, so no caller's cancellation stops it.
                set = CreateAsync(process, root, budget, sourceAssets);
            }

            Task<C3ObjectRenderResources> acquired = set;
            await Task.WhenAny(acquired, Task.Delay(Timeout.Infinite, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            C3ObjectRenderResources resources = await acquired;
            resources.Users++;
            resources.Use(setKey);
            return resources;
        }

        private async Task<C3ObjectRenderResources> CreateAsync(C3Process process, string root, C3FrameBudget budget,
            C3AssetSet? sourceAssets)
        {
            C3ObjectRenderResources created = await C3ObjectRenderResources.CreateAsync(process, root,
                C3MapObjectBuilder.ResolveShader(null), C3PlayerColors.All(process, sourceAssets?.Addons), budget, CancellationToken.None, sourceAssets);
            created.Shared = this;
            return created;
        }

        // The set once made; null while none is.
        public C3ObjectRenderResources? Current =>
            set is { IsCompletedSuccessfully: true } ? set.Result : null;

        public static bool IsShared(C3ObjectRenderResources resources) => resources.Shared != null;

        // The next acquire makes a new set; this one goes once no one holds it.
        public void Release()
        {
            Task<C3ObjectRenderResources>? released = set;
            set = null;
            setRoot = null;
            setSourceAssets = null;
            if (released == null) return;
            if (released.IsCompleted)
            {
                if (released.IsCompletedSuccessfully) Orphan(released.Result);
                return;
            }

            _ = released.ContinueWith(task => Orphan(task.Result), CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private static void Orphan(C3ObjectRenderResources resources)
        {
            resources.Orphaned = true;
            if (resources.Users == 0) resources.Destroy();
        }

        // A preparation or match is done with the resources it prepared into.
        public static void Return(C3ObjectRenderResources resources)
        {
            if (resources.Shared is not { } owner)
            {
                resources.Destroy();
                return;
            }

            if (--resources.Users > 0) return;
            if (resources.Orphaned)
            {
                resources.Destroy();
                return;
            }

            if (owner.MaximumBytes <= 0)
            {
                owner.Release();
                return;
            }

            long before = resources.MemoryBytes();
            resources.Trim(owner.MaximumBytes);
            Debug.Log(FormattableString.Invariant(
                $"C3 object assets: {resources.MemoryBytes() >> 20} MB kept of {before >> 20} MB."));
        }
    }
}
