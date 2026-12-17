// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Runtime
{
    // A rendering effect the original does not have, and its toggle in the
    // Graphics settings' Visual enhancements section. It is a
    // per-player look: it never changes what the server sends.
    public sealed class C3Enhancement
    {
        private readonly bool? low;
        private readonly bool? medium;
        private readonly bool? high;

        // Name the arguments: four flags in a row read alike.
        public C3Enhancement(string key, bool @default, bool low, bool medium, bool high, bool requiresRestart = false)
            : this(key, @default, requiresRestart)
        {
            this.low = low;
            this.medium = medium;
            this.high = high;
        }

        // One the quality presets leave as the player set it.
        public C3Enhancement(string key, bool @default, bool requiresRestart = false)
        {
            Key = key;
            Default = @default;
            RequiresRestart = requiresRestart;
        }

        // Its id in the settings and the row's name; no ';' or '='.
        public string Key { get; }

        // Its value while no choice is saved for it, as in settings saved
        // before it existed.
        public bool Default { get; }

        // A change asks to restart the game, as a new graphics API does.
        public bool RequiresRestart { get; }

        public string Title => "@ui.settings.enhancement." + Key + ".title";

        public string Description => "@ui.settings.enhancement." + Key + ".description";

        public bool SetByPresets => low.HasValue;

        public bool For(C3GraphicsPreset preset) => (preset switch
        {
            C3GraphicsPreset.Low => low,
            C3GraphicsPreset.Medium => medium,
            C3GraphicsPreset.High => high,
            _ => throw new ArgumentOutOfRangeException(nameof(preset))
        }) ?? throw new InvalidOperationException($"No preset sets the {Key} enhancement.");
    }

    public static class C3Enhancements
    {
        // The land and sea carried on past the map's edge (C3EdgeWorld).
        // Off, the map ends in a plain square.
        public static readonly C3Enhancement EdgeWorld = new("edge_world", @default: true);

        // Unseen land under drifting clouds (C3Tone.shader); off, the
        // original's black.
        public static readonly C3Enhancement FogClouds = new("fog_clouds", @default: true);

        // Map trees, grass and bushes sway in the map's wind, and cannonballs
        // shake the trees they pass (C3TreeSway.hlsl, C3TreeShakes). Low
        // keeps the original's still vegetation.
        public static readonly C3Enhancement TreeSway =
            new("tree_sway", @default: true, low: false, medium: true, high: true);

        // A soft shadow under every unit where it meets the ground
        // (C3ContactShadowSystem). Cheap enough for Medium; Low keeps the
        // original's look.
        public static readonly C3Enhancement ContactShadows =
            new("contact_shadows", @default: false, low: false, medium: true, high: true);

        // Musket and cannon shots briefly light the ground and troops around
        // them. Low leaves it off for the weakest GPUs.
        public static readonly C3Enhancement ShotLight =
            new("shot_light", @default: false, low: false, medium: true, high: true);

        public static readonly C3Enhancement Precipitation =
            new("precipitation", @default: true, low: false, medium: true, high: true);

        // Foam trails behind moving ships and splashes where shots hit the
        // water (C3WakeFoam, C3WaterSplashes). Cheap enough for every preset but the lowest.
        public static readonly C3Enhancement Wakes =
            new("wakes", @default: true, low: false, medium: true, high: true);

        // A storm's strikes flash the scene and draw their bolts (C3Lightning).
        // No preset sets it: a player who turned it off for flashing light
        // keeps it off whatever preset they pick.
        public static readonly C3Enhancement LightningFlashes = new("lightning_flashes", @default: true);

        // Every enhancement, in the order the section lists them.
        public static readonly IReadOnlyList<C3Enhancement> All =
            new[] { EdgeWorld, FogClouds, ContactShadows, TreeSway, ShotLight, Precipitation, LightningFlashes, Wakes };
    }
}
