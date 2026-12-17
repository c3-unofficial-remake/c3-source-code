// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Linq;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    /// <summary>Opening focus shared by screens and paper dialogs.</summary>
    [UxmlElement]
    public partial class C3Screen : VisualElement
    {
        [UxmlAttribute]
        public string PrimaryControl { get; set; } = string.Empty;

        public C3Screen()
        {
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                // A window owns opening focus for its enclosing screen and content.
                if (this.Q<C3Modal>() == null && GetFirstAncestorOfType<C3Modal>() == null)
                    C3OpeningFocus.Schedule(this, () => PrimaryControl);
            });
        }
    }

    internal static class C3OpeningFocus
    {
        public static void Schedule(VisualElement owner, System.Func<string?> primary)
        {
            owner.schedule.Execute(() =>
            {
                // Opened under another layer, as a room rebuilt under Settings:
                // focus stays above, or it would lift the window over them.
                if (!C3Layers.Covered(owner)) Focus(owner, primary());
            }).ExecuteLater(1);
        }

        public static void Focus(VisualElement owner, string? primary = null)
        {
            if (owner.panel == null || !Visible(owner)) return;
            VisualElement? named = primary == null ? null : owner.Q(primary);
            VisualElement? target = named is C3Input input ? input.Q<TextField>() : named;
            if (target == null || !target.canGrabFocus || !Visible(target))
            {
                target = owner.Query<TextField>().ToList().FirstOrDefault(field => field.canGrabFocus && Visible(field))
                    ?? (VisualElement?)owner.Query<C3Button>().ToList().FirstOrDefault(button =>
                        button.canGrabFocus && Visible(button));
            }
            (target ?? owner).Focus();
        }

        private static bool Visible(VisualElement element)
        {
            for (VisualElement? current = element; current != null; current = current.parent)
                if (current.resolvedStyle.display == DisplayStyle.None || current.resolvedStyle.visibility == Visibility.Hidden)
                    return false;
            return true;
        }
    }
}
