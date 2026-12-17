// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Settings
{
    // The Achievements window: every achievement of the text stage's list
    // with its description, and whether the profile unlocked it and when,
    // or how far its counter stands.
    public sealed class C3AchievementsModal
    {
        private readonly C3Modal modal;

        internal C3AchievementsModal(C3UiText text, IReadOnlyList<C3AchievementDefinition> catalog,
            IReadOnlyDictionary<string, C3AchievementRecord> records)
        {
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3Achievements")
                ?? throw new InvalidOperationException("C3Achievements.uxml is missing.");
            var holder = new VisualElement();
            template.CloneTree(holder);
            modal = holder.Q<C3Modal>("achievements");
            modal.RemoveFromHierarchy();
            modal.styleSheets.Add(Resources.LoadAll<StyleSheet>("C3Settings").SingleOrDefault(sheet => sheet.name == "C3Settings")
                ?? throw new InvalidOperationException("C3Settings.uss is missing."));
            modal.Closed += () => Closed?.Invoke();

            var table = modal.Q<C3Table>("achievements-table");
            table.SetColumns(new C3TableColumn("@ui.achievements.title", 0));
            // The window's title names the list already.
            table.ShowHeader = false;
            C3ScrollView scroll = table.Scroll;
            scroll.AddToClassList("c3-settings-scroll");
            scroll.verticalScrollerVisibility = ScrollerVisibility.AlwaysVisible;
            C3SelectableList rows = table.Rows;
            rows.name = "achievements-items";
            rows.Gap = C3Space.Gap;
            rows.Padding = new C3Insets(C3Space.Inset);

            int unlocked = 0;
            foreach (C3AchievementDefinition definition in catalog)
            {
                records.TryGetValue(definition.Id, out C3AchievementRecord record);
                if (record.Unlocked) unlocked++;
                var state = new Label(State(text, definition, record));
                var item = new C3SettingsItem(text, definition.Id, "@" + definition.NameKey, "@" + definition.DescriptionKey,
                    state, () => { }, () => false);
                rows.Add(item);
                item.Localize();
            }

            modal.Q<Label>("achievements-summary").text = text.Key("ui.achievements.summary", "%count% of %total% unlocked")
                .Replace("%count%", unlocked.ToString(CultureInfo.InvariantCulture))
                .Replace("%total%", catalog.Count.ToString(CultureInfo.InvariantCulture));
        }

        public event Action? Closed;
        public void Show(C3ControlsRoot host) => modal.Show(host);
        // Off the screen: closed, or cleared away with its screen.
        public bool Shown => modal.panel != null;
        public void Close() => modal.Close();
        internal C3Modal Modal => modal;

        // When it was unlocked, in the player's local date written as Load
        // Game writes its days; else how far a counter stands, or that it is
        // locked.
        internal static string State(C3UiText text, C3AchievementDefinition definition, C3AchievementRecord record)
        {
            if (record.UnlockedUtc is { } time)
                return text.Key("ui.achievements.unlocked_on", "Unlocked %date%")
                    .Replace("%date%", time.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.InvariantCulture));
            if (definition.Target > 1)
                return $"{Math.Min(record.Progress, definition.Target)}/{definition.Target}";
            return text.Key("ui.achievements.locked", "Locked");
        }
    }
}
