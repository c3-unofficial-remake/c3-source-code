// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using C3Assets;
using C3UI.Screens.UnitControl;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace C3UI.Assets
{
    // Names follow the original's scripts; rectangles and sizes belong to
    // gui/minimap.cfg, including the smaller ptborder UV.
    internal sealed class C3InterfaceAssetCatalog
    {
        [C3Runtime.C3ProcessShared("immutable interface assets for each asset set")]
        private static readonly ConditionalWeakTable<C3AssetSet, C3InterfaceAssetCatalog> cache = new();
        private readonly C3Assets.C3AssetSet sections;
        public string TexturePath { get; }
        public C3MinimapSpriteSet Markers { get; }
        public Vector2Int ImageSize { get; }
        public Vector2 WidgetSize { get; }
        public float ProgressSeconds { get; }
        internal C3Runtime.C3AddonSet Addons => sections.Addons;
        public bool HasAssetChanges(C3Runtime.C3Process process) => HasAssetChanges(process, process.ActiveAddons);

        // addons: the set the caller shows, a match's own or the menu's.
        public bool HasAssetChanges(C3Runtime.C3Process process, C3Runtime.C3AddonSet addons) =>
            sections.HasAssetChanges(process) || sections.Addons.Key != addons.Key;

        internal C3InterfaceAssetCatalog(C3Assets.C3AssetSet sections)
        {
            this.sections = sections;
            C3MinimapRow document = sections.Of("interface").Minimap;
            if (!document.Texture.IsValid) throw new InvalidDataException("Minimap texture is empty.");
            TexturePath = sections.File(document.Texture);
            if (document.ImageWidth <= 0 || document.ImageHeight <= 0)
                throw new InvalidDataException("Invalid minimap image size.");
            ImageSize = new Vector2Int(document.ImageWidth, document.ImageHeight);
            if (!(document.Width > 0) || !(document.Height > 0) || !float.IsFinite(document.Width) || !float.IsFinite(document.Height))
                throw new InvalidDataException("Invalid minimap size.");
            WidgetSize = new Vector2(document.Width, document.Height);
            float progressInterval = sections.Of("interface").MenuProgressInterval;
            if (!float.IsFinite(progressInterval) || progressInterval <= 0)
                throw new InvalidDataException("Invalid menu ProgressInterval.");
            ProgressSeconds = progressInterval / 1000f;
            var named = new Dictionary<string, C3MinimapSprite>(StringComparer.Ordinal);
            foreach (C3MinimapSpriteRow sprite in document.Sprites)
            {
                if (string.IsNullOrWhiteSpace(sprite.Name) ||
                    !float.IsFinite(sprite.Width) || sprite.Width <= 0 ||
                    !float.IsFinite(sprite.Height) || sprite.Height <= 0 ||
                    !float.IsFinite(sprite.Left) || !float.IsFinite(sprite.Top) ||
                    !float.IsFinite(sprite.Right) || !float.IsFinite(sprite.Bottom) ||
                    sprite.Left < 0 || sprite.Top < 0 || sprite.Right > 1 || sprite.Bottom > 1 ||
                    sprite.Right <= sprite.Left || sprite.Bottom <= sprite.Top ||
                    !named.TryAdd(sprite.Name, new C3MinimapSprite(new Rect(sprite.Left, 1 - sprite.Bottom,
                        sprite.Right - sprite.Left, sprite.Bottom - sprite.Top), new Vector2(sprite.Width, sprite.Height))))
                    throw new InvalidDataException($"Invalid or duplicate minimap sprite '{sprite.Name}'.");
            }
            C3MinimapSprite Required(string name) => named.TryGetValue(name, out var sprite) ? sprite :
                throw new InvalidDataException($"Missing minimap sprite '{name}'.");
            C3MinimapSpriteSet markers = new();
            // Base minimap.cfg defines 14 player colour sprites; mods may define more.
            for (int color = 0; color < 14; color++)
            {
                markers.Units.Add(Required("pl2x2." + color));
                markers.Buildings.Add(Required("pl3x3." + color));
            }
            for (int color = 14; named.TryGetValue("pl2x2." + color, out var unit) &&
                named.TryGetValue("pl3x3." + color, out var building); color++)
            {
                markers.Units.Add(unit);
                markers.Buildings.Add(building);
            }
            markers.SelectedUnit = Required("pl2x2.sel");
            markers.SelectedBuilding = Required("pl3x3.sel");
            markers.Alarm = Required("lens.0");
            markers.Deposit = Required("cross1x1");
            markers.PeaceBorder = Required("ptborder");
            Markers = markers;
        }

        // addons: a match's own; the menu's when none. A match never reads
        // the menu's, whose addons may differ from its own.
        public static C3InterfaceAssetCatalog Load(C3Runtime.C3Process process, string gameRoot,
            C3Runtime.C3AddonSet? addons = null)
        {
            // Each process's active override and content roots make a set of their own.
            addons ??= process.LoadActiveAddons();
            return From(C3AssetSet.ForActiveContent(process, gameRoot, addons));
        }

        internal static C3InterfaceAssetCatalog From(C3AssetSet sections) =>
            cache.GetValue(sections, assets => new C3InterfaceAssetCatalog(assets));

    }

    // The minimap's atlas and the sprites its markers are drawn with.
    [C3Lua.C3LuaRecord(Columns = true)]
    internal struct C3MinimapRow
    {
        public int ImageWidth;
        public int ImageHeight;
        public float Width;
        public float Height;
        public C3AssetPath Texture;
        public C3MinimapSpriteRow[] Sprites;
    }

    [C3Lua.C3LuaRecord(Columns = true)]
    internal struct C3MinimapSpriteRow
    {
        public string Name;
        public float Width;
        public float Height;
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
    }

    internal struct C3MinimapSpriteSet
    {
        public FixedList4096Bytes<C3MinimapSprite> Units;
        public FixedList4096Bytes<C3MinimapSprite> Buildings;
        public C3MinimapSprite SelectedUnit, SelectedBuilding, Alarm, Deposit, PeaceBorder;

        public C3MinimapSprite Of(in C3MinimapObject entry)
        {
            if (entry.Selected) return entry.Building ? SelectedBuilding : SelectedUnit;
            if (entry.Color >= 0 && entry.Color < Units.Length)
                return entry.Building ? Buildings[entry.Color] : Units[entry.Color];
            return entry.Building ? SelectedBuilding : SelectedUnit;
        }
    }

    internal readonly struct C3MinimapSprite
    {
        public C3MinimapSprite(Rect uv, Vector2 size) { Uv = uv; Size = size; }
        public Rect Uv { get; }
        public Vector2 Size { get; }
    }

}
