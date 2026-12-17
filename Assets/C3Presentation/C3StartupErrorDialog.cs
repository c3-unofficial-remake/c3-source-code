// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Runtime;
using C3UI;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // Startup may fail before the original fonts and UI art are available:
    // this window uses only Unity's stock runtime controls.
    public sealed class C3StartupErrorDialog : MonoBehaviour
    {
        private PanelSettings? panelSettings;
        // Shown before any session: it keeps its own layer for Escape.
        private C3SessionUi? ui;
        private IDisposable? layer;
        private int exitCode = 1;
        // Unity creates no elements in a MonoBehaviour's field initializers.
        private Label message = null!;
        private VisualElement actions = null!;

        internal string Message
        {
            get => message.text;
            set => message.text = value;
        }

        internal bool Busy
        {
            set => actions.SetEnabled(!value);
        }

        internal static void Show(C3Process process, Exception exception, int exitCode = 1)
        {
            C3UiOverlayLocalization texts = process.TextCatalogs.Project;
            string locale = process.Settings.Current.Locale;
            C3StartupErrorDialog dialog = Open(texts.Text(locale, "ui.menu.unable_to_start", "Unable to start."),
                exception.Message, (texts.Text(locale, "ui.startup.close", "Close"), () => Quit(exitCode)));
            dialog.exitCode = exitCode;
            if (dialog.panelSettings != null) process.ScreenFrame?.Adopt(dialog.panelSettings);
        }

        // Actions read left to right; the last is primary and focused. Escape quits.
        internal static C3StartupErrorDialog Open(string title, string message,
            params (string Caption, Action Run)[] actions)
        {
            var root = new GameObject("C3 Startup Error");
            C3StartupErrorDialog dialog = root.AddComponent<C3StartupErrorDialog>();
            var document = root.AddComponent<UIDocument>();
            dialog.panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            dialog.panelSettings.themeStyleSheet = Resources.Load<ThemeStyleSheet>("C3RuntimeTheme");
            dialog.panelSettings.scaleMode = PanelScaleMode.ConstantPixelSize;
            document.panelSettings = dialog.panelSettings;

            VisualElement screen = document.rootVisualElement;
            screen.style.backgroundColor = new Color(0.08f, 0.08f, 0.08f);
            screen.style.alignItems = Align.Center;
            screen.style.justifyContent = Justify.Center;
            var box = new Box();
            box.style.width = 640;
            box.style.maxWidth = Length.Percent(95);
            box.style.maxHeight = Length.Percent(95);
            box.style.paddingLeft = box.style.paddingRight = box.style.paddingTop = box.style.paddingBottom = 12;
            screen.Add(box);
            var heading = new Label(title) { enableRichText = false };
            heading.style.fontSize = 20;
            heading.style.unityFontStyleAndWeight = FontStyle.Bold;
            heading.style.whiteSpace = WhiteSpace.Normal;
            heading.style.marginBottom = 12;
            box.Add(heading);
            var scroll = new ScrollView();
            scroll.style.flexShrink = 1;
            dialog.message = new Label(message) { enableRichText = false };
            dialog.message.style.fontSize = 16;
            dialog.message.style.whiteSpace = WhiteSpace.Normal;
            scroll.Add(dialog.message);
            box.Add(scroll);
            dialog.actions = new VisualElement();
            dialog.actions.style.flexDirection = FlexDirection.Row;
            dialog.actions.style.marginTop = 12;
            box.Add(dialog.actions);
            Button? primary = null;
            foreach ((string caption, Action run) in actions)
            {
                primary = new Button(run) { text = caption };
                primary.style.flexGrow = 1;
                primary.style.flexBasis = 0;
                primary.style.height = 36;
                dialog.actions.Add(primary);
            }

            primary?.schedule.Execute(primary.Focus);
            dialog.ui = C3SessionUi.Create();
            dialog.layer = dialog.ui.Layers.Push(() =>
            {
                Quit(dialog.exitCode);
                return true;
            });
            return dialog;
        }

        private void OnDestroy()
        {
            layer?.Dispose();
            ui?.Dispose();
            if (panelSettings != null) Destroy(panelSettings);
        }

        internal static void Quit() => Quit(1);

        private static void Quit(int exitCode)
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit(exitCode);
#endif
        }
    }
}
