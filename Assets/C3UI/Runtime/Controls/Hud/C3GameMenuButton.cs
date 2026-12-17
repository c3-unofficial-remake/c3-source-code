// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine.UIElements;
using C3UI.Localization;

namespace C3UI.Controls.Hud
{
    [UxmlElement]
    public partial class C3GameMenuButton : Button
    {
        public C3GameMenuButton()
        {
            text = string.Empty;
            AddToClassList("c3-game-menu");
            foreach (string state in new[] { "normal", "hover", "pressed" })
            {
                var image = new C3Image { Source = $"hud-material://btn.menu.{state}" };
                image.AddToClassList("c3-game-menu-bg");
                image.AddToClassList("c3-game-menu-" + state);
                hierarchy.Add(image);
            }
            hierarchy.Add(new C3LocalizedLabel("Game Menu") { pickingMode = PickingMode.Ignore });
        }
    }
}

