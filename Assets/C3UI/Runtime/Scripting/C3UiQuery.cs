// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Scripting
{
    // Finds and drives a panel's elements by name, as a script or a test
    // does: element names are the contract, never what C# draws inside them.
    public sealed class C3UiQuery
    {
        private readonly Func<VisualElement?> root;

        // root: the panel's whole tree, so a popup over its frame is found too.
        public C3UiQuery(Func<VisualElement?> root)
        {
            this.root = root;
        }

        // A path's steps each lie under the last: "x" the first named x,
        // ".x" the first of class x, "#n" the n-th child from 0, ".." the parent.
        public VisualElement? Named(string name)
        {
            VisualElement? at = root();
            foreach (string step in name.Split('/'))
            {
                if (at == null) return null;
                VisualElement from = at;
                if (step == "..") at = from.hierarchy.parent;
                else if (step.StartsWith('#') && int.TryParse(step[1..], System.Globalization.NumberStyles.None,
                             System.Globalization.CultureInfo.InvariantCulture, out int child))
                    at = child < from.childCount ? from[child] : null;
                else if (step.StartsWith('.')) at = from.Query<VisualElement>(className: step[1..]).Where(each => each != from).First();
                else at = from.Query<VisualElement>(step).Where(each => each != from).First();
            }
            return at;
        }

        // The first element under the named one that carries this data.
        public VisualElement? WithData(string name, string data) =>
            Named(name)?.Query<VisualElement>().Where(each => C3UiData.Of(each) == data).First();

        public bool Press(string name, int button) => Press(Named(name), button);

        // A press as the player's: a cell takes the button's, an input
        // the keyboard, anything else a submit.
        public static bool Press(VisualElement? named, int button)
        {
            if (named is not { enabledInHierarchy: true } element) return false;
            if (C3UiCells.Takes(element)) C3UiCells.Press(element, button);
            else if (element is Controls.C3Input input) input.FocusInput();
            else
            {
                using var submit = NavigationSubmitEvent.GetPooled();
                submit.target = element;
                element.SendEvent(submit);
            }
            return true;
        }

        public string? Text(string name) => Text(Named(name));

        public static string? Text(VisualElement? named) => named switch
        {
            Label label => label.text,
            Controls.C3Input input => input.value,
            { } element => element.Q<Label>()?.text,
            null => null
        };

        public bool Shown(string name) => Shown(Named(name));

        public static bool Shown(VisualElement? named)
        {
            if (named is not { panel: not null } element) return false;
            for (VisualElement? at = element; at != null; at = at.parent)
                if (at.resolvedStyle.display == DisplayStyle.None || at.resolvedStyle.visibility == Visibility.Hidden) return false;
            return true;
        }

        public Rect? Bounds(string name) => Bounds(Named(name));

        public static Rect? Bounds(VisualElement? named) =>
            named is not { panel: not null } element || float.IsNaN(element.worldBound.width) ? null : element.worldBound;

        public string? Data(string name) => Named(name) is { } element ? C3UiData.Of(element) : null;
    }
}
