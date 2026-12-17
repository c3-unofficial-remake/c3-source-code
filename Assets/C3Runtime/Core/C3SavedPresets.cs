// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;

namespace C3Runtime
{
    // Which panel a saved preset belongs to: the map's settings or the
    // match's rules.
    public enum C3PresetKind
    {
        Map,
        Match
    }

    // A saved preset: its panel, the name the player gave it, and its
    // settings as the panel encodes them.
    public readonly struct C3SavedPreset
    {
        public C3SavedPreset(C3PresetKind kind, string name, string payload)
        {
            Kind = kind;
            Name = name;
            Payload = payload;
        }

        public C3PresetKind Kind { get; }
        public string Name { get; }
        public string Payload { get; }
    }

    // The player's saved presets, wherever their storage keeps them
    // (IC3PresetStorage): the panels list them by name.
    public sealed class C3SavedPresets
    {
        private readonly IC3PresetStorage storage;

        internal C3SavedPresets(IC3PresetStorage storage) => this.storage = storage;

        // The kind's presets in name order.
        public IReadOnlyList<C3SavedPreset> List(C3PresetKind kind) =>
            storage.List(kind).OrderBy(preset => preset.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        public C3SavedPreset? Find(C3PresetKind kind, string name) => storage.Find(kind, name);

        // Saves the preset under its name, over one of that name.
        public void Save(C3SavedPreset preset) => storage.Save(preset);

        public void Delete(C3PresetKind kind, string name) => storage.Delete(kind, name);
    }
}
