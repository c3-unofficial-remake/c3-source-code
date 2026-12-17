// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Presentation;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The startup splash's mark: the C3 badge with "unofficial remake"
    // beside it, without the overlay's shadow, which would show as a box
    // on a flat fill. Each branding set renders both.
    [UxmlElement]
    public partial class C3RemakeMark : VisualElement
    {
        public C3RemakeMark()
        {
            AddToClassList("c3-remake-mark");
            style.backgroundImage = new StyleBackground(Resources.Load<Texture2D>(C3StartupSplash.MarkResource));
            pickingMode = PickingMode.Ignore;
        }
    }
}
