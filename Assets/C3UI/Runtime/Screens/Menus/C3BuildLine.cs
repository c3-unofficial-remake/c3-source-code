// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The build's version over the unofficial note, as the menus show it; a
    // click on the version copies it, e.g. into a bug report.
    [UxmlElement]
    public partial class C3BuildLine : VisualElement
    {
        public C3BuildLine()
        {
            AddToClassList("c3-build-line");
            var version = new Label { name = "version" };
            version.AddToClassList("c3-build-line-version");
            Bind(version);
            Add(version);
            var unofficial = new Label { name = "unofficial" };
            C3UiText.ApplyKey(unofficial, "ui.build.unofficial", "Unofficial. Not affiliated with GSC Game World.");
            Add(unofficial);
        }

        public static void Bind(Label label)
        {
            C3UiText.Literal(label, C3Build.Version);
            label.RegisterCallback<PointerEnterEvent>(_ => label.tooltip = C3UiText.KeyOf(label, "ui.build.copy", "Click to copy"));
            label.RegisterCallback<ClickEvent>(_ => GUIUtility.systemCopyBuffer = C3Build.Version);
        }
    }
}
