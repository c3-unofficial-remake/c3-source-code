// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Runtime;
using C3UI.Assets;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    /// <summary>Owns the persistent runtime UI document shared by menu screens.</summary>
    [ExecuteAlways]
    public sealed class C3MenuView : MonoBehaviour
    {
        private const string PanelSettingsResource = "C3HudPanelSettings";

        private C3SessionUi? ui;
        private C3UiAssetProvider? assets;
        private PanelSettings? ownedPanelSettings;
        private PanelSettings? previousPanelSettings;
        private UIDocument? document;
        private C3ControlsRoot? controls;
        private StyleLength previousRootWidth;
        private StyleLength previousRootHeight;
        private PickingMode previousRootPickingMode;
        private bool rootSizeOverridden;
        private bool inputBlocked;

        public C3ControlsRoot Controls => controls
            ?? throw new InvalidOperationException("C3MenuView is not initialized.");

        // Whether it holds the world's input: blocked, or showing something
        // (C3SessionUi.IsMenuInputBlocked).
        internal bool HoldsInput => inputBlocked || controls?.childCount > 0;

        public C3ControlsRoot Initialize(C3Session session, UIDocument target, string gameRoot)
        {
            if (document != null) throw new InvalidOperationException("C3MenuView is already initialized.");
            document = target ?? throw new ArgumentNullException(nameof(target));
            C3Process process = session.Process;
            ui = session.Ui;
            session.Text.Configure(gameRoot);
            PanelSettings template = Resources.Load<PanelSettings>(PanelSettingsResource)
                ?? throw new InvalidOperationException($"{PanelSettingsResource} is missing.");
            previousPanelSettings = document.panelSettings;
            ownedPanelSettings = C3GeneratedObject.Mark(Instantiate(template));
            ownedPanelSettings.scaleMode = PanelScaleMode.ConstantPixelSize;
            ownedPanelSettings.scale = 1;
            ownedPanelSettings.sortingOrder = 200;
            ownedPanelSettings.themeStyleSheet = Resources.Load<ThemeStyleSheet>("C3RuntimeTheme")
                ?? throw new InvalidOperationException("C3RuntimeTheme is missing.");
            process.ScreenFrame?.Adopt(ownedPanelSettings);
            document.panelSettings = ownedPanelSettings;
            previousRootWidth = document.rootVisualElement.style.width;
            previousRootHeight = document.rootVisualElement.style.height;
            previousRootPickingMode = document.rootVisualElement.pickingMode;
            document.rootVisualElement.style.width = Length.Percent(100);
            document.rootVisualElement.style.height = Length.Percent(100);
            rootSizeOverridden = true;

            assets = new C3UiAssetProvider(process, gameRoot);
            controls = new C3ControlsRoot { Session = session, AssetProvider = assets, pickingMode = PickingMode.Ignore };
            controls.style.width = Length.Percent(100);
            controls.style.height = Length.Percent(100);
            document.rootVisualElement.pickingMode = PickingMode.Ignore;
            document.rootVisualElement.Add(controls);
            ui.Pointer.Register(document.rootVisualElement);
            ui.Menu = this;
            inputBlocked = false;
            return controls;
        }

        public void SetInputBlocked(bool blocked)
        {
            inputBlocked = blocked;
            if (ui == null) return;
            if (blocked) ui.Menu = this;
            else ui.MenuBlockedUntilFrame = Time.frameCount + 1;
        }

        private void OnDestroy()
        {
            if (ui != null)
            {
                ui.MenuBlockedUntilFrame = Time.frameCount + 1;
                if (ui.Menu == this) ui.Menu = null;
            }
            inputBlocked = false;
            controls?.RemoveFromHierarchy();
            controls = null;
            if (document != null && document.rootVisualElement != null)
                ui?.Pointer.Unregister(document.rootVisualElement);
            if (document != null && rootSizeOverridden && document.rootVisualElement != null)
            {
                document.rootVisualElement.style.width = previousRootWidth;
                document.rootVisualElement.style.height = previousRootHeight;
                document.rootVisualElement.pickingMode = previousRootPickingMode;
            }
            rootSizeOverridden = false;
            if (document != null && document.panelSettings == ownedPanelSettings)
                document.panelSettings = previousPanelSettings;
            document = null;
            previousPanelSettings = null;
            assets?.Dispose();
            assets = null;
            C3GeneratedObject.Destroy(ownedPanelSettings);
            ownedPanelSettings = null;
        }
    }
}
