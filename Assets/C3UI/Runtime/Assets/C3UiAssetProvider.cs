// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Assets;
using C3Runtime;
using UnityEngine;

namespace C3UI.Assets
{
    public sealed class C3UiAssetProvider : IDisposable
    {
        private readonly string gameRoot;
        private readonly C3Process process;
        private C3UiAssetCatalog catalog;
        private readonly Dictionary<string, Texture2D> textures;
        private readonly Dictionary<string, C3UiImageRegion> images;
        private readonly Dictionary<string, C3UiImageRegion> originalImages;
        private C3UiAssetCatalog? originalCatalog;
        private readonly HashSet<Texture2D> loadedTextures;
        private readonly HashSet<string> failedAssets;
        // Apart from the ordinary failures: a broken override of an image
        // must not hide the game's own.
        private readonly HashSet<string> failedOriginalAssets;

        public C3UiAssetProvider(C3Process process, string gameRoot, C3Runtime.C3AddonSet? addons = null)
        {
            this.process = process;
            this.gameRoot = Path.GetFullPath(gameRoot);
            catalog = C3UiAssetCatalog.Load(process, this.gameRoot, addons);
            textures = new Dictionary<string, Texture2D>(
                StringComparer.OrdinalIgnoreCase);
            images = new Dictionary<string, C3UiImageRegion>(
                StringComparer.OrdinalIgnoreCase);
            originalImages = new Dictionary<string, C3UiImageRegion>(StringComparer.OrdinalIgnoreCase);
            loadedTextures = new HashSet<Texture2D>();
            failedAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            failedOriginalAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            process.Install.Overrides.Changed += RefreshAssets;
        }

        public IReadOnlyCollection<Texture2D> LoadedTextures => loadedTextures;
        public C3UiAssetCatalog Catalog => catalog;
        public event Action? Changed;

        public bool TryResolve(string logicalId, out C3UiImageRegion image) =>
            TryResolve(catalog, images, failedAssets, logicalId, out image);

        // The image as the game's own files define it, whatever an override
        // or addon puts in its place: art laid out around its known canvas,
        // such as the menus' logo, which an override may pad unevenly.
        public bool TryResolveOriginal(string logicalId, out C3UiImageRegion image)
        {
            originalCatalog ??= C3UiAssetCatalog.Load(process, C3AssetSet.ForGameRoot(gameRoot));
            return TryResolve(originalCatalog, originalImages, failedOriginalAssets, logicalId, out image);
        }

        private bool TryResolve(C3UiAssetCatalog catalog, Dictionary<string, C3UiImageRegion> images, HashSet<string> failed,
            string logicalId, out C3UiImageRegion image)
        {
            image = default;
            if (images.TryGetValue(logicalId, out image))
            {
                return true;
            }

            if (failed.Contains(logicalId) ||
                !catalog.TryResolve(
                    logicalId,
                    out string? texturePath,
                    out C3UiImageCoordinates coordinates))
            {
                return false;
            }

            try
            {
                // By file: an override's texture of the same name is another.
                string resolved = catalog.ResolveTexturePath(texturePath);
                if (!textures.TryGetValue(resolved, out Texture2D texture))
                {
                    texture = C3UiBitmapReader.Read(resolved);
                    textures.Add(resolved, texture);
                    loadedTextures.Add(texture);
                }

                RectInt rect = coordinates.Resolve(texture.width, texture.height);
                Texture2D cropped = Crop(texture, rect, logicalId);
                loadedTextures.Add(cropped);
                image = new C3UiImageRegion(
                    cropped,
                    new RectInt(0, 0, cropped.width, cropped.height));
                images.Add(logicalId, image);
                return true;
            }
            catch (Exception exception) when (
                exception is IOException or InvalidDataException or ArgumentException or
                UnityException)
            {
                if (failed.Add(logicalId))
                {
                    Debug.LogError($"Could not load {logicalId}: {exception.Message}");
                }

                return false;
            }
        }

        public void Dispose()
        {
            process.Install.Overrides.Changed -= RefreshAssets;
            ClearAssets();
        }

        // Adds the art of a match's content layers (the 18th-century ships).
        public void UseContent(C3AddonSet roots)
        {
            C3AssetSet sections = C3AssetSet.ForActiveContent(process, gameRoot, roots);
            if (sections == catalog.AssetSet) return;
            Reload(sections);
        }

        private void RefreshAssets()
        {
            if (catalog.HasAssetChanges()) UseContent(catalog.Addons);
        }

        private void Reload(C3AssetSet sections)
        {
            C3UiAssetCatalog replacement = C3UiAssetCatalog.Load(process, sections);
            var previousTextures = new List<Texture2D>(loadedTextures);
            textures.Clear();
            images.Clear();
            originalImages.Clear();
            loadedTextures.Clear();
            failedAssets.Clear();
            failedOriginalAssets.Clear();
            catalog = replacement;
            try { Changed?.Invoke(); }
            finally
            {
                foreach (Texture2D texture in previousTextures)
                    C3GeneratedObject.Destroy(texture);
            }
        }

        private void ClearAssets()
        {
            foreach (Texture2D texture in loadedTextures)
            {
                C3GeneratedObject.Destroy(texture);
            }

            textures.Clear();
            images.Clear();
            originalImages.Clear();
            loadedTextures.Clear();
            failedAssets.Clear();
            failedOriginalAssets.Clear();
        }

        private static Texture2D Crop(
            Texture2D atlas,
            RectInt rect,
            string logicalId)
        {
            if (rect.xMin < 0 || rect.yMin < 0 ||
                rect.xMax > atlas.width || rect.yMax > atlas.height)
            {
                throw new InvalidDataException(
                    $"HUD material {logicalId} lies outside {atlas.name}");
            }

            Texture2D cropped = C3GeneratedObject.Mark(new Texture2D(
                rect.width,
                rect.height,
                atlas.format,
                mipChain: false,
                linear: false)
            {
                name = $"C3 HUD {logicalId}",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            });
            try
            {
                Graphics.CopyTexture(
                    atlas,
                    0,
                    0,
                    rect.xMin,
                    atlas.height - rect.yMax,
                    rect.width,
                    rect.height,
                    cropped,
                    0,
                    0,
                    0,
                    0);
                return cropped;
            }
            catch
            {
                C3GeneratedObject.Destroy(cropped);
                throw;
            }
        }
    }

    public readonly struct C3UiImageRegion
    {
        public C3UiImageRegion(Texture2D texture, RectInt atlasRect)
        {
            Texture = texture;
            AtlasRect = atlasRect;
        }

        public Texture2D Texture { get; }

        public RectInt AtlasRect { get; }
    }
}
