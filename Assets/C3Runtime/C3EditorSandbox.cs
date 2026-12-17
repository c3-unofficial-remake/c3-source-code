// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace C3Runtime
{
    // A test run keeps its process options in the editor session
    // (C3TestSettingsSandbox), so the process a Play Mode reload builds
    // inside the run reads and writes the run's settings, never the
    // developer's. SessionState survives Play Mode domain reloads but never
    // leaves this editor process.
    [Serializable]
    internal sealed class C3EditorSandbox
    {
        internal const string Key = "C3.Process.Sandbox";

        public string[] SettingKeys = Array.Empty<string>();
        public string[] SettingValues = Array.Empty<string>();
        public string[] PreferenceKeys = Array.Empty<string>();
        public string[] PreferenceValues = Array.Empty<string>();
        public string Defaults = string.Empty;
        public float DisplayScale;
        // The test's own user data folders (C3UserData).
        public string UserDataRoot = string.Empty;
        public string UserDataCache = string.Empty;
        // The bot types an edit-mode root offers (C3ProcessOptions.OfferedBots):
        // ids, names and localization keys ("" for none). Play Mode's fresh
        // domain offers the installed addons'.
        public bool OffersBots;
        public string[] BotIds = Array.Empty<string>();
        public string[] BotNames = Array.Empty<string>();
        public string[] BotKeys = Array.Empty<string>();

        internal static C3EditorSandbox? Read()
        {
            string json = SessionState.GetString(Key, string.Empty);
            return json.Length == 0 ? null : JsonUtility.FromJson<C3EditorSandbox>(json);
        }

        internal void Write() => SessionState.SetString(Key, JsonUtility.ToJson(this));

        internal static void Erase() => SessionState.EraseString(Key);

        internal Dictionary<string, string> Preferences() =>
            PreferenceKeys.Zip(PreferenceValues, (key, value) => (key, value)).ToDictionary(pair => pair.key, pair => pair.value);

        internal C3ProcessOptions Options() => new()
        {
            SettingsStorage = new Storage(),
            SettingsDefaults = JsonUtility.FromJson<C3SettingsValues>(Defaults),
            DisplayScale = DisplayScale,
            UserData = UserDataRoot.Length == 0 ? null : new C3UserData(UserDataRoot, UserDataCache),
            EditorPreferences = Preferences(),
            OfferedBots = OffersBots && !Application.isPlaying
                ? BotIds.Select((id, index) => new C3World.C3BotType(id, BotNames[index],
                    BotKeys[index].Length == 0 ? null : BotKeys[index])).ToArray()
                : null
        };

        // Each write goes to the session at once: a domain reload may follow.
        internal sealed class Storage : IC3SettingsStorage
        {
            public string? Read(string key)
            {
                C3EditorSandbox? sandbox = C3EditorSandbox.Read();
                if (sandbox == null) return null;
                int index = Array.IndexOf(sandbox.SettingKeys, key);
                return index < 0 ? null : sandbox.SettingValues[index];
            }

            public void Write(string key, string value)
            {
                C3EditorSandbox sandbox = C3EditorSandbox.Read() ?? new C3EditorSandbox();
                int index = Array.IndexOf(sandbox.SettingKeys, key);
                if (index >= 0) sandbox.SettingValues[index] = value;
                else
                {
                    sandbox.SettingKeys = sandbox.SettingKeys.Append(key).ToArray();
                    sandbox.SettingValues = sandbox.SettingValues.Append(value).ToArray();
                }
                sandbox.Write();
            }
        }
    }
}
#endif
