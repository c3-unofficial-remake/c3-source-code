// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    [UxmlElement]
    public partial class C3Input : VisualElement, INotifyValueChanged<string>
    {
        private readonly TextField field;
        private readonly Label caption;
        private readonly Label prefixCaption;

        public C3Input() : this(string.Empty) { }

        public C3Input(string label)
        {
            AddToClassList("c3-input");
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3Input");
            if (template == null) throw new InvalidOperationException("C3Input.uxml is missing.");
            template.CloneTree(this);
            StyleSheet inputStyles = Resources.Load<StyleSheet>("C3Input");
            if (inputStyles == null) throw new InvalidOperationException("C3Input.uss is missing.");
            styleSheets.Add(inputStyles);
            field = this.Q<TextField>("field");
            caption = this.Q<Label>("label");
            prefixCaption = this.Q<Label>("prefix");
            this.label = label;
            caption.RegisterCallback<ClickEvent>(_ => field.Focus());
            field.RegisterValueChangedCallback(evt =>
            {
                evt.StopPropagation();
                using ChangeEvent<string> change = ChangeEvent<string>.GetPooled(evt.previousValue, evt.newValue);
                change.target = this;
                SendEvent(change);
            });
        }

        [UxmlAttribute]
        public string label
        {
            get => caption.text;
            set
            {
                caption.text = value;
                EnableInClassList("c3-input-unlabelled", string.IsNullOrEmpty(value));
            }
        }

        // For a caption bound to a locale key; set prefix first to show it.
        public Label PrefixLabel => prefixCaption;

        [UxmlAttribute]
        public string prefix
        {
            get => prefixCaption.text;
            set
            {
                prefixCaption.text = value;
                EnableInClassList("c3-input-prefixed", !string.IsNullOrEmpty(value));
            }
        }

        [UxmlAttribute]
        public string value { get => field.value; set => field.value = value; }

        [UxmlAttribute]
        public bool isPasswordField { get => field.isPasswordField; set => field.isPasswordField = value; }

        public void SetValueWithoutNotify(string newValue) => field.SetValueWithoutNotify(newValue);
        public void FocusInput() => field.Focus();
        public void MoveCursorToEnd() => field.cursorIndex = field.selectIndex = field.value.Length;
    }
}
