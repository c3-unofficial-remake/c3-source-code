// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using C3Runtime;
using UnityEngine;
using UnityEngine.InputSystem;

namespace C3UI
{
    public sealed class C3HotkeyInput
    {
        private readonly IReadOnlyDictionary<string, C3HotkeyDefinition> definitions = BuildIndex(C3Hotkeys.Definitions);
        private readonly C3Settings settings;
        private readonly Dictionary<string, Key> releaseKeys = new(StringComparer.Ordinal);
        private C3HotkeyBinding[]? loaded;
        private C3HotkeyBindings bindings = new();
        private int firedFrame = -1;
        public bool FiredThisFrame => firedFrame == Time.frameCount;

        public C3HotkeyInput(C3Settings settings) => this.settings = settings;

        // Keys read as macOS's (C3ControlKey): the platform's unless a test
        // says otherwise.
        public bool MacOS { get; set; } = C3ControlKey.MacOS;

        // The layout's key labels (C3KeyboardLayout.Read): the keyboard's
        // unless a test says otherwise.
        public Func<Key, string?>? KeyLabels { get; set; }

        private C3KeyboardLayout layout = C3KeyboardLayout.Us;
        private object? layoutSource;
        private string? layoutName;

        // Without a display (batch mode, a server, no graphics device) the
        // layout query crashes the native side on Linux, so keys read as on
        // a US keyboard.
        private readonly bool layoutLabels = !Application.isBatchMode &&
            SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null;

        // The keyboard's current layout, read again when the player switches
        // it: a bound letter follows the switch, as the system's key codes do.
        public C3KeyboardLayout Layout(Keyboard? keyboard)
        {
            if (KeyLabels is { } labels)
            {
                if (!ReferenceEquals(layoutSource, labels))
                {
                    layout = C3KeyboardLayout.Read(labels);
                    layoutSource = labels;
                }
                return layout;
            }
            if (keyboard == null || !layoutLabels) return C3KeyboardLayout.Us;
            string name = keyboard.keyboardLayout;
            if (!ReferenceEquals(layoutSource, keyboard) || name != layoutName)
            {
                layout = C3KeyboardLayout.Read(key => keyboard[key].displayName);
                layoutSource = keyboard;
                layoutName = name;
            }
            return layout;
        }

        private static Dictionary<string, C3HotkeyDefinition> BuildIndex(IReadOnlyList<C3HotkeyDefinition> definitions)
        {
            var result = new Dictionary<string, C3HotkeyDefinition>(StringComparer.Ordinal);
            foreach (C3HotkeyDefinition definition in definitions) result.Add(definition.Id, definition);
            return result;
        }

        private void LoadBindings()
        {
            C3HotkeyBinding[] source = settings.Current.Hotkeys;
            if (ReferenceEquals(source, loaded)) return;
            bindings = C3HotkeyBindings.Decode(source);
            releaseKeys.Clear();
            loaded = source;
        }

        // A build command (build:<nation>/<object>) binds the building
        // hotkey its object's name ends in, as the original's actions name a
        // building by %nat% or %com% and its own part.
        internal C3HotkeyDefinition? CommandBinding(string? id, string hotkeyId,
            IReadOnlyList<C3HotkeyDefinition>? buildingHotkeys)
        {
            if (hotkeyId.Length > 0) return Find(hotkeyId);
            if (id == null) return null;
            if (id.StartsWith("build:", StringComparison.Ordinal))
            {
                foreach (C3HotkeyDefinition definition in buildingHotkeys ?? Array.Empty<C3HotkeyDefinition>())
                    if (definition.Id.StartsWith("build:", StringComparison.Ordinal) &&
                        id.AsSpan().EndsWith(definition.Id.AsSpan("build:".Length), StringComparison.OrdinalIgnoreCase))
                        return definition;
                return null;
            }
            return Find(id switch
            {
                "unit:cancelguard" => "unit:guard",
                "mine-unload-all" or "ferry-unload-all" => "unit:unloadall",
                _ => id
            });
        }

        private C3HotkeyDefinition? Find(string id) =>
            definitions.TryGetValue(id, out C3HotkeyDefinition? definition) ? definition : null;

        public string Hint(string id) => Find(id) is { } definition ? Hint(definition) : string.Empty;

        // The chord the player bound to a hotkey (its primary, else its
        // alternative), or null for none.
        public C3HotkeyChord? Chord(string id)
        {
            if (Find(id) is not { } definition) return null;
            LoadBindings();
            C3HotkeyChord primary = bindings.Get(definition);
            if (primary.Key != Key.None) return primary;
            C3HotkeyChord alternative = bindings.Get(definition, true);
            return alternative.Key != Key.None ? alternative : null;
        }

        internal string Hint(C3HotkeyDefinition definition)
        {
            LoadBindings();
            C3KeyboardLayout keys = Layout(Keyboard.current);
            string primary = Text(bindings.Get(definition), keys, "+");
            string alternative = Text(bindings.Get(definition, true), keys, "+");
            return primary.Length == 0 ? alternative : alternative.Length == 0 ? primary : primary + " / " + alternative;
        }

        private static readonly Regex KeyPlaceholder = new("%key:([a-z0-9_]+:[a-z0-9_]+)%", RegexOptions.CultureInvariant);

        // The hotkeys a text names as %key:<hotkey id>%.
        public static IEnumerable<string> NamedKeys(string text)
        {
            foreach (Match match in KeyPlaceholder.Matches(text)) yield return match.Groups[1].Value;
        }

        // The text with each %key:<hotkey id>% replaced by the hotkey's
        // binding, its primary chord or else its alternative, as Name writes
        // it. Null when a hotkey it names is unbound or unknown: a text that
        // teaches a key nobody can press is left out.
        public string? WithKeys(string text)
        {
            if (text.IndexOf("%key:", StringComparison.Ordinal) < 0) return text;
            LoadBindings();
            bool unbound = false;
            string result = KeyPlaceholder.Replace(text, match =>
            {
                if (Find(match.Groups[1].Value) is { } definition)
                {
                    C3HotkeyChord chord = bindings.Get(definition);
                    if (chord.Key == Key.None) chord = bindings.Get(definition, true);
                    if (chord.Key != Key.None) return Name(chord);
                }
                unbound = true;
                return match.Value;
            });
            return unbound ? null : result;
        }

        // A chord as the hotkey settings write it, its key as the current
        // layout names it (C3KeyboardLayout.Name).
        public string Name(C3HotkeyChord chord) => Text(chord, Layout(Keyboard.current), " + ");

        public static string Text(C3HotkeyChord chord, C3KeyboardLayout layout, string separator)
        {
            if (chord.Key == Key.None) return string.Empty;
            var parts = new List<string>(5);
            if (chord.Command) parts.Add("Cmd");
            if (chord.Control) parts.Add("Ctrl");
            if (chord.Alt) parts.Add("Alt");
            if (chord.Shift) parts.Add("Shift");
            parts.Add(layout.Name(chord.Key));
            return string.Join(separator, parts);
        }

        // anyShift: the chord fires with Shift held too, as the original's
        // spectator view switch does. anyControl keeps chat's ally modifier.
        public bool Pressed(string id, bool anyShift = false, bool anyControl = false) =>
            Find(id) is { } definition && Pressed(definition, anyShift, anyControl);

        internal bool Pressed(C3HotkeyDefinition definition, bool anyShift = false, bool anyControl = false)
        {
            // Not anyKey.wasPressedThisFrame: with a modifier already held,
            // anyKey stays pressed and a chord's key never counts as a press.
            Keyboard keyboard = Keyboard.current;
            if (keyboard == null) return false;
            LoadBindings();
            bool pressed = Pressed(bindings.Get(definition), keyboard, anyShift, anyControl) ||
                Pressed(bindings.Get(definition, true), keyboard, anyShift, anyControl);
            if (pressed) firedFrame = Time.frameCount;
            return pressed;
        }

        private bool Pressed(C3HotkeyChord chord, Keyboard keyboard, bool anyShift = false, bool anyControl = false) =>
            chord.Key != Key.None && chord.Command == C3ControlKey.CommandHeld(keyboard, MacOS) &&
            (chord.Control == keyboard.ctrlKey.isPressed || anyControl && !chord.Control) &&
            chord.Alt == keyboard.altKey.isPressed && (chord.Shift == keyboard.shiftKey.isPressed || anyShift && !chord.Shift) &&
            keyboard[Layout(keyboard).Physical(chord.Key)].wasPressedThisFrame;

        // The original game menu fires on release; screenshots fire on press.
        public bool Released(string id)
        {
            Keyboard keyboard = Keyboard.current;
            if (keyboard == null || Find(id) is not { } definition) return false;
            LoadBindings();
            C3HotkeyChord primary = bindings.Get(definition);
            C3HotkeyChord alternative = bindings.Get(definition, true);
            if (Pressed(primary, keyboard)) releaseKeys[id] = Layout(keyboard).Physical(primary.Key);
            else if (Pressed(alternative, keyboard)) releaseKeys[id] = Layout(keyboard).Physical(alternative.Key);
            if (!releaseKeys.TryGetValue(id, out Key key) || !keyboard[key].wasReleasedThisFrame) return false;
            releaseKeys.Remove(id);
            firedFrame = Time.frameCount;
            return true;
        }

        // Camera keys act while held. Shift stays free for the fast modifier,
        // as the original registers them ignoring Shift; Ctrl, Alt and
        // Command must match, so a command chord never pans. A command that fired this
        // frame keeps camera keys still for the rest of it.
        public bool Held(string id, Keyboard keyboard) => !FiredThisFrame && HeldThroughCommands(id, keyboard);

        // Held even on a frame a command fired: a hold key whose modifier
        // the command's chord shares stays down through it.
        public bool HeldThroughCommands(string id, Keyboard keyboard)
        {
            if (Find(id) is not { } definition) return false;
            LoadBindings();
            return Held(bindings.Get(definition), keyboard) || Held(bindings.Get(definition, true), keyboard);
        }

        private bool Held(C3HotkeyChord chord, Keyboard keyboard) => chord.Key switch
        {
            Key.None => false,
            // A modifier alone is down whatever else is.
            Key.LeftAlt => keyboard.altKey.isPressed,
            Key.LeftCtrl => keyboard.ctrlKey.isPressed,
            Key.LeftShift => keyboard.shiftKey.isPressed,
            _ => HeldChord(chord, keyboard)
        };

        private bool HeldChord(C3HotkeyChord chord, Keyboard keyboard) =>
            chord.Command == C3ControlKey.CommandHeld(keyboard, MacOS) &&
            chord.Control == keyboard.ctrlKey.isPressed &&
            chord.Alt == keyboard.altKey.isPressed && (!chord.Shift || keyboard.shiftKey.isPressed) &&
            keyboard[Layout(keyboard).Physical(chord.Key)].isPressed;
    }
}
