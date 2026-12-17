// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using C3UI.Screens.UnitControl;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI
{
    public static class C3UnitControlBuilder
    {
        public static UnitControlView Build(
            C3Process process,
            C3Session? session,
            C3UI.Localization.C3UiText text,
            Transform parent,
            string gameRoot,
            ThemeStyleSheet themeStyleSheet)
        {
            GameObject root = new("C3 UnitControl HUD");
            try
            {
                root.transform.SetParent(parent, worldPositionStays: false);
                UIDocument document = root.AddComponent<UIDocument>();
                UnitControlView view = root.AddComponent<UnitControlView>();
                view.Initialize(
                    process,
                    session,
                    text,
                    document,
                    gameRoot,
                    themeStyleSheet);
                C3GeneratedObject.MarkHierarchy(root);
                return view;
            }
            catch
            {
                C3GeneratedObject.Destroy(root);
                throw;
            }
        }
    }
}
