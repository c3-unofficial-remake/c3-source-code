// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Menu;
using C3World;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    // The select of one panel's saved presets (C3SavedPresets) in its
    // header: From last game first, the player's presets by name, each with
    // a delete button, then Save. Picking one applies it to the panel, or
    // says on paper that it cannot be applied now; Save asks for a name on
    // paper, and whether to overwrite a preset of that name. Only whoever
    // may change the settings applies one; anyone may save.
    internal sealed class C3PresetSelect : IDisposable
    {
        internal const string LastGameChoice = "last-game";
        internal const string SaveChoice = "save";
        internal const string NoneChoice = "none";
        internal const string PresetPrefix = "preset:";

        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly C3PresetKind kind;
        private readonly C3MatchSettingsPanel settings;
        private readonly VisualElement owner;
        private readonly Func<IReadOnlyDictionary<string, string>> lastGame;
        private readonly C3Tooltip tooltip = new();
        private C3ConfirmDialog? dialog;
        // The preset last applied or saved: the Save paper's name, and what
        // the select shows while the settings still hold it.
        private (string Choice, string Payload)? picked;

        // lastGame: the last game's settings as a preset of this kind holds them.
        public C3PresetSelect(C3Process process, C3UiText text, C3PresetKind kind, C3MatchSettingsPanel settings,
            C3SkinHeader header, Func<IReadOnlyDictionary<string, string>> lastGame)
        {
            this.process = process;
            this.text = text;
            this.kind = kind;
            this.settings = settings;
            this.lastGame = lastGame;
            owner = header;
            Select = new C3Select(string.Empty, new List<string>())
            {
                name = kind == C3PresetKind.Map ? "map-preset" : "rules-preset",
                ChoiceAction = choice => choice.StartsWith(PresetPrefix, StringComparison.Ordinal)
                    ? ("cancelalliance", text.Key("ui.presets.delete", "Delete"), () => ConfirmDelete(choice[PresetPrefix.Length..]))
                    : null
            };
            Select.AddToClassList("c3-preset-select");
            header.Add(Select);
            tooltip.Bind(Select, () => C3TooltipContent.Text(text.Key("ui.presets.hint", "Saved presets of these settings")));
            Select.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != Select) return;
                Select.SetValueWithoutNotify(evt.previousValue);
                Pick(evt.newValue);
            });
            settings.Changed += Refresh;
            Refresh();
        }

        public C3Select Select { get; }

        // Whoever may change the settings: the host, Custom Game's player.
        public bool CanApply
        {
            get => canApply;
            set
            {
                canApply = value;
                Refresh();
            }
        }

        // Whether picking a preset applies it now.
        private bool Applies => canApply && settings.TakesPresets;

        private bool canApply = true;

        // A choice as the player picks it from the list.
        internal void Pick(string choice)
        {
            if (choice == SaveChoice)
            {
                OpenSave();
                return;
            }
            if (!Applies) return;
            try
            {
                if (choice == LastGameChoice && kind == C3PresetKind.Map && settings.RequestLastGameMap()) return;
                IReadOnlyDictionary<string, string>? values = choice == LastGameChoice ? lastGame()
                    : process.Presets.Find(kind, choice[PresetPrefix.Length..]) is { } preset ? Decode(preset.Payload) : null;
                if (values == null || !settings.ApplyPreset(kind, values))
                {
                    ShowUnavailable();
                    return;
                }
            }
            catch (C3PresetLoadException failure)
            {
                ShowUnavailable(C3PresetLoadNotice.Message(text, failure));
                return;
            }
            picked = (choice, Current());
            Refresh();
        }

        // Saves the panel's settings under a name, over a preset of that name.
        internal void Save(string name)
        {
            process.Presets.Save(new C3SavedPreset(kind, name, Payload(settings.PresetValues(kind))));
            picked = (PresetPrefix + name, Current());
            Refresh();
        }

        internal void Delete(string name)
        {
            process.Presets.Delete(kind, name);
            if (picked?.Choice == PresetPrefix + name) picked = null;
            Refresh();
        }

        // The list as the presets stand, showing the one the settings hold.
        // A last game started from a saved preset unchanged, which is still
        // as it was then, is that preset: From last game is left out.
        public void Refresh()
        {
            if (settings.PresetFailure != null) return;
            IReadOnlyList<C3SavedPreset> presets = process.Presets.List(kind);
            string lastGamePayload = Shown(lastGame());
            string? startedFrom = C3LastGameSettings.Preset(process, kind);
            C3SavedPreset? startedPreset = startedFrom == null ? null : process.Presets.Find(kind, startedFrom);
            // A local fit can replace values a room's server still offers.
            // The named preset must match what was kept at the start.
            string savedPayload = startedPreset is { } original && kind == C3PresetKind.Map && settings.ServerFitsLastGameMap &&
                Decode(original.Payload) is { } named && C3LastGameSettings.Map(process) is { } saved
                    ? Shown(settings.SavedMapForComparison(saved, named)) : lastGamePayload;
            string? lastGamePreset = startedPreset is { } linked && Shown(linked) == savedPayload ? startedFrom : null;
            var choices = new List<string>();
            if (lastGamePreset == null) choices.Add(LastGameChoice);
            choices.AddRange(presets.Select(preset => PresetPrefix + preset.Name));
            choices.Add(SaveChoice);
            Select.choices = choices;
            var labels = new Dictionary<string, (string? Key, string Text)>
            {
                [LastGameChoice] = ("ui.presets.last_game", "From last game"),
                [SaveChoice] = ("ui.presets.save", "Save…"),
                [NoneChoice] = ("ui.presets.none", "Unsaved settings")
            };
            foreach (C3SavedPreset preset in presets) labels[PresetPrefix + preset.Name] = (null, preset.Name);
            Select.ChoiceLabels = labels;
            bool applies = Applies;
            Select.IsChoiceAvailable = choice => choice == SaveChoice || applies;
            string current = Current();
            string shown = picked is { } last && last.Payload == current && choices.Contains(last.Choice) ? last.Choice
                : lastGamePreset != null && savedPayload == current ? PresetPrefix + lastGamePreset
                : presets.Where(preset => Shown(preset) == current).Select(preset => PresetPrefix + preset.Name).FirstOrDefault()
                  ?? (lastGamePayload == current ? LastGameChoice : NoneChoice);
            Select.SetValueWithoutNotify(shown);
        }

        // The saved preset the panel holds unchanged, or null.
        public string? CurrentPreset => Select.value.StartsWith(PresetPrefix, StringComparison.Ordinal)
            ? Select.value[PresetPrefix.Length..]
            : null;

        // The panel's settings, compared as it shows them: what it does not
        // show (Custom Game's room-only rules) does not tell presets apart.
        private string Current() => Shown(settings.PresetValues(kind));

        private string Shown(IReadOnlyDictionary<string, string> values) => Payload(settings.ShownOf(kind, values));

        private string Shown(C3SavedPreset preset) =>
            Decode(preset.Payload) is { } values ? Shown(values) : preset.Payload;

        // One text for equal settings: the keys in order.
        internal static string Payload(IReadOnlyDictionary<string, string> values) =>
            JsonConvert.SerializeObject(new SortedDictionary<string, string>(
                values.ToDictionary(value => value.Key, value => value.Value), StringComparer.Ordinal));

        // A stored preset's values; null when they do not read as a preset.
        private static Dictionary<string, string>? Decode(string payload)
        {
            try
            {
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JProperty field in JObject.Parse(payload).Properties())
                {
                    if (field.Value.Type != JTokenType.String) return null;
                    values[field.Name] = field.Value.Value<string>()!;
                }
                return values;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private void OpenSave()
        {
            CloseDialog();
            string? name = picked?.Choice is { } choice && choice.StartsWith(PresetPrefix, StringComparison.Ordinal)
                ? choice[PresetPrefix.Length..]
                : null;
            var paper = new C3ConfirmDialog("@ui.presets.save_title", "@ui.presets.name", "@ui.presets.save_button", "@btn.cancel")
                { name = "save-preset", PrimaryControl = "preset-name" };
            var input = new C3Input { name = "preset-name", value = name ?? string.Empty };
            input.Q<TextField>().maxLength = MaximumName;
            input.style.width = 240;
            VisualElement buttons = paper.Q("buttons");
            buttons.parent.Insert(buttons.parent.IndexOf(buttons), input);
            void Named() => paper.ConfirmButton.SetEnabled(input.value.Trim().Length != 0);
            input.RegisterValueChangedCallback(_ => Named());
            input.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is not (UnityEngine.KeyCode.Return or UnityEngine.KeyCode.KeypadEnter) ||
                    !paper.ConfirmButton.enabledSelf) return;
                evt.StopPropagation();
                Confirm();
            }, TrickleDown.TrickleDown);
            Named();
            void Confirm()
            {
                string chosen = input.value.Trim();
                CloseDialog();
                if (process.Presets.Find(kind, chosen) == null) Save(chosen);
                else AskToOverwrite(chosen);
            }
            paper.Confirmed += Confirm;
            paper.Cancelled += CloseDialog;
            Open(paper);
            paper.schedule.Execute(() => input.Focus()).ExecuteLater(1);
        }

        private void AskToOverwrite(string name)
        {
            var paper = new C3ConfirmDialog("@ui.presets.save_title",
                text.Key("ui.presets.overwrite", "A preset named %name% exists. Overwrite it?").Replace("%name%", name),
                "@btn.approve.yes", "@btn.approve.no") { name = "overwrite-preset" };
            paper.Confirmed += () =>
            {
                CloseDialog();
                Save(name);
            };
            paper.Cancelled += CloseDialog;
            Open(paper);
        }

        private void ConfirmDelete(string name)
        {
            CloseDialog();
            var paper = new C3ConfirmDialog("@ui.presets.delete_title",
                text.Key("ui.presets.delete_message", "Delete the preset %name%?").Replace("%name%", name),
                "@ui.presets.delete", "@btn.cancel") { name = "delete-preset" };
            paper.Confirmed += () =>
            {
                CloseDialog();
                Delete(name);
            };
            paper.Cancelled += CloseDialog;
            Open(paper);
        }

        private void ShowUnavailable(string? message = null)
        {
            CloseDialog();
            var paper = new C3ConfirmDialog("@ui.presets.unavailable_title", message ?? "@ui.presets.unavailable", "@btn.close", string.Empty)
                { name = "preset-unavailable", PrimaryControl = "confirm" };
            if (message != null) paper.Q<Label>("message").enableRichText = false;
            paper.CancelButton.style.display = DisplayStyle.None;
            paper.Confirmed += CloseDialog;
            paper.Cancelled += CloseDialog;
            Open(paper);
        }

        private void Open(C3ConfirmDialog paper)
        {
            dialog = paper;
            paper.Open(owner);
        }

        private void CloseDialog()
        {
            dialog?.RemoveFromHierarchy();
            dialog = null;
        }

        public void Dispose()
        {
            settings.Changed -= Refresh;
            tooltip.Hide();
            CloseDialog();
            Select.RemoveFromHierarchy();
        }

        // A name fits one row of the list.
        private const int MaximumName = 48;
    }
}
