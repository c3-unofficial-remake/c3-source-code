// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine.InputSystem;

namespace C3Runtime
{
    [Serializable]
    public struct C3HotkeyChord
    {
        public Key Key;
        public bool Control, Alt, Shift;
        // macOS's Command, a modifier of its own there; never set elsewhere.
        // Settings saved without it decode as false.
        public bool Command;

        public C3HotkeyChord(Key key, bool control = false, bool alt = false, bool shift = false, bool command = false)
        {
            Key = key;
            Control = control;
            Alt = alt;
            Shift = shift;
            Command = command;
        }

        // A modifier bound alone: its left key stands for either side.
        public static bool IsLone(Key key) => key is Key.LeftAlt or Key.LeftCtrl or Key.LeftShift;

        public override string ToString()
        {
            if (Key == Key.None) return string.Empty;
            string key = Key switch
            {
                Key.Backquote => "`",
                Key.UpArrow => "Up",
                Key.DownArrow => "Down",
                Key.LeftArrow => "Left",
                Key.RightArrow => "Right",
                Key.PageUp => "PgUp",
                Key.PageDown => "PgDn",
                >= Key.Digit1 and <= Key.Digit0 => Key == Key.Digit0 ? "0" : ((int)(Key - Key.Digit1) + 1).ToString(),
                >= Key.Numpad0 and <= Key.Numpad9 => "Num " + (int)(Key - Key.Numpad0),
                Key.NumpadPlus => "Num +",
                Key.NumpadMinus => "Num -",
                Key.NumpadMultiply => "Num *",
                Key.NumpadDivide => "Num /",
                Key.NumpadPeriod => "Num .",
                Key.NumpadEnter => "Num Enter",
                Key.NumpadEquals => "Num =",
                Key.Minus => "-",
                Key.Equals => "=",
                Key.LeftAlt => "Alt",
                Key.LeftCtrl => "Ctrl",
                Key.LeftShift => "Shift",
                _ => Key.ToString()
            };
            return (Command ? "Cmd+" : "") + (Control ? "Ctrl+" : "") + (Alt ? "Alt+" : "") + (Shift ? "Shift+" : "") + key;
        }
    }

    public sealed class C3HotkeyDefinition
    {
        public C3HotkeyDefinition(string id, string category, string title, C3HotkeyChord primary,
            C3HotkeyChord alternative = default, bool hold = false, string? group = null)
        {
            Hold = hold;
            Group = group;
            Id = id;
            Category = category;
            Title = title;
            Primary = primary;
            Alternative = alternative;
        }
        public string Id { get; }
        public string Category { get; }
        public string Title { get; }
        public C3HotkeyChord Primary { get; }
        public C3HotkeyChord Alternative { get; }
        // Read only while held, never as a press: it may be a modifier alone
        // (C3HotkeyChord.Lone), which leaves every chord with that modifier
        // working.
        public bool Hold { get; }
        // The definitions of one group share one binding, and the settings
        // list them as the group's first, named by the group.
        public string? Group { get; }
        public string TextKey => Id switch
        {
            "unit:attackmove" => "settings.text.hotkey.unitattack",
            "unit:hold" => "settings.text.hotkey.unitstandground",
            "unit:release" => "settings.text.hotkey.unitnostandground",
            "unit:guard" => "settings.text.hotkey.unitguard",
            "select:sametype" => "settings.text.hotkey.selectunitsofsametype",
            "select:addsametype" => "settings.text.hotkey.selectaddunitsofsametype",
            "select:allsametype" => "settings.text.hotkey.selectallunitsofsametype",
            "select:addallsametype" => "settings.text.hotkey.selectaddallunitsofsametype",
            _ when Group != null => "settings.text.hotkey.build" + Group,
            "unit:patrol" => "ui.hotkeys.action.unit.patrol",
            "unit:reseed" => "ui.hotkeys.action.unit.reseed",
            "unit:upgrademine" => "ui.hotkeys.action.unit.upgrademine",
            "unit:upgrademill" => "ui.hotkeys.action.unit.upgrademill",
            "game:pause" => "text.pause",
            _ when Id.StartsWith("spectator:", StringComparison.Ordinal) => $"ui.hotkeys.action.{Id.Replace(':', '.')}",
            "interface:gamemenu" or "interface:screenshotfull" or "interface:screenshot" or
                "interface:cheats" or "interface:quicksave" or "interface:fog" or
                "interface:fullscreen" or "interface:badges" or "interface:ping" => $"ui.hotkeys.action.{Id.Replace(':', '.')}",
            "interface:chat" => "ui.hotkeys.reserved.chat",
            _ when Id.StartsWith("camera:", StringComparison.Ordinal) => $"ui.hotkeys.action.{Id.Replace(':', '.')}",
            _ => "settings.text.hotkey." + Id.Replace(":", "")
        };
    }

    // A key the game reads itself, outside the bindings: a binding on it would
    // fire both, so the hotkey settings name it as a conflict.
    public sealed class C3ReservedKey
    {
        public C3ReservedKey(Key key, string textKey, string title, bool readsAlt = true)
        {
            Key = key;
            TextKey = textKey;
            Title = title;
            ReadsAlt = readsAlt;
        }

        public Key Key { get; }
        public string TextKey { get; }
        public string Title { get; }
        // The game reads the key with Alt held too.
        public bool ReadsAlt { get; }

        public bool Blocks(C3HotkeyChord chord) => chord.Key == Key && (ReadsAlt || !chord.Alt);
    }

    // The original's hotkeys, plus its fixed camera keys. Contexts
    // deliberately share keys (buildings, units and squads); selection and
    // camera shortcuts are global.
    public static class C3Hotkeys
    {
        // spectator:watch1..16, by the playing country's position.
        public static readonly IReadOnlyList<string> SpectatorWatch =
            Enumerable.Range(1, 16).Select(number => "spectator:watch" + number).ToArray();

        public static IReadOnlyList<C3HotkeyDefinition> Definitions { get; } = WithBuildings(Array.Empty<C3BuildingHotkey>());

        // The definitions of a definition's group, or the definition alone.
        public static IEnumerable<C3HotkeyDefinition> Sharing(C3HotkeyDefinition definition,
            IReadOnlyList<C3HotkeyDefinition>? definitions = null) =>
            definition.Group == null ? new[] { definition }
                : (definitions ?? Definitions).Where(other => other.Id.StartsWith("build:", StringComparison.Ordinal) &&
                    other.Group == definition.Group);

        // Commands that never show on one panel: a mine's and a mill's
        // upgrades may hold one key and still bind apart.
        public static bool MayShareKey(C3HotkeyDefinition definition, C3HotkeyDefinition other) =>
            definition.Id is "unit:upgrademine" or "unit:upgrademill" &&
            other.Id is "unit:upgrademine" or "unit:upgrademill";

        // Two definitions that may not hold one chord: global ones clash with
        // all, the rest within their category, apart from a group's shared
        // binding, commands that never share a panel and two hold keys, which
        // are only read as held and never fire.
        public static bool Conflict(C3HotkeyDefinition definition, C3HotkeyDefinition other) =>
            definition != other && !(definition.Hold && other.Hold) &&
            (Global(definition) || Global(other) || definition.Category == other.Category) &&
            (definition.Group == null || definition.Group != other.Group) &&
            !MayShareKey(definition, other);

        private static bool Global(C3HotkeyDefinition definition) =>
            definition.Category is "selection" or "camera" or "interface";

        // The fixed keys of C3SelectionSystem (control groups: a digit, alone
        // or with Ctrl, Shift or Ctrl+Shift; it ignores digits while Alt is
        // held),
        // C3DebugOverlay (F3), UnitControlView (F6 hides the interface),
        // C3FormationCommandController (Delete) and C3UIHost
        // (- and + step the speed). Escape and Backspace cancel and clear a
        // capture. Everything else the game reads is a definition above.
        public static readonly IReadOnlyList<C3ReservedKey> Reserved = CreateReserved();

        private static IReadOnlyList<C3ReservedKey> CreateReserved()
        {
            var result = new List<C3ReservedKey>();
            for (Key digit = Key.Digit1; digit <= Key.Digit0; digit++)
                result.Add(new C3ReservedKey(digit, "ui.hotkeys.reserved.groups", "Control groups", readsAlt: false));
            result.Add(new C3ReservedKey(Key.F3, "ui.hotkeys.reserved.debug", "Debug window"));
            result.Add(new C3ReservedKey(Key.F6, "ui.hotkeys.reserved.hud", "Hide interface"));
            result.Add(new C3ReservedKey(Key.Delete, "ui.hotkeys.reserved.delete", "Delete selection"));
            foreach (Key speed in new[] { Key.Minus, Key.Equals, Key.NumpadMinus, Key.NumpadPlus })
                result.Add(new C3ReservedKey(speed, "ui.hotkeys.reserved.speed", "Game speed"));
            return result.AsReadOnly();
        }

        public static IReadOnlyList<C3HotkeyDefinition> WithBuildings(IReadOnlyList<C3BuildingHotkey> buildings)
        {
            var result = new List<C3HotkeyDefinition>();
            void Add(string id, string category, string title, Key key, bool ctrl = false,
                bool alt = false, bool shift = false, C3HotkeyChord alternative = default, bool hold = false,
                string? group = null) =>
                result.Add(new C3HotkeyDefinition(id, category, title,
                    new C3HotkeyChord(key, ctrl, alt, shift), alternative, hold, group));
            Add("select:allunits", "selection", "All units", Key.A, ctrl: true);
            Add("select:militaryunits", "selection", "Military units", Key.A, ctrl: true, alt: true,
                alternative: new C3HotkeyChord(Key.A, control: true, shift: true));
            Add("select:allbuildings", "selection", "All buildings", Key.B, ctrl: true);
            Add("select:allships", "selection", "All ships", Key.Q, ctrl: true);
            Add("select:idlepeasants", "selection", "Idle peasants", Key.P, ctrl: true,
                alternative: new C3HotkeyChord(Key.Backquote));
            Add("select:allpeasants", "selection", "All peasants", Key.Backquote, ctrl: true);
            Add("select:idlemines", "selection", "Idle mines", Key.M, ctrl: true);
            Add("select:sametype", "selection", "Same type on screen", Key.Z);
            Add("select:addsametype", "selection", "Add same type on screen", Key.Z, shift: true);
            Add("select:allsametype", "selection", "Same type on map", Key.Z, ctrl: true);
            Add("select:addallsametype", "selection", "Add same type on map", Key.Z, ctrl: true, shift: true);
            Add("camera:panup", "camera", "Move forward", Key.UpArrow);
            Add("camera:pandown", "camera", "Move back", Key.DownArrow);
            Add("camera:panleft", "camera", "Move left", Key.LeftArrow);
            Add("camera:panright", "camera", "Move right", Key.RightArrow);
            Add("camera:zoomin", "camera", "Zoom in", Key.PageDown);
            Add("camera:zoomout", "camera", "Zoom out", Key.PageUp);
            Add("camera:raise", "camera", "Raise", Key.None);
            Add("camera:lower", "camera", "Lower", Key.None);
            Add("camera:rotateleft", "camera", "Rotate left", Key.None);
            Add("camera:rotateright", "camera", "Rotate right", Key.None);
            Add("camera:base", "camera", "Return to base", Key.Home);
            Add("camera:baseoverview", "camera", "Base overview", Key.Home, ctrl: true);
            Add("camera:reset", "camera", "Reset view", Key.End);
            Add("camera:selection", "camera", "Centre on selection", Key.Space);
            Add("camera:event", "camera", "Jump to last event", Key.Space, ctrl: true);
            Add("camera:photo", "camera", "Photo mode", Key.F7);
            Add("unit:stop", "commands", "Stop", Key.S, ctrl: true);
            Add("unit:patrol", "commands", "Patrol", Key.P);
            Add("unit:attackpoint", "commands", "Fire at ground", Key.R);
            Add("unit:attackmove", "commands", "Attack move", Key.A);
            Add("unit:hold", "commands", "Hold position", Key.S);
            Add("unit:release", "commands", "Release position", Key.C);
            Add("unit:guard", "commands", "Guard / cancel guard", Key.G);
            Add("unit:enableattack", "commands", "Enable attack", Key.E);
            Add("unit:disableattack", "commands", "Disable attack", Key.D);
            Add("unit:unloadall", "commands", "Unload all units", Key.U);
            Add("unit:reseed", "commands", "Reseed", Key.X);
            Add("unit:upgrademine", "commands", "Upgrade mine", Key.V);
            Add("unit:upgrademill", "commands", "Upgrade mill", Key.V);
            Add("squad:fill", "commands", "Fill squad", Key.F);
            Add("squad:disband", "commands", "Disband squad", Key.None);
            Add("squad:rank", "commands", "Rank", Key.J);
            Add("squad:column", "commands", "Column", Key.K);
            Add("squad:square", "commands", "Square", Key.L);
            foreach (C3BuildingHotkey building in buildings)
                Add("build:" + building.Building, "construction", building.Building, building.Key, group: building.Group);
            Add("interface:minimap", "camera", "Minimap", Key.M, alt: true);
            Add("interface:cheats", "interface", "Cheats", Key.F8);
            Add("interface:chat", "interface", "Chat", Key.Enter,
                alternative: new C3HotkeyChord(Key.NumpadEnter));
            Add("interface:quicksave", "interface", "Quick save", Key.F5);
            Add("interface:gamemenu", "interface", "Game menu", Key.F10);
            Add("interface:players", "interface", "Players overlay", Key.Tab);
            Add("interface:screenshotfull", "interface", "Screenshot with interface", Key.PrintScreen);
            Add("interface:screenshot", "interface", "Screenshot without interface", Key.PrintScreen, alt: true,
                alternative: new C3HotkeyChord(Key.P, control: true, alt: true));
            Add("interface:fog", "interface", "Spectator fog of war", Key.F, ctrl: true);
            // The original binds Q; its settings list hides the row, and so
            // does ours.
            Add("interface:viewcollision", "interface", "Occupied cells", Key.Q);
            // Alt alone: Alt+MMB orbit, Alt+Enter, Alt+digits and Alt+click
            // read Alt as a modifier and keep working; the badges only show
            // or hide while it is down.
            Add("interface:badges", "interface", "Hold to toggle world badges", Key.LeftAlt, hold: true);
            // Alt is the communication modifier: with it a left click on the
            // ground, the minimap or a unit control cell pings.
            Add("interface:ping", "interface", "Hold to ping allies", Key.LeftAlt, hold: true);
            // Unity's own Alt+Enter is off (allowFullscreenSwitch): its Wayland
            // switch keeps the window's size, so both keys share C3's path.
            Add("interface:fullscreen", "interface", "Fullscreen", Key.F11,
                alternative: new C3HotkeyChord(Key.Enter, alt: true));
            // The original's 'Pause' or Ctrl+Shift+P.
            Add("game:pause", "interface", "Pause", Key.Pause,
                alternative: new C3HotkeyChord(Key.P, control: true, shift: true));
            // The N-th country that plays, in slot order. The original binds
            // 1..11 (numpad 1..9, 0, *) and Alt+1..8; we extend Alt+9/0 for
            // 9..10 and keep 12..16 unbound by default (rebindable).
            for (int number = 1; number <= 16; number++)
            {
                Key numpad = number switch
                {
                    <= 9 => Key.Numpad1 + (number - 1),
                    10 => Key.Numpad0,
                    11 => Key.NumpadMultiply,
                    _ => Key.None
                };
                C3HotkeyChord alternative = number switch
                {
                    <= 9 => new C3HotkeyChord(Key.Digit1 + (number - 1), alt: true),
                    10 => new C3HotkeyChord(Key.Digit0, alt: true),
                    _ => default
                };
                Add(SpectatorWatch[number - 1], "spectator", $"Watch country {number}", numpad, alternative: alternative);
            }
            // The original has no key for the all-seeing view.
            Add("spectator:everyone", "spectator", "Watch everyone", Key.Backquote, alt: true);
            Add("spectator:replaywindow", "spectator", "Replay window", Key.F9);
            return result.AsReadOnly();
        }
    }

    [Serializable]
    public struct C3HotkeyBinding
    {
        public string Id;
        public C3HotkeyChord Primary, Alternative;
    }

    public sealed class C3HotkeyBindings
    {
        private readonly Dictionary<string, C3HotkeyBinding> overrides = new(StringComparer.Ordinal);

        public C3HotkeyChord Get(C3HotkeyDefinition definition, bool alternative = false) =>
            overrides.TryGetValue(definition.Id, out C3HotkeyBinding entry)
                ? alternative ? entry.Alternative : entry.Primary
                : alternative ? definition.Alternative : definition.Primary;

        public void Set(C3HotkeyDefinition definition, C3HotkeyChord chord, bool alternative = false,
            IReadOnlyList<C3HotkeyDefinition>? definitions = null)
        {
            foreach (C3HotkeyDefinition shared in C3Hotkeys.Sharing(definition, definitions)) SetEntry(shared, chord, alternative);
        }

        private void SetEntry(C3HotkeyDefinition definition, C3HotkeyChord chord, bool alternative)
        {
            var entry = new C3HotkeyBinding { Id = definition.Id, Primary = Get(definition), Alternative = Get(definition, true) };
            if (alternative) entry.Alternative = chord;
            else entry.Primary = chord;
            if (entry.Primary.Equals(definition.Primary) && entry.Alternative.Equals(definition.Alternative))
                overrides.Remove(definition.Id);
            else overrides[definition.Id] = entry;
        }

        public void Reset(C3HotkeyDefinition definition, IReadOnlyList<C3HotkeyDefinition>? definitions = null)
        {
            foreach (C3HotkeyDefinition shared in C3Hotkeys.Sharing(definition, definitions)) overrides.Remove(shared.Id);
        }
        public C3HotkeyBinding[] Entries()
        {
            if (overrides.Count == 0) return Array.Empty<C3HotkeyBinding>();
            var entries = new List<C3HotkeyBinding>(overrides.Values);
            entries.Sort((left, right) => string.CompareOrdinal(left.Id, right.Id));
            return entries.ToArray();
        }

        public static C3HotkeyBindings Decode(C3HotkeyBinding[] entries)
        {
            var bindings = new C3HotkeyBindings();
            if (entries == null) return bindings;
            foreach (C3HotkeyBinding entry in entries)
            {
                bool hold = C3Hotkeys.Definitions.Any(definition => definition.Id == entry.Id && definition.Hold);
                if (string.IsNullOrEmpty(entry.Id) || !Valid(entry.Primary, hold) ||
                    !Valid(entry.Alternative, hold) || !bindings.overrides.TryAdd(entry.Id, entry))
                    throw new ArgumentException("Invalid hotkey binding.", nameof(entries));
            }
            // Settings outlive builds. New interface defaults must yield to
            // the player's saved primary and alternative chords, while explicit
            // interface bindings and intentional command/build overlaps stay intact.
            var reserved = new HashSet<C3HotkeyChord>();
            foreach (C3HotkeyBinding entry in entries)
            {
                if (entry.Primary.Key != Key.None) reserved.Add(entry.Primary);
                if (entry.Alternative.Key != Key.None) reserved.Add(entry.Alternative);
            }
            foreach (C3HotkeyDefinition definition in C3Hotkeys.Definitions)
            {
                if (bindings.overrides.ContainsKey(definition.Id)) continue;
                if (definition.Category == "interface")
                {
                    if (reserved.Contains(definition.Primary)) bindings.Set(definition, default);
                    if (reserved.Contains(definition.Alternative)) bindings.Set(definition, default, alternative: true);
                }
                // The upgrade keys came after settings were saved: their
                // default yields to a saved chord it would conflict with, as
                // the settings would refuse it. Older command defaults stay.
                else if (definition.Id is "unit:upgrademine" or "unit:upgrademill")
                {
                    if (SavedConflict(entries, definition, definition.Primary)) bindings.Set(definition, default);
                    if (SavedConflict(entries, definition, definition.Alternative)) bindings.Set(definition, default, alternative: true);
                }
            }
            return bindings;
        }

        private static bool SavedConflict(C3HotkeyBinding[] entries, C3HotkeyDefinition definition, C3HotkeyChord chord)
        {
            if (chord.Key == Key.None) return false;
            foreach (C3HotkeyBinding entry in entries)
            {
                if (!chord.Equals(entry.Primary) && !chord.Equals(entry.Alternative)) continue;
                C3HotkeyDefinition? saved = C3Hotkeys.Definitions.FirstOrDefault(item => item.Id == entry.Id);
                if (saved != null && C3Hotkeys.Conflict(definition, saved)) return true;
            }
            return false;
        }

        // A modifier key binds only alone, and only a held hotkey.
        private static bool Valid(C3HotkeyChord chord, bool hold) => Enum.IsDefined(typeof(Key), chord.Key) &&
            (C3HotkeyChord.IsLone(chord.Key)
                ? hold && !chord.Control && !chord.Alt && !chord.Shift && !chord.Command
                : chord.Key is not (Key.RightCtrl or Key.RightShift or Key.RightAlt));
    }

    // A building hotkey of the base game: the building's short id, its
    // default key and the group whose binding it shares, if any.
    public sealed class C3BuildingHotkey
    {
        public C3BuildingHotkey(string building, Key key, string? group)
        {
            Building = building;
            Key = key;
            Group = group;
        }

        public string Building { get; }
        public Key Key { get; }
        public string? Group { get; }
    }
}
