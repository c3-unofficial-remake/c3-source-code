// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.UnitControl
{
    [UxmlElement]
    public partial class C3CommandSlot : Button
    {
        // The mask over a command the player cannot use yet (MaskOpacity).
        public const float UnavailableMaskOpacity = 0.75f;

        private readonly C3Image icon;
        private readonly C3Image level;
        private readonly C3Image resource;
        private readonly Label count;
        private readonly Label queue;
        private readonly Label badge;
        private readonly C3UnitMeter progress;
        private readonly VisualElement mask;
        private readonly C3Image owner;
        private readonly C3Image selection;
        private string queueText = string.Empty;
        private float iconOpacity;
        private float maskOpacity;

        public C3CommandSlot()
        {
            AddToClassList("c3-unit-command");
            (Resources.Load<VisualTreeAsset>("C3CommandSlot")
                ?? throw new InvalidOperationException("C3CommandSlot.uxml is missing.")).CloneTree(this);
            icon = this.Q<C3Image>("icon");
            level = this.Q<C3Image>("level");
            resource = this.Q<C3Image>("resource");
            count = this.Q<Label>("count");
            queue = this.Q<Label>("queue");
            badge = this.Q<Label>("badge");
            progress = this.Q<C3UnitMeter>("progress");
            mask = this.Q("mask");
            owner = this.Q<C3Image>("owner");
            selection = this.Q<C3Image>(className: "c3-unit-selection");
            IconOpacity = 1;
            MaskOpacity = 0;
            RegisterCallback<PointerDownEvent>(_ => pressed = true, TrickleDown.TrickleDown);
            RegisterCallback<PointerUpEvent>(OnPointerUp, TrickleDown.TrickleDown);
        }

        // Only a press that began on the slot clicks it: a selection box
        // dragged from the world and released here does not.
        private bool pressed;

        public event Action<EventModifiers, int>? PrimaryClicked;
        public event Action<EventModifiers, int>? SecondaryClicked;
        public event Action<EventModifiers>? MiddleClicked;

        private void OnPointerUp(PointerUpEvent evt)
        {
            if (!pressed) return;
            pressed = false;
            Click(evt.button, evt.modifiers, evt.clickCount);
        }

        // A click of a mouse button, as a press and release on the slot make
        // it; a test outside a panel clicks through it.
        internal void Click(int button, EventModifiers modifiers, int clickCount = 1)
        {
            if (button == 0) PrimaryClicked?.Invoke(modifiers, clickCount);
            else if (button == 1) SecondaryClicked?.Invoke(modifiers, clickCount);
            else if (button == 2) MiddleClicked?.Invoke(modifiers);
        }

        [UxmlAttribute] public string Source { get => icon.Source; set => icon.Source = value; }
        // A picture drawn in the icon's place, such as a rendered model.
        public Texture? Preview
        {
            get => preview;
            set
            {
                preview = value;
                icon.style.backgroundImage = value is RenderTexture rendered
                    ? new StyleBackground(Background.FromRenderTexture(rendered))
                    : value is Texture2D picture ? new StyleBackground(picture) : StyleKeyword.Null;
            }
        }
        private Texture? preview;
        [UxmlAttribute] public string Count { get => count.text; set => count.text = value; }
        [UxmlAttribute] public string Badge { get => badge.text; set => badge.text = value; }
        public bool LimitReached
        {
            get => ClassListContains("c3-unit-limit-reached");
            set => EnableInClassList("c3-unit-limit-reached", value);
        }
        [UxmlAttribute]
        public float IconOpacity
        {
            get => iconOpacity;
            set
            {
                iconOpacity = Mathf.Clamp01(value);
                icon.style.opacity = iconOpacity;
                level.style.opacity = iconOpacity;
            }
        }
        [UxmlAttribute]
        public float MaskOpacity
        {
            get => maskOpacity;
            set
            {
                maskOpacity = Mathf.Clamp01(value);
                mask.style.opacity = maskOpacity;
            }
        }
        public Color ProgressColor { set => progress.FillColor = value; }
        public int OwnerColor
        {
            set => SetOwnerColor(value, null);
        }

        public void SetOwnerColor(int value, C3Runtime.C3Process? process)
        {
            if (value <= 0)
            {
                owner.Source = string.Empty;
                owner.style.backgroundColor = StyleKeyword.Null;
                owner.style.display = DisplayStyle.None;
                return;
            }
            bool useSwatchArt = value <= 14 || process == null ||
                GetFirstAncestorOfType<C3ControlsRoot>()?.AssetProvider?.Catalog.HasExtendedKeyColors == true;
            if (useSwatchArt)
            {
                owner.Source = "hud-material://icons.keycolor." + value;
                owner.style.backgroundColor = StyleKeyword.Null;
            }
            else
            {
                owner.Source = string.Empty;
                owner.style.backgroundColor = C3UI.Localization.C3UiText.Of(this) is { } text
                    ? C3Objects.C3PlayerColors.In(text.Interface.PlayerColors, value - 1)
                    : C3Objects.C3PlayerColors.Of(process!, value - 1);
            }
            owner.style.display = DisplayStyle.Flex;
        }
        [UxmlAttribute] public float Progress { get => progress.Value; set => progress.Value = value; }

        [UxmlAttribute]
        public string Queue
        {
            get => queueText;
            set
            {
                queueText = value;
                bool infinite = value.StartsWith("∞", StringComparison.Ordinal);
                string suffix = infinite ? value.Substring(1).TrimStart() : value;
                queue.text = infinite && suffix.Length == 0 ? string.Empty : suffix;
                EnableInClassList("c3-unit-infinite-queue", infinite);
            }
        }

        [UxmlAttribute]
        public string LevelSource
        {
            get => level.Source;
            set
            {
                level.Source = value;
                EnableInClassList("c3-unit-has-level", !string.IsNullOrEmpty(value));
            }
        }

        [UxmlAttribute]
        public string ResourceSource
        {
            get => resource.Source;
            set
            {
                resource.Source = value;
                EnableInClassList("c3-unit-has-resource", !string.IsNullOrEmpty(value));
            }
        }

        [UxmlAttribute]
        public bool Selected
        {
            get => ClassListContains("c3-unit-command-selected");
            set => EnableInClassList("c3-unit-command-selected", value);
        }

        // The frame Selected draws: the command panel's by default.
        public string SelectionSource { get => selection.Source; set => selection.Source = value; }

        [UxmlAttribute]
        public bool ShowProgress
        {
            get => ClassListContains("c3-unit-has-progress");
            set => EnableInClassList("c3-unit-has-progress", value);
        }

        [UxmlAttribute]
        public bool ProgressBlocked
        {
            get => ClassListContains("c3-unit-progress-blocked");
            set => EnableInClassList("c3-unit-progress-blocked", value);
        }
    }
}
