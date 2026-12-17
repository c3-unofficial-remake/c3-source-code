// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;
using C3UI.Localization;

namespace C3UI.Controls
{
    [UxmlElement]
    public partial class C3CloseButton : Button
    {
        public C3CloseButton()
        {
            tooltip = C3UiText.KeyOf(this, "btn.close", "Close");
            RegisterCallback<AttachToPanelEvent>(_ => tooltip = C3UiText.KeyOf(this, "btn.close", "Close"));
            AddToClassList("c3-close-button");
            Template.CloneTree(this);
        }

        private static VisualTreeAsset Template =>
            Resources.Load<VisualTreeAsset>("C3CloseButton")
            ?? throw new InvalidOperationException("C3CloseButton.uxml is missing.");
    }
}


