// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Localization;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    [UxmlElement]
    public partial class C3ResourcePanel : VisualElement
    {
        private readonly Dictionary<string, Label> values = new();
        private readonly C3Tooltip resourceTooltip = new() { name = "resource-tooltip" };
        private readonly List<IDisposable> tooltipBindings = new();
        public C3ResourcePanel()
        {
            AddToClassList("c3-resource-panel");
            C3Tooltip.Prefer(this, C3TooltipPlacement.Below);
            var bg = new C3Image
            {
                Source = "hud-material://resourcepanel.background",
                BackgroundSize = C3BackgroundSize.Native
            };
            bg.AddToClassList("c3-resource-background");
            Add(bg);
            // A cell a resource: its word names its style and element.
            foreach (C3World.C3ResourceKind kind in (C3World.C3ResourceKind[])System.Enum.GetValues(typeof(C3World.C3ResourceKind)))
            {
                string resource = kind.ToString().ToLowerInvariant();
                var label = new Label { pickingMode = PickingMode.Ignore };
                label.AddToClassList("c3-resource-value");
                label.AddToClassList("c3-resource-" + resource);
                values[resource] = label;
                Add(label);
                var hint = new VisualElement { name = "resource-" + resource };
                hint.AddToClassList("c3-resource-hint");
                hint.AddToClassList("c3-resource-" + resource);
                Add(hint);
            }
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                foreach (string resource in values.Keys)
                    tooltipBindings.Add(resourceTooltip.Bind(this.Q("resource-" + resource), () =>
                    {
                        // Original resource help is static, with no ledger or worker values; its lines are the data's (C3InterfaceLooks).
                        C3World.C3ResourceView? view = C3UiText.Of(this)?.Looks.Resources
                            .FirstOrDefault(item => item.Name == resource);
                        if (view == null || view.Hint.Length == 0) return null;
                        string text = C3UiText.KeyOf(this, view.Hint, view.Hint);
                        if (view.HintMore != null)
                            text += "\n" + C3UiText.KeyOf(this, view.HintMore, view.HintMore);
                        return C3TooltipContent.Text(text);
                    }));
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                foreach (IDisposable binding in tooltipBindings) binding.Dispose();
                tooltipBindings.Clear();
                resourceTooltip.Hide();
                resourceTooltip.RemoveFromHierarchy();
            });
        }
        // As in the original: the gatherers, less the upkeep in gatherers'
        // worth when there is one, red while the upkeep is larger.
        public void SetValue(string resource, string value, int gatherers, int consumers = 0)
        {
            if (!values.TryGetValue(resource, out var label))
                throw new System.ArgumentException($"Unknown resource: {resource}", nameof(resource));

            string color = gatherers >= consumers ? C3TextColors.Dim : C3TextColors.Negative;
            string upkeep = consumers > 0 ? "-" + consumers : "";
            label.text = $"{value} <color={color}>({gatherers}{upkeep})</color>";
        }
    }
}
