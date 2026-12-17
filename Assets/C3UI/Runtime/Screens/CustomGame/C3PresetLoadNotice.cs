// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    internal sealed class C3PresetLoadNotice : Label
    {
        public C3PresetLoadNotice()
        {
            name = "preset-load-error";
            enableRichText = false;
            AddToClassList("c3-preset-load-error");
            styleSheets.Add(Resources.Load<StyleSheet>("C3CustomGameScreen"));
            style.display = DisplayStyle.None;
        }

        internal static void ReplaceChoices(VisualElement columns, C3UiText ui, C3MatchSettingsPanel settings)
        {
            var notice = new C3PresetLoadNotice();
            var body = new VisualElement();
            body.style.flexGrow = 1;
            body.Add(notice);
            columns.Add(body);
            void Refresh()
            {
                C3PresetLoadException? failure = settings.PresetFailure;
                foreach (VisualElement column in columns.Children())
                    if (column != body) column.style.display = failure == null ? StyleKeyword.Null : DisplayStyle.None;
                body.style.display = failure == null ? DisplayStyle.None : DisplayStyle.Flex;
                notice.Show(ui, failure);
            }
            settings.PresetFailureChanged += Refresh;
            Refresh();
        }

        public void Show(C3UiText ui, C3PresetLoadException? failure)
        {
            text = failure == null ? string.Empty : Message(ui, failure);
            tooltip = failure?.Reason;
            style.display = failure == null ? DisplayStyle.None : DisplayStyle.Flex;
        }

        internal static string Message(C3UiText ui, C3PresetLoadException failure)
        {
            string reason = failure.Reason.Split(new[] { '\r', '\n' }, 2, StringSplitOptions.None)[0];
            if (failure.Addons.Length == 0)
                return string.Format(ui.Key("ui.presets.load_failed", "Game settings could not be loaded.\n\n{0}"), reason);
            return string.Format(ui.Key("ui.presets.addon_failed",
                "Game settings could not be loaded with {0}.\n\n{1}\n\nIn Addons, turn off the faulty addon or choose a working version."),
                failure.Addons, reason);
        }
    }
}
