// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;

namespace C3Runtime
{
    // The per-worktree editor preferences: EditorUserSettings, or a
    // dictionary a test hands its process.
    public sealed class C3EditorPreferences
    {
        private readonly IDictionary<string, string>? memory;

        public C3EditorPreferences(IDictionary<string, string>? memory = null) => this.memory = memory;

        public string? Get(string key) => memory == null
            ? EditorUserSettings.GetConfigValue(key)
            : memory.TryGetValue(key, out string value) ? value : null;

        public void Set(string key, string? value)
        {
            if (memory == null) EditorUserSettings.SetConfigValue(key, value);
            else if (value == null) memory.Remove(key);
            else memory[key] = value;
        }
    }
}
#endif
