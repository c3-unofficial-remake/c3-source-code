// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using C3Runtime;
using UnityEngine.InputSystem;

namespace C3UI
{
    // A hotkey binds a letter as the keyboard's layout writes it, as the
    // original reads the system's key codes: on a German layout Z is the key
    // labelled Z, on a French one A is the key labelled A. A layout without
    // Latin letters (Cyrillic, Greek) keeps each letter where a US keyboard
    // has it, as the system's key codes do there. Digits and every other key
    // stay where they are on any layout, and show the layout's label. A key
    // a letter moved off (the French M's place) binds as the key whose place
    // that letter took, so every key still binds and reads back as itself.
    public sealed class C3KeyboardLayout
    {
        private static readonly int KeyCount = Enum.GetValues(typeof(Key)).Cast<int>().Max() + 1;

        public static readonly C3KeyboardLayout Us = Read(_ => null);

        // Fixed once read, so the US layout is one shared instance.
        private readonly Func<Key, string?> label;
        private readonly ReadOnlyCollection<Key> physical;
        private readonly ReadOnlyCollection<Key> bound;

        private C3KeyboardLayout(Func<Key, string?> label, Key[] physical, Key[] bound)
        {
            this.label = label;
            this.physical = Array.AsReadOnly(physical);
            this.bound = Array.AsReadOnly(bound);
        }

        private static Key[] Identity()
        {
            var keys = new Key[KeyCount];
            for (int index = 0; index < keys.Length; index++) keys[index] = (Key)index;
            return keys;
        }

        // The keys a layout may put a letter on.
        private static IEnumerable<Key> Printable()
        {
            for (Key key = Key.Backquote; key <= Key.Z; key++) yield return key;
            for (Key key = Key.OEM1; key <= Key.OEM5; key++) yield return key;
        }

        // label: a key's text on the layout, by its US place; null or
        // empty when the layout names none.
        public static C3KeyboardLayout Read(Func<Key, string?> label)
        {
            Key[] physical = Identity(), bound = Identity();
            var at = new Dictionary<Key, Key>();
            var used = new HashSet<Key>();
            foreach (Key key in Printable())
                if (Letter(label(key)) is { } letter && !at.ContainsKey(letter) && used.Add(key))
                    at[letter] = key;
            var unplaced = new List<Key>();
            for (Key letter = Key.A; letter <= Key.Z; letter++)
            {
                if (at.ContainsKey(letter)) continue;
                if (used.Add(letter)) at[letter] = letter;
                else unplaced.Add(letter);
            }
            var freed = new Queue<Key>();
            for (Key letter = Key.A; letter <= Key.Z; letter++)
                if (!used.Contains(letter)) freed.Enqueue(letter);
            foreach (Key key in used.Where(key => key is < Key.A or > Key.Z).OrderBy(key => key).Concat(unplaced))
                at[key] = freed.Dequeue();
            foreach (KeyValuePair<Key, Key> pair in at)
            {
                physical[(int)pair.Key] = pair.Value;
                bound[(int)pair.Value] = pair.Key;
            }
            return new C3KeyboardLayout(label, physical, bound);
        }

        private static Key? Letter(string? text)
        {
            if (text is not { Length: 1 }) return null;
            char upper = char.ToUpperInvariant(text[0]);
            if (upper is < 'A' or > 'Z') return null;
            return Key.A + (upper - 'A');
        }

        // The key to read for a bound one.
        public Key Physical(Key key) => physical[(int)key];

        // The key to bind for one pressed.
        public Key Binding(Key key) => bound[(int)key];

        // A bound key as the player finds it: a letter as itself, a digit as
        // its number, another key as the layout labels its place where that
        // is a character.
        public string Name(Key key)
        {
            if (key is (>= Key.Backquote and <= Key.Equals) or (>= Key.OEM1 and <= Key.OEM5) &&
                label(Physical(key)) is { Length: 1 } text && !char.IsWhiteSpace(text[0]))
                return text.ToUpperInvariant();
            return new C3HotkeyChord(key).ToString();
        }
    }
}
