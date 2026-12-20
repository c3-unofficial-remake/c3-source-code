// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace C3Runtime
{
    internal sealed class C3MemorySettingsStorage : IC3SettingsStorage
    {
        private readonly Dictionary<string, string> values = new();
        public string? Read(string key) => values.TryGetValue(key, out string value) ? value : null;
        public void Write(string key, string value) => values[key] = value;
    }

    // -c3-settings-file: the display and graphics settings come from the
    // file, and nothing the player changes is saved, there or in the
    // settings file.
    internal sealed class C3FileSettingsStorage : IC3SettingsStorage
    {
        private readonly string path;
        private readonly C3MemorySettingsStorage changes = new();

        public C3FileSettingsStorage(string path) => this.path = path;

        public string? Read(string key)
        {
            if (changes.Read(key) is { } changed) return changed;
            if (key != C3SettingsKeys.Settings) return null;
            try
            {
                return File.ReadAllText(path);
            }
            catch (System.Exception exception) when (exception is IOException or System.UnauthorizedAccessException)
            {
                Debug.LogError($"C3 settings: {path} could not be read: {exception.Message}");
                return null;
            }
        }

        public void Write(string key, string value) => changes.Write(key, value);

        // The file as it is, whatever was written since; null unreadable.
        public string? Original()
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (System.Exception exception) when (exception is IOException or System.UnauthorizedAccessException)
            {
                Debug.LogError($"C3 settings: {path} could not be read: {exception.Message}");
                return null;
            }
        }
    }
}
