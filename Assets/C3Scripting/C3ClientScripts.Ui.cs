// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lua;
using C3UI.Scripting;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Scripting
{
    // A control as ui.state and ui.controls read it: its
    // role, the name it shows under, its element name (id), the selector
    // that finds it again, the text it shows, its value (a select's
    // choice, an input's text, what a cell or option carries), whether it
    // is checked, a slider's or scroll view's number, a list's chosen row,
    // whether a row is the one chosen, a select's choices, whether it shows,
    // takes input, could be pressed now, has the keyboard, and whether a
    // select's list is open.
    [C3LuaRecord]
    internal sealed class C3ScriptUiControl
    {
        public string? Role;
        public string? Name;
        public string? Id;
        public string? Selector;
        public string? Text;
        public string? Value;
        public bool? Checked;
        public double? Number;
        public int? Selected;
        public bool? Chosen;
        public List<string>? Choices;
        public bool Shown;
        public bool Enabled;
        public bool Reachable;
        public bool Focused;
        public bool Open;
    }

    // The interface by what the player sees (C3UiQuery): a
    // selector is a path of element names ("main-menu/load-game"), of
    // roles and the names they show under ("button[Load Game]"), or either
    // with "@" and the data an element carries ("commands@produce:eng/msk").
    // A scenario's runtime reaches every panel of the game, its menus
    // included; an addon's only its match's HUD. Every call finds its
    // element again, so a script never holds one the interface rebuilt,
    // and every action takes only what the player could press there and
    // then: a hidden, disabled or covered control answers why not.
    internal sealed partial class C3ClientScripts
    {
        // A scenario's: every panel of its session (C3SessionUi.Panels).
        internal Func<IEnumerable<VisualElement>>? UiPanels { get; set; }

        // A scenario's: Escape as the player presses it.
        internal Func<bool>? UiEscape { get; set; }

        private VisualElement? HudRoot => Hud.hud?.panel?.visualTree;

        private C3UiQuery Ui => UiPanels is { } panels ? new C3UiQuery(panels) : new C3UiQuery(() => HudRoot);

        private VisualElement? UiElement(string selector)
        {
            if (selector.Length == 0) throw new C3LuaException("ui: a selector names an element.");
            return Ui.Find(selector);
        }

        // Whether the element shows: there, and neither it nor what holds it hidden.
        [C3ScriptFunction("ui.shown")]
        private bool UiShown(string selector) => C3UiQuery.Shown(UiElement(selector));

        // Whether the element takes input; false where there is none.
        [C3ScriptFunction("ui.enabled")]
        private bool UiEnabled(string selector) => UiElement(selector) is { enabledInHierarchy: true };

        // The text it shows (an input's value); nil where there is none.
        [C3ScriptFunction("ui.text")]
        private string? UiText(string selector) => C3UiQuery.Text(UiElement(selector));

        // What it carries and never shows (a cell's command, an option's
        // choice); nil where it carries none.
        [C3ScriptFunction("ui.data")]
        private string? UiData(string selector) => UiElement(selector) is { } element ? C3UiQuery.Data(element) : null;

        // Where its middle shows, as camera.screen gives screen points;
        // nil while it shows nowhere.
        [C3ScriptFunction("ui.where")]
        private float2? UiWhere(string selector) =>
            UiElement(selector) is { panel: { } panel } element ? Middle(panel.visualTree, element) : null;

        // The control as the player reads it; nil where there is none.
        [C3ScriptFunction("ui.state")]
        private C3ScriptUiControl? UiState(string selector) =>
            UiElement(selector) is { } element ? Control(element, selector) : null;

        // The shown controls under the element within names, or across the
        // interface, of the role given or every role but labels, in the
        // order they lie: what a script finds them by.
        [C3ScriptFunction("ui.controls")]
        private List<C3ScriptUiControl> UiControls(string? within, string? role)
        {
            if (role != null && !C3UiQuery.Roles.Contains(role))
                throw new C3LuaException($"ui.controls: no role is named {role}; the roles are {string.Join(", ", C3UiQuery.Roles)}.");
            VisualElement? scope = within != null ? UiElement(within) ?? throw new C3LuaException($"ui.controls: the interface shows no {within}.") : null;
            C3UiQuery ui = Ui;
            return ui.Controls(scope, role).Select(each => Control(each.Element, ui.SelectorOf(each.Element))).ToList();
        }

        private static C3ScriptUiControl Control(VisualElement element, string? selector)
        {
            C3UiQuery.State state = C3UiQuery.Read(element);
            return new C3ScriptUiControl
            {
                Role = state.Role, Name = state.Name, Id = state.Id, Selector = selector, Text = state.Text, Value = state.Value,
                Checked = state.Checked, Number = state.Number, Selected = state.Selected, Chosen = state.Chosen,
                Choices = state.Choices?.ToList(),
                Shown = state.Shown, Enabled = state.Enabled, Reachable = state.Reachable, Focused = state.Focused, Open = state.Open
            };
        }

        // Presses it as the player's click does: a HUD cell with the
        // press's button, modifiers and clicks; a checkbox flips, a select
        // opens or closes its list, a row is chosen (a second click
        // activates it as Enter does), an input takes the keyboard, and
        // anything else submits, which takes a plain left press only. Nil
        // when it took the press, else why not.
        [C3ScriptFunction("ui.press")]
        private string? UiPress(string selector, C3ScriptPress? press)
        {
            Staged("ui.press");
            int button = press?.Middle == true ? 2 : press?.Right == true ? 1 : 0;
            EventModifiers modifiers = (press?.Ctrl == true ? EventModifiers.Control : EventModifiers.None) |
                                       (press?.Shift == true ? EventModifiers.Shift : EventModifiers.None) |
                                       (press?.Alt == true ? EventModifiers.Alt : EventModifiers.None);
            return C3UiQuery.Press(UiElement(selector), selector, button, modifiers, press?.Clicks ?? 1);
        }

        // Picks a choice as the player does: a select's list opens and the
        // option is pressed, by its choice or the text it shows; a list's or
        // table's row by a text it shows. Nil once picked, else why not.
        [C3ScriptFunction("ui.select")]
        private string? UiSelect(string selector, string choice)
        {
            Staged("ui.select");
            return C3UiQuery.Select(UiElement(selector), selector, choice);
        }

        // Types the text into an input in place of what it held. Nil once
        // typed, else why not.
        [C3ScriptFunction("ui.fill")]
        private string? UiFill(string selector, string text)
        {
            Staged("ui.fill");
            return C3UiQuery.Fill(UiElement(selector), selector, text);
        }

        // Sets a checkbox on or off, pressing it only when it is not so already.
        [C3ScriptFunction("ui.check")]
        private string? UiCheck(string selector, bool on)
        {
            Staged("ui.check");
            return C3UiQuery.Check(UiElement(selector), selector, on);
        }

        // Drags a slider to the value, held within its range.
        [C3ScriptFunction("ui.slide")]
        private string? UiSlide(string selector, float value)
        {
            Staged("ui.slide");
            return C3UiQuery.Slide(UiElement(selector), selector, value);
        }

        // Scrolls the view that holds the element until it shows, as the
        // wheel does; given a fraction, a scroll view goes that far along
        // its length, 0 its top and 1 its end. Nil once there, else why not.
        [C3ScriptFunction("ui.scroll")]
        private string? UiScroll(string selector, float? fraction)
        {
            Staged("ui.scroll");
            return C3UiQuery.Scroll(UiElement(selector), selector, fraction);
        }

        // Presses Escape as the player does: the topmost layer that takes it
        // closes or cancels, else the match's cancel chain. Answers whether
        // anything took it.
        [C3ScriptFunction("ui.escape")]
        private bool UiEscapePress()
        {
            Staged("ui.escape");
            return UiEscape?.Invoke() ?? throw new C3LuaException("ui.escape belongs to a scenario.");
        }

        // Opens a screen or panel by its id as the player gets
        // there, pressing the buttons on the way in turn, and waits until it
        // shows. Nil once it shows, else why not.
        [C3ScriptFunction("ui.open")]
        private async Task<string?> UiOpen(string id, CancellationToken cancellationToken)
        {
            Staged("ui.open");
            if (!C3UiRoutes.All.TryGetValue(id, out C3UiRoutes.Route? route))
                throw new C3LuaException($"ui.open: no screen or panel is named {id}; they are {string.Join(", ", C3UiRoutes.All.Keys)}.");
            if (C3UiQuery.Shown(UiElement(route.Shows))) return null;
            var reasons = new List<string>();
            foreach (string[] way in route.Ways)
            {
                // A hotkey's way starts in a match: the main menu takes no game keys.
                string? closed = way.Length == 0 ? $"{id} is not open"
                    : C3UiRoutes.Key(way[0]) != null ? Serving == null ? $"{way[0]} needs a match" : null
                    : C3UiQuery.Unreachable(UiElement(way[0]), way[0]);
                if (closed == null) closed = await Walk(way, route.Shows, id, cancellationToken);
                if (closed == null) return null;
                reasons.Add(closed);
            }
            return reasons.Count > 0 ? string.Join("; ", reasons) : $"{id} cannot open from here";
        }

        // Presses along one way to a screen; nil once it shows, else why not.
        private async Task<string?> Walk(string[] way, string shows, string id, CancellationToken cancellationToken)
        {
            for (int step = 0; step < way.Length; step++)
            {
                string press = way[step];
                if (C3UiRoutes.Key(press) is { } hotkey)
                {
                    // A hotkey toggles: where what it opens shows already, a press would close it.
                    if (step + 1 < way.Length && C3UiRoutes.Key(way[step + 1]) == null &&
                        C3UiQuery.Unreachable(UiElement(way[step + 1]), way[step + 1]) == null) continue;
                    if (await Tap(hotkey, cancellationToken) is { } untapped) return untapped;
                }
                else if (await Reached(press, cancellationToken) is { } refused) return refused;
                else if (C3UiQuery.Press(UiElement(press), press) is { } pressed) return pressed;
                await NextFrame(cancellationToken);
            }
            for (int frame = 0; frame < OpenFrames; frame++)
            {
                if (C3UiQuery.Shown(UiElement(shows))) return null;
                await NextFrame(cancellationToken);
            }
            return $"{id} did not open";
        }

        // Presses and lets go of the chord the player bound to a hotkey, as
        // the player's keyboard does; nil once tapped, else why not.
        private async Task<string?> Tap(string hotkey, CancellationToken cancellationToken)
        {
            if (process?.Hotkeys.Chord(hotkey) is not { } chord) return $"no key is bound to {hotkey}";
            var keys = new List<UnityEngine.InputSystem.Key>(held);
            if (chord.Control) keys.Add(UnityEngine.InputSystem.Key.LeftCtrl);
            if (chord.Alt) keys.Add(UnityEngine.InputSystem.Key.LeftAlt);
            if (chord.Shift) keys.Add(UnityEngine.InputSystem.Key.LeftShift);
            if (chord.Command) keys.Add(UnityEngine.InputSystem.Key.LeftCommand);
            Driver().Keys(keys.ToArray());
            await NextFrame(cancellationToken);
            keys.Add(chord.Key);
            Driver().Keys(keys.ToArray());
            await NextFrame(cancellationToken);
            Driver().Keys(new List<UnityEngine.InputSystem.Key>(held).ToArray());
            return null;
        }

        // How long a screen takes to open, or a button on the way to show, at most.
        private const int OpenFrames = 600;

        // Nil once the player could press the element, else why not, after OpenFrames.
        private async Task<string?> Reached(string selector, CancellationToken cancellationToken)
        {
            string? why = null;
            for (int frame = 0; frame < OpenFrames; frame++)
            {
                why = C3UiQuery.Unreachable(UiElement(selector), selector);
                if (why == null) return null;
                await NextFrame(cancellationToken);
            }
            return why;
        }

        // The selector of the first element that carries this data, under
        // the one within names or anywhere: "within@data", which finds it by
        // its data on every call, wherever the interface moves it. Nil where
        // none carries it.
        [C3ScriptFunction("ui.find")]
        private string? UiFind(string data, string? within)
        {
            string selector = C3UiQuery.DataSelector(data, within);
            return UiElement(selector) != null ? selector : null;
        }
    }
}
