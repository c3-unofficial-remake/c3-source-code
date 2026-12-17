// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;

namespace C3Runtime
{
    // Where saved presets persist, a preset per kind and name. The game
    // keeps the player's in the user database; a server, a test and the
    // editor keep theirs in memory.
    internal interface IC3PresetStorage
    {
        IReadOnlyList<C3SavedPreset> List(C3PresetKind kind);
        C3SavedPreset? Find(C3PresetKind kind, string name);
        void Save(C3SavedPreset preset);
        void Delete(C3PresetKind kind, string name);
    }

    // Presets for the session alone. The editor's start from the player's
    // file, which it reads once and never writes.
    internal sealed class C3MemoryPresetStorage : IC3PresetStorage
    {
        private readonly List<C3SavedPreset> presets = new();

        internal C3MemoryPresetStorage(IEnumerable<C3SavedPreset>? seed = null)
        {
            if (seed != null) presets.AddRange(seed);
        }

        // The other storage's presets of every kind, as they are now.
        internal static C3MemoryPresetStorage SeededFrom(IC3PresetStorage storage) =>
            new(storage.List(C3PresetKind.Map).Concat(storage.List(C3PresetKind.Match)));

        public IReadOnlyList<C3SavedPreset> List(C3PresetKind kind) => presets.FindAll(preset => preset.Kind == kind);

        public C3SavedPreset? Find(C3PresetKind kind, string name)
        {
            int index = presets.FindIndex(preset => preset.Kind == kind && preset.Name == name);
            return index < 0 ? null : presets[index];
        }

        public void Save(C3SavedPreset preset)
        {
            Delete(preset.Kind, preset.Name);
            presets.Add(preset);
        }

        public void Delete(C3PresetKind kind, string name) =>
            presets.RemoveAll(preset => preset.Kind == kind && preset.Name == name);
    }
}
