// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3World;
using UnityEngine;

namespace C3UI.Localization
{
    // Match speed texts: the setting's label is the original's (tools.txt
    // CFG.PROFILE.GAMESPEED), each preset's the gameplay data's.
    public static class C3MatchSpeedText
    {
        public const string SettingSource = "@CFG.PROFILE.GAMESPEED";

        public static string Setting(C3UiText text) => text.Translate(SettingSource);

        // "Game speed: value": a preset by its label, any other factor (a
        // dedicated server's, /speed's) as a number.
        public static string Describe(C3UiText text, float speed, C3MatchPresets presets)
        {
            int nearest = presets.NearestSpeed(speed);
            string value = nearest >= 0 && Mathf.Approximately(presets.Speeds.Rows[nearest].Speed, speed)
                ? text.Translate(presets.Speeds.Rows[nearest].Label)
                : FormattableString.Invariant($"{speed:0.##}×");
            return $"{Setting(text)}: {value}";
        }
    }
}
