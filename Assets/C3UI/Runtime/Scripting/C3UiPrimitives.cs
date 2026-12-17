// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Scripting
{
    // What an element carries for a tool or a test to read and never shows
    // (its "data"): a select's choice, a checkbox's value.
    public static class C3UiData
    {
        [C3Runtime.C3ProcessShared("an attached property of each element")]
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<VisualElement, string> Values = new();

        internal static void Set(VisualElement element, string? value)
        {
            Values.Remove(element);
            if (value != null) Values.Add(element, value);
        }

        public static string? Of(VisualElement element) => Values.TryGetValue(element, out string? value) ? value : null;
    }

    // What a box that raises "cell" does with a press, for a test or a
    // recording's replay to press it as the pointer does.
    public static class C3UiCells
    {
        [C3Runtime.C3ProcessShared("an attached property of each element")]
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<VisualElement, Action<int, EventModifiers, int>> Presses = new();

        internal static void Set(VisualElement element, Action<int, EventModifiers, int> press)
        {
            Presses.Remove(element);
            Presses.Add(element, press);
        }

        // Whether the element takes a press.
        public static bool Takes(VisualElement element) => Presses.TryGetValue(element, out _);

        // A press of the button (0 left, 1 right) with these modifiers and clicks.
        public static void Press(VisualElement element, int button, EventModifiers modifiers = EventModifiers.None, int clicks = 1)
        {
            if (!Presses.TryGetValue(element, out Action<int, EventModifiers, int>? press))
                throw new InvalidOperationException((element.name ?? "The element") + " takes no press.");
            press(button, modifiers, clicks);
        }
    }
}
