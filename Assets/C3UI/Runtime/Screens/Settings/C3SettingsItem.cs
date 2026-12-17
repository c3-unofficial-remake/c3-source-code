// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.UIElements.Experimental;
using C3UI.Controls;
using C3UI.Localization;

namespace C3UI.Screens.Settings
{
    /// <summary>
    /// One settings item: label line with reset button, wrapping description
    /// on the left, the editor in the slot on the right.
    /// </summary>
    internal sealed class C3SettingsItem : C3Flex
    {
        private readonly VisualElement text;
        private readonly Label label;
        private readonly Label description;
        private string descriptionSource;
        private readonly C3IconButton resetButton;
        private readonly VisualElement editor;
        private readonly Func<bool> showReset;
        private readonly C3UiText uiText;

        public C3SettingsItem(C3UiText uiText, string id, string label, string description, VisualElement editor, Action reset, Func<bool> showReset)
        {
            this.uiText = uiText;
            name = id + "-item";
            AddToClassList("c3-settings-item");
            Direction = C3FlexDirection.Row;
            Align = C3FlexAlign.Center;
            Justify = C3FlexJustify.SpaceBetween;
            Gap = C3Space.Gap;
            Padding = new C3Insets(C3Space.Hairline);
            style.minHeight = 44;
            (Resources.Load<VisualTreeAsset>("C3SettingsItem")
                ?? throw new InvalidOperationException("C3SettingsItem.uxml is missing.")).CloneTree(this);
            text = this.Q("text");
            this.label = this.Q<Label>("label");
            this.description = this.Q<Label>("description");
            descriptionSource = description;
            C3UiText.Apply(this.label, label, uiText);
            C3UiText.Apply(this.description, description, uiText);
            resetButton = new C3IconButton("refresh") { name = "reset" };
            resetButton.AddToClassList("c3-settings-item-reset");
            this.Q("title-line").Add(resetButton);
            resetButton.clicked += () =>
            {
                if (editor.enabledInHierarchy) reset();
            };
            this.editor = editor;
            this.showReset = showReset;
            editor.name = id;
            this.Q("slot").Add(editor);
            UpdateReset();
        }

        // The current locale's text; the source is an "@key".
        public string SearchText => label.text + " " + uiText.Translate(descriptionSource);

        // Tooltips have no C3UiText binding; the modal calls this on a locale change.
        public void Localize()
        {
            resetButton.tooltip = uiText.Key("ui.settings.reset", "Reset setting");
            editor.tooltip = label.text + ": " + uiText.Translate(descriptionSource);
        }

        public void SetEditorEnabled(bool enabled) => editor.SetEnabled(enabled);

        public void SetDescription(string source)
        {
            descriptionSource = source;
            C3UiText.Apply(description, source, uiText);
            Localize();
        }

        // A row that does not apply to the current draft stays hidden, even in search results.
        public Func<bool> Available { get; set; } = () => true;

        public Label AddNote(string source)
        {
            var note = new Label();
            C3UiText.Apply(note, source, uiText);
            note.AddToClassList("c3-settings-item-description");
            text.Add(note);
            return note;
        }

        // A note set apart as a notice: why the row is not as usual.
        public Label AddNotice(string source)
        {
            Label notice = AddNote(source);
            notice.AddToClassList("c3-settings-item-notice");
            return notice;
        }

        public void UpdateReset()
        {
            resetButton.style.display = showReset() ? DisplayStyle.Flex : DisplayStyle.None;
            resetButton.SetEnabled(editor.enabledInHierarchy);
        }
    }
}
