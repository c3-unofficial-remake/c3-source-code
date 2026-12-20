// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace C3UI.Screens.Settings
{
    public sealed class C3HotkeysPanel : VisualElement
    {
        private readonly C3HotkeyBindings draft;
        private readonly Action<C3HotkeyBinding[]> apply;
        private readonly C3Table table;
        private readonly C3Input search;
        private readonly Label feedback;
        private C3HotkeyDefinition? capturing;
        private bool captureAlternative;
        // A capture takes Escape before the settings around it: the press cancels it.
        private IDisposable? captureEscape;
        private C3HotkeyChord rejected;
        private string? conflictAction;
        private string? conflictHeader;
        private readonly C3UiText text;
        internal IReadOnlyList<C3HotkeyDefinition> Definitions { get; set; } = C3Hotkeys.Definitions;
        // The rows build only while the page shows: they run to thousands of
        // elements, which every style pass would walk while hidden.
        private bool shown;
        private bool stale = true;

        public C3HotkeysPanel(C3UiText text, C3HotkeyBinding[] initial, Action<C3HotkeyBinding[]> apply)
        {
            this.text = text;
            this.apply = apply;
            draft = C3HotkeyBindings.Decode(initial);
            name = "hotkeys-panel";
            AddToClassList("c3-hotkeys-panel");
            var sheet = Resources.Load<StyleSheet>("C3Hotkeys");
            styleSheets.Add(sheet);
            focusable = true;
            Heading = new VisualElement();
            Heading.AddToClassList("c3-hotkeys-heading");
            Heading.styleSheets.Add(sheet);
            feedback = new Label { name = "hotkeys-feedback" };
            feedback.AddToClassList("c3-hotkeys-feedback");
            Heading.Add(feedback);
            search = new C3Input(string.Empty) { name = "hotkeys-search" };
            search.Q<TextField>().textEdition.placeholder = text.Key("ui.hotkeys.search", "Search actions or keys…");
            search.RegisterValueChangedCallback(_ => Refresh());
            Heading.Add(search);
            // One skin under the three columns; a binding is a button's width
            // plus the cell's insets.
            table = new C3Table { name = "hotkeys-table", Selectable = false };
            table.AddToClassList("c3-hotkeys-table");
            table.Scroll.name = "hotkeys-scroll";
            table.Scroll.AddToClassList("c3-hotkeys-scroll");
            table.Scroll.verticalScrollerVisibility = ScrollerVisibility.AlwaysVisible;
            const float binding = 140 + 2 * (float)C3Space.Inset;
            table.SetColumns(
                new C3TableColumn(() => new C3LocalizedLabel("ui.hotkeys.column_action", "Action"), 0),
                new C3TableColumn(() => new C3LocalizedLabel("ui.hotkeys.column_primary", "Primary"), binding)
                    { Stretch = false, Divider = false, JoinsSkin = true },
                new C3TableColumn(() => new C3LocalizedLabel("ui.hotkeys.column_secondary", "Secondary"), binding)
                    { Stretch = false, Divider = false, JoinsSkin = true });
            Add(table);
            // The capture reads the keys from the Input System, before the
            // panel dispatches the frame's key and navigation events: the
            // key that ends a capture stays the capture's until it is let
            // go. Let through, an arrow or Enter would move focus or press a
            // button under Settings, and a focused game menu rises over it.
            RegisterCallback<KeyDownEvent>(SwallowCaptureKey, TrickleDown.TrickleDown);
            RegisterCallback<NavigationMoveEvent>(SwallowCaptureKey, TrickleDown.TrickleDown);
            RegisterCallback<NavigationSubmitEvent>(SwallowCaptureKey, TrickleDown.TrickleDown);
            RegisterCallback<AttachToPanelEvent>(_ => InputSystem.onAfterUpdate += Capture);
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                InputSystem.onAfterUpdate -= Capture;
                if (capturing != null) CancelCapture();
            });
            Refresh();
        }

        /// <summary>The conflict count and search, placed in the page heading by the settings screen.</summary>
        public VisualElement Heading { get; }

        // The page and its heading show or hide together.
        public bool Shown
        {
            get => shown;
            set
            {
                shown = value;
                style.display = Heading.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                if (value && stale) Refresh();
            }
        }

        private Key endKey;

        private void SwallowCaptureKey(EventBase evt)
        {
            if (capturing == null && (endKey == Key.None || Keyboard.current?[endKey].isPressed != true)) return;
            // A submit or move with no key down is no key's, such as a click
            // that moves the capture to another cell.
            if (evt is not KeyDownEvent && Keyboard.current?.anyKey.isPressed != true) return;
            evt.StopImmediatePropagation();
            focusController?.IgnoreEvent(evt);
        }

        public void CancelCapture()
        {
            if (capturing == null && conflictAction == null && captureEscape == null) return;
            captureEscape?.Dispose();
            captureEscape = null;
            capturing = null;
            conflictAction = null;
            Refresh();
        }

        public void Reset()
        {
            foreach (C3HotkeyDefinition definition in Definitions) draft.Reset(definition, Definitions);
            CancelCapture();
            Refresh();
            apply(draft.Entries());
        }

        private C3HotkeyInput? Hotkeys => C3ControlsRoot.ProcessOf(this)?.Hotkeys;

        private C3KeyboardLayout? listedLayout;

        private string Display(C3HotkeyChord chord) =>
            C3HotkeyInput.Text(chord, listedLayout ?? C3KeyboardLayout.Us, " + ");

        private void Refresh()
        {
            stale = !shown;
            if (stale) return;
            listedLayout = Hotkeys?.Layout(Keyboard.current);
            C3SelectableList rows = table.Rows;
            rows.Clear();
            // The header names the rejected key and what holds it, as the
            // listening row does.
            feedback.text = conflictAction == null ? string.Empty :
                (conflictHeader ?? text.Key("ui.hotkeys.conflict_with", "%key%: also %action%"))
                .Replace("%key%", Display(rejected)).Replace("%action%", conflictAction).Replace("%owner%", conflictAction);
            string query = search.value.Trim();
            string? group = null;
            foreach (C3HotkeyDefinition definition in Definitions.GroupBy(item => item.Category).SelectMany(group => group))
            {
                // A group is listed once, as its first; the original lists
                // no occupied-cells row.
                if (definition.Group != null && C3Hotkeys.Sharing(definition, Definitions).First() != definition ||
                    definition.Id == "interface:viewcollision") continue;
                string key = definition.TextKey;
                string title = text.Key(key, definition.Title);
                string searchable = title + " " + Display(draft.Get(definition)) + " " + Display(draft.Get(definition, true));
                if (query.Length > 0 && searchable.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (group != definition.Category)
                {
                    if (group != null) rows.Add(new C3Rule());
                    var heading = new C3LocalizedLabel($"ui.hotkeys.category.{definition.Category}", definition.Category);
                    heading.AddToClassList("c3-hotkeys-group");
                    heading.AddToClassList("c3-section-title");
                    rows.Add(heading);
                    group = definition.Category;
                }
                var cells = new List<VisualElement>();
                var description = new C3Flex { Gap = C3Space.None };
                description.AddToClassList("c3-hotkeys-action");
                var label = new C3LocalizedLabel(key, definition.Title);
                label.AddToClassList("c3-hotkeys-action-title");
                description.Add(label);
                if (capturing == definition && conflictAction != null)
                {
                    var conflict = new Label
                    {
                        text = conflictHeader != null
                            ? "— " + conflictHeader.Replace("%key%", Display(rejected)).Replace("%owner%", conflictAction)
                            : text.Key("ui.hotkeys.also_bound", "— also bound to %action%").Replace("%action%", conflictAction)
                    };
                    conflict.AddToClassList("c3-hotkeys-conflict");
                    description.Add(conflict);
                }
                cells.Add(description);
                for (int index = 0; index < 2; index++)
                {
                    bool alternative = index == 1;
                    string hint = Display(draft.Get(definition, alternative));
                    bool listening = capturing == definition && captureAlternative == alternative;
                    bool invalid = listening && conflictAction != null;
                    string caption = invalid ? Display(rejected) :
                        listening ? text.Key("ui.hotkeys.press_key", "Press a key…") :
                        hint.Length == 0 ? "—" : hint;
                    var button = new C3Button
                    {
                        name = definition.Id + (alternative ? "-alternative" : "-primary"), Size = C3ButtonSize.Plain
                    };
                    // A key's name is no text to translate: the original's
                    // catalog would turn a bare A into its own word.
                    C3UiText.Literal(button.Q<Label>("caption"), caption);
                    button.AddToClassList("c3-hotkeys-binding");
                    button.EnableInClassList("c3-hotkeys-listening", listening && !invalid);
                    button.EnableInClassList("c3-hotkeys-unbound", !listening && hint.Length == 0);
                    button.EnableInClassList("c3-hotkeys-invalid", invalid);
                    var input = new C3Input(string.Empty) { value = caption, pickingMode = PickingMode.Ignore };
                    input.Q<TextField>().isReadOnly = true;
                    input.Query<VisualElement>().ForEach(element => { element.pickingMode = PickingMode.Ignore; element.focusable = false; });
                    button.Add(input);
                    button.clicked += () =>
                    {
                        capturing = definition;
                        captureAlternative = alternative;
                        conflictAction = null;
                        captureEscape ??= C3Layers.Of(this)?.Push(() =>
                        {
                            CancelCapture();
                            return true;
                        });
                        Refresh();
                        Focus();
                    };
                    // A right click clears the binding, listening or not. The
                    // cell it pressed goes with the rows: focus stays on the panel.
                    button.RegisterCallback<PointerDownEvent>(evt =>
                    {
                        if (evt.button != 1) return;
                        evt.StopPropagation();
                        focusController?.IgnoreEvent(evt);
                        Clear(definition, alternative);
                    });
                    cells.Add(button);
                }
                VisualElement row = table.Row(cells.ToArray());
                row.AddToClassList("c3-hotkeys-row");
                rows.Add(row);
            }
        }

        // Any key but a modifier binds; Backspace clears (the layer cancels).
        // A key taken elsewhere is named as a conflict, never dropped.
        private void Capture()
        {
            Keyboard keyboard = Keyboard.current;
            // A layout switch renames the listed keys.
            if (shown && keyboard != null && Hotkeys?.Layout(keyboard) is { } layout && layout != listedLayout) Refresh();
            // Each key's own press, as C3HotkeyInput.Pressed: anyKey stays
            // pressed while a modifier is held.
            // Escape is no binding: its C3Layers layer cancels the capture.
            if (keyboard == null || capturing == null) return;
            if (keyboard.backspaceKey.wasPressedThisFrame)
            {
                endKey = Key.Backspace;
                Clear(capturing, captureAlternative);
                return;
            }
            // The key binds as the layout names it: a letter as its letter.
            Key key = Key.None, physical = Key.None;
            foreach (var control in keyboard.allKeys)
                if (control.wasPressedThisFrame && control.keyCode is not (Key.LeftCtrl or Key.RightCtrl or
                    Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LeftCommand or Key.RightCommand
                    or Key.ContextMenu))
                {
                    physical = control.keyCode;
                    key = (Hotkeys?.Layout(keyboard) ?? C3KeyboardLayout.Us).Binding(physical);
                    break;
                }
            // A held hotkey also takes a modifier pressed and let go alone.
            if (capturing.Hold)
            {
                if (key != Key.None) loneModifier = Key.None;
                else if (Lone(keyboard, pressed: true) is Key down) loneModifier = down;
                else if (loneModifier != Key.None && Lone(keyboard, pressed: false) == loneModifier)
                {
                    key = physical = loneModifier;
                    loneModifier = Key.None;
                }
            }
            if (key == Key.None) return;
            var chord = C3HotkeyChord.IsLone(key) ? new C3HotkeyChord(key) : new C3HotkeyChord(key,
                keyboard.ctrlKey.isPressed, keyboard.altKey.isPressed, keyboard.shiftKey.isPressed,
                C3ControlKey.CommandHeld(keyboard, Hotkeys?.MacOS ?? C3ControlKey.MacOS));
            if (C3ControlKey.IsSystemChord(chord))
            {
                Reject(chord, text.Key("ui.hotkeys.reserved.macos", "macOS"),
                    text.Key("ui.hotkeys.reserved_by", "%key%: reserved by %owner%"));
                return;
            }
            foreach (C3ReservedKey reserved in C3Hotkeys.Reserved)
            {
                if (!reserved.Blocks(chord)) continue;
                Reject(chord, text.Key(reserved.TextKey, reserved.Title));
                return;
            }
            foreach (C3HotkeyDefinition definition in Definitions)
            {
                if (!C3Hotkeys.Conflict(definition, capturing)) continue;
                if (!chord.Equals(draft.Get(definition)) && !chord.Equals(draft.Get(definition, true))) continue;
                Reject(chord, text.Key(definition.TextKey, definition.Title));
                return;
            }
            draft.Set(capturing, chord, captureAlternative, Definitions);
            endKey = physical;
            CancelCapture();
            apply(draft.Entries());
            Focus();
        }

        private void Clear(C3HotkeyDefinition definition, bool alternative)
        {
            draft.Set(definition, default, alternative, Definitions);
            if (capturing == null) Refresh();
            else CancelCapture();
            apply(draft.Entries());
            Focus();
        }

        private Key loneModifier;

        // A modifier pressed (or let go) this frame, by its left key.
        private static Key? Lone(Keyboard keyboard, bool pressed)
        {
            bool Changed(UnityEngine.InputSystem.Controls.ButtonControl key) =>
                pressed ? key.wasPressedThisFrame : key.wasReleasedThisFrame;
            if (Changed(keyboard.leftAltKey) || Changed(keyboard.rightAltKey)) return Key.LeftAlt;
            if (Changed(keyboard.leftCtrlKey) || Changed(keyboard.rightCtrlKey)) return Key.LeftCtrl;
            if (Changed(keyboard.leftShiftKey) || Changed(keyboard.rightShiftKey)) return Key.LeftShift;
            return null;
        }

        // header: how the header names it, %key% and %action%; a binding's
        // conflict by default.
        private void Reject(C3HotkeyChord chord, string action, string? header = null)
        {
            rejected = chord;
            conflictAction = action;
            conflictHeader = header;
            Refresh();
        }
    }
}
