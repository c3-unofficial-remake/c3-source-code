// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using C3Runtime;
using C3Assets;
using UnityEngine;

namespace C3UI.Assets
{
    public sealed class C3UiAssetCatalog
    {
        private const string MaterialScheme = "hud-material://";

        private readonly C3Assets.C3AssetSet sections;
        private readonly Dictionary<string, string> texturePaths;
        private readonly Dictionary<string, C3UiAssetDefinition> assets;

        private readonly C3Runtime.C3Process process;

        private C3UiAssetCatalog(
            C3Runtime.C3Process process,
            C3Assets.C3AssetSet sections,
            Dictionary<string, string> texturePaths,
            Dictionary<string, C3UiAssetDefinition> assets)
        {
            this.process = process;
            this.sections = sections;
            this.texturePaths = texturePaths;
            this.assets = assets;
        }

        internal C3AssetSet AssetSet => sections;
        internal C3Runtime.C3AddonSet Addons => sections.Addons;
        internal IReadOnlyList<C3HotkeyDefinition> Hotkeys => sections.Hotkeys;
        // The base HUD reserves the swatches after 14 for white and a dark border.
        internal bool HasExtendedKeyColors => assets.ContainsKey("icons.keycolor.17");

        public static C3UiAssetCatalog Load(C3Process process, string gameRoot, C3AddonSet? addons = null) =>
            Load(process, C3AssetSet.ForActiveContent(process, gameRoot, addons ?? C3AddonSet.Empty));

        internal static C3UiAssetCatalog Load(C3Process process, C3AssetSet sections)
        {
            C3HudRow catalog = sections.Of("interface").Hud;
            Dictionary<string, string> textures = new(
                StringComparer.OrdinalIgnoreCase);
            foreach (C3UiTextureRow texture in catalog.Textures)
            {
                if (!string.IsNullOrWhiteSpace(texture.LibTextureName) &&
                    texture.Image.IsValid)
                {
                    string? imagePath = texture.Image.Path.Value;
                    if (!string.IsNullOrWhiteSpace(imagePath))
                    {
                        textures[texture.LibTextureName] = imagePath;
                    }
                }
            }

            Dictionary<string, C3UiAssetDefinition> definitions = new(
                StringComparer.OrdinalIgnoreCase);
            foreach (C3UiMaterialRow material in catalog.Materials)
            {
                C3UiTextureCoordinatesRow coordinates = material.Coordinates;
                if (string.IsNullOrWhiteSpace(material.Name) ||
                    string.IsNullOrWhiteSpace(material.TextureName) ||
                    coordinates.Width <= 0 ||
                    coordinates.Height <= 0)
                {
                    continue;
                }

                definitions[material.Name] = new C3UiAssetDefinition(
                    material.TextureName,
                    new C3UiImageCoordinates(
                        coordinates.ImageWidth,
                        coordinates.ImageHeight,
                        coordinates.X,
                        coordinates.Y,
                        coordinates.Width,
                        coordinates.Height));
            }

            return new C3UiAssetCatalog(process, sections, textures, definitions);
        }

        public bool HasAssetChanges() => sections.HasAssetChanges(process);

        public string ResolveTexturePath(string serializedPath) =>
            sections.File(serializedPath);

        // The icon of a research and of an object is the HUD material the
        // original's routine picks, which the gameplay data carries
        // (C3InterfaceData); one the HUD lacks shows the original's blank.
        public string ResolveResearchIcon(string sid)
        {
            string icon = Icons()?.ResearchIcons.TryGetValue(sid, out string? named) == true
                ? MaterialScheme + named : string.Empty;
            return TryResolve(icon, out _, out _) ? icon : MaterialScheme + "noname";
        }

        public string ResolveObjectIcon(string objectSid, bool isBuilding)
        {
            string icon = ObjectIcon(objectSid);
            // A mod's clone of a unit (Egypt's musketeer) brings no icon: it
            // shows the icon of the actor it draws, as the mod's own HUD script
            // maps it.
            if (icon.Length == 0 && Actor(objectSid) is { } actor &&
                !actor.Equals(objectSid, StringComparison.OrdinalIgnoreCase))
                icon = ObjectIcon(actor);
            return icon.Length > 0 ? icon : MaterialScheme + "icons.unit.empty";
        }

        private string ObjectIcon(string objectSid)
        {
            string icon = Icons()?.ObjectIcons.TryGetValue(objectSid, out string? named) == true
                ? MaterialScheme + named : string.Empty;
            return TryResolve(icon, out _, out _) ? icon : string.Empty;
        }

        private C3World.C3InterfaceData? icons;

        private C3World.C3InterfaceData? Icons()
        {
            try { icons ??= C3World.C3InterfaceData.Ready(sections.GameRoot, sections.Addons); }
            catch (Exception exception) when (exception is C3World.C3GameplayDataException or System.IO.InvalidDataException or System.IO.IOException)
            {
                icons = null;
            }
            return icons;
        }

        private Dictionary<string, string>? actors;

        // An object's actor by its name: the model it draws.
        private string? Actor(string objectSid)
        {
            if (actors == null)
            {
                actors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (C3Objects.C3ObjectRow row in sections.Data.Objects ?? Array.Empty<C3Objects.C3ObjectRow>())
                    if (!string.IsNullOrEmpty(row.Actor.LODActorName)) byKey.TryAdd(row.Key, row.Actor.LODActorName);
                foreach (C3Objects.C3ObjectNameRow name in sections.Data.ObjectNames ?? Array.Empty<C3Objects.C3ObjectNameRow>())
                    if (byKey.TryGetValue(name.Key, out string? drawn)) actors.TryAdd(name.Name, drawn);
            }
            return actors.TryGetValue(objectSid, out string? actor) ? actor : null;
        }

        public bool TryResolve(
            string logicalId,
            [NotNullWhen(true)] out string? texturePath,
            out C3UiImageCoordinates coordinates)
        {
            texturePath = null;
            coordinates = default;
            if (string.IsNullOrWhiteSpace(logicalId) ||
                !logicalId.StartsWith(MaterialScheme, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string name = logicalId[MaterialScheme.Length..];
            if (!assets.TryGetValue(name, out C3UiAssetDefinition definition) ||
                !texturePaths.TryGetValue(definition.TextureName, out texturePath))
            {
                return false;
            }

            coordinates = definition.Coordinates;
            return true;
        }

        private readonly struct C3UiAssetDefinition
        {
            public C3UiAssetDefinition(
                string textureName,
                C3UiImageCoordinates coordinates)
            {
                TextureName = textureName;
                Coordinates = coordinates;
            }

            public string TextureName { get; }

            public C3UiImageCoordinates Coordinates { get; }
        }
    }

    public readonly struct C3UiImageCoordinates
    {
        public C3UiImageCoordinates(
            float imageWidth,
            float imageHeight,
            float x,
            float y,
            float width,
            float height)
        {
            ImageWidth = imageWidth;
            ImageHeight = imageHeight;
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        public float ImageWidth { get; }

        public float ImageHeight { get; }

        public float X { get; }

        public float Y { get; }

        public float Width { get; }

        public float Height { get; }

        public RectInt Resolve(int sourceWidth, int sourceHeight)
        {
            float declaredWidth = ImageWidth > 0f ? ImageWidth : sourceWidth;
            float declaredHeight = ImageHeight > 0f ? ImageHeight : sourceHeight;
            float scaleX = sourceWidth / declaredWidth;
            float scaleY = sourceHeight / declaredHeight;
            float width = ParseCoordinate(Width, declaredWidth);
            float height = ParseCoordinate(Height, declaredHeight);
            float x = ParseCoordinate(X, declaredWidth);
            float y = ParseCoordinate(Y, declaredHeight);
            float resolvedY;
            if (Mathf.Approximately(declaredHeight, sourceHeight) &&
                y + height <= declaredHeight)
            {
                resolvedY = y * scaleY;
            }
            else if (Mathf.Approximately(declaredHeight, sourceHeight) &&
                     Mathf.Approximately(y, declaredHeight))
            {
                resolvedY = (y - height) * scaleY;
            }
            else
            {
                resolvedY = (declaredHeight - y - height) * scaleY;
            }

            int resolvedX = Mathf.RoundToInt(Mathf.Max(0f, x * scaleX));
            int resolvedTop = Mathf.RoundToInt(Mathf.Max(0f, resolvedY));
            if (resolvedX >= sourceWidth || resolvedTop >= sourceHeight)
            {
                throw new ArgumentException("HUD material starts outside its atlas");
            }

            int resolvedWidth = Mathf.Min(
                Mathf.Max(1, Mathf.RoundToInt(Mathf.Max(1f, width * scaleX))),
                sourceWidth - resolvedX);
            int resolvedHeight = Mathf.Min(
                Mathf.Max(1, Mathf.RoundToInt(Mathf.Max(1f, height * scaleY))),
                sourceHeight - resolvedTop);
            return new RectInt(
                resolvedX,
                resolvedTop,
                resolvedWidth,
                resolvedHeight);
        }

        private static float ParseCoordinate(float value, float declaredSize)
        {
            if (value > declaredSize && float.IsFinite(declaredSize) &&
                declaredSize > 0f)
            {
                float scaled = value / declaredSize;
                if (Mathf.Approximately(Mathf.Round(scaled), scaled))
                {
                    return scaled;
                }
            }

            return value;
        }
    }
}
