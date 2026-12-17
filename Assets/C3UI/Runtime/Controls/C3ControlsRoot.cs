// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using C3UI.Assets;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    [UxmlElement]
    public partial class C3ControlsRoot : VisualElement
    {
        // The session whose roots list this one while it is on a panel.
        private C3SessionUi? attachedTo;

        public C3ControlsRoot()
        {
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                attachedTo = SessionOf(this)?.Ui;
                attachedTo?.Roots.Add(this);
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                attachedTo?.Roots.Remove(this);
                attachedTo = null;
            });
            AddToClassList("c3-controls");
            AddStyleSheet("C3Controls");
            AddStyleSheet("C3ControlSkins");
            C3Tooltip.ServeTooltipStrings(this);
            C3UiSounds.Register(this);
            RegisterCallback<KeyDownEvent>(SwallowFullscreenKey, TrickleDown.TrickleDown);
            RegisterCallback<NavigationSubmitEvent>(SwallowFullscreenKey, TrickleDown.TrickleDown);
        }

        // The fullscreen hotkey (Alt+Enter too) acts through the Input System;
        // the panel's copy of its key must not submit, click or type as well.
        private void SwallowFullscreenKey(EventBase evt)
        {
            if (ProcessOf(this)?.Hotkeys.Pressed("interface:fullscreen") != true) return;
            evt.StopImmediatePropagation();
            (evt.target as VisualElement)?.focusController?.IgnoreEvent(evt);
        }

        // The process whose services the controls under this root read: its session's, where it has one.
        private C3Process? process;
        public C3Process? Process
        {
            get => Session?.Process ?? process;
            set => process = value;
        }

        // The session whose interface state (layers, pointer, dialogs) the controls under this root share.
        public C3Session? Session { get; set; }

        // The process of the nearest root, from the element itself up, that has one.
        public static C3Process? ProcessOf(VisualElement element)
        {
            for (VisualElement? current = element; current != null; current = current.hierarchy.parent)
                if (current is C3ControlsRoot { Process: { } process }) return process;
            return null;
        }

        // The session of the nearest root, from the element itself up, that has one.
        public static C3Session? SessionOf(VisualElement element)
        {
            for (VisualElement? current = element; current != null; current = current.hierarchy.parent)
                if (current is C3ControlsRoot { Session: { } session }) return session;
            return null;
        }

        // The owner keeps the provider alive until this tree has been detached.
        private C3UiAssetProvider? assetProvider;
        public C3UiAssetProvider? AssetProvider
        {
            get => assetProvider;
            set
            {
                if (assetProvider == value)
                {
                    return;
                }

                if (assetProvider != null)
                {
                    assetProvider.Changed -= RefreshImages;
                }

                assetProvider = value;
                if (assetProvider != null)
                {
                    assetProvider.Changed += RefreshImages;
                }

                RefreshImages();
            }
        }

        private void RefreshImages()
        {
            this.Query<C3Image>().ForEach(image => image.MarkDirtyRepaint());
            this.Query<VisualElement>().ForEach(C3ControlSkin.Refresh);
        }

        private void AddStyleSheet(string resourceName)
        {
            StyleSheet sheet = Resources.Load<StyleSheet>(resourceName);
            if (sheet == null)
            {
                throw new InvalidOperationException($"{resourceName}.uss is missing.");
            }

            styleSheets.Add(sheet);
        }
    }
}
