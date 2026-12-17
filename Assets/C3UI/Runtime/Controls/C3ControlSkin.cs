// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3UI.Assets;
using System.Runtime.CompilerServices;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    internal static class C3ControlSkin
    {
        private sealed class Skin { public string Material = string.Empty; }
        [C3Runtime.C3ProcessShared("an attached property of each element")]
        private static readonly ConditionalWeakTable<VisualElement, Skin> Skins = new();

        public static void ApplyBackground(VisualElement element, string material)
        {
            Skins.GetOrCreateValue(element).Material = material;
            ApplyResolvedBackground(element, material);
        }

        public static void Refresh(VisualElement element)
        {
            if (Skins.TryGetValue(element, out Skin skin))
                ApplyResolvedBackground(element, skin.Material);
        }

        private static void ApplyResolvedBackground(VisualElement element, string material)
        {
            C3UiAssetProvider? assets = element
                .GetFirstAncestorOfType<C3ControlsRoot>()
                ?.AssetProvider;
#if UNITY_EDITOR
            assets ??= C3Image.GetEditorAssetProvider();
#endif
            if (assets == null || !assets.TryResolve(material, out C3UiImageRegion image))
            {
                return;
            }

            // C3UiAssetProvider crops atlas entries before returning them, so
            // AtlasRect covers the complete texture used by the original's style.
            element.style.backgroundImage = new StyleBackground(image.Texture);
        }
    }
}
