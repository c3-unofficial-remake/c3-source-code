// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Lua;
using C3Objects;
using C3Presentation;
using C3UI.Controls.UnitControl;
using C3UI.Screens.UnitControl;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;

namespace C3Scripting
{
    // A cell of the HUD's command panel as the player sees it: its command,
    // whether it takes a press, the queue and count its badges show ("" for
    // none, "∞" for a repeating queue) and the hotkey its hint names.
    [C3LuaRecord]
    internal sealed class C3ScriptCell
    {
        public string Id = string.Empty;
        public bool Enabled;
        public string Queue = string.Empty;
        public string Count = string.Empty;
        public string Shortcut = string.Empty;
    }

    // How hud.press and ui.press click: the right or middle button
    // instead of the left, the modifiers held, and how many clicks (1 when
    // left out).
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptPress
    {
        public bool Right;
        public bool Middle;
        public bool Ctrl;
        public bool Shift;
        public bool Alt;
        public int? Clicks;
    }

    // A stat of the selection panel's first row as it shows: its icon,
    // its text, and whether it shows at all.
    [C3LuaRecord]
    internal sealed class C3ScriptHudStat
    {
        public string Icon = string.Empty;
        public string Text = string.Empty;
        public bool Visible;
    }

    // The HUD's status line: population, housing, and the idle peasants
    // and mines its buttons count.
    [C3LuaRecord]
    internal sealed class C3ScriptHudStatus
    {
        public int Population;
        public int Housing;
        public int IdlePeasants;
        public int IdleMines;
    }

    // A line of the HUD's notification feed as it shows: its text, the
    // log message it tells (client.enums.LogMessage, None for a line of
    // no message), whether a click on it takes the camera to a place, and
    // the selector ui.press and ui.where find it by while it shows.
    [C3LuaRecord]
    internal sealed class C3ScriptHudNotice
    {
        public string Text = string.Empty;
        public C3World.C3LogMessage Message;
        public bool Place;
        public string Selector = string.Empty;
    }

    internal sealed partial class C3ClientScripts
    {
        private C3InputFlowDriver? input;
        private readonly HashSet<Key> held = new();

        private UnitControlView Hud => view.Hud() is { } shown && shown != null && shown.presenter != null
            ? shown
            : throw new C3LuaException("This match shows no HUD.");

        // The command panel's cells the player sees, in panel order.
        [C3ScriptFunction("hud.cells")]
        private List<C3ScriptCell> Cells()
        {
            UnitControlView view = Hud;
            UnitControlPresenter presenter = view.presenter!;
            var answer = new List<C3ScriptCell>();
            IReadOnlyList<UnitControlCommandState> commands = view.State.Commands;
            for (int index = 0; index < commands.Count; index++)
            {
                UnitControlCommandState command = commands[index];
                int cell = presenter.CellOf(index);
                if (!command.Visible || command.Id is not { Length: > 0 } id || cell < 0 || cell >= presenter.cellSlots.Count) continue;
                C3CommandSlot slot = presenter.cellSlots[cell];
                answer.Add(new C3ScriptCell
                {
                    Id = id, Enabled = command.Enabled, Queue = slot.Queue, Count = slot.Count, Shortcut = command.Shortcut ?? string.Empty
                });
            }
            return answer;
        }

        // Presses the panel's cell of that command as a click on it does
        // (the middle button adds it to the plan queue): nil when it took
        // the press, else why not.
        [C3ScriptFunction("hud.press")]
        private string? Press(string id, C3ScriptPress? press)
        {
            Staged("hud.press");
            UnitControlView view = Hud;
            IReadOnlyList<UnitControlCommandState> commands = view.State.Commands;
            for (int index = 0; index < commands.Count; index++)
            {
                UnitControlCommandState command = commands[index];
                if (command.Id != id || !command.Visible) continue;
                if (!command.Enabled || !command.Interactive) return $"the {id} cell is disabled";
                EventModifiers modifiers = (press?.Ctrl == true ? EventModifiers.Control : EventModifiers.None) |
                                           (press?.Shift == true ? EventModifiers.Shift : EventModifiers.None) |
                                           (press?.Alt == true ? EventModifiers.Alt : EventModifiers.None);
                if (press?.Middle == true)
                {
                    int cell = view.presenter!.CellOf(index);
                    if (cell < 0 || cell >= view.presenter.cellSlots.Count) return $"the panel shows no {id} cell";
                    return C3UI.Scripting.C3UiQuery.Press(view.presenter.cellSlots[cell], $"the {id} cell", 2, modifiers, press.Clicks ?? 1);
                }
                view.presenter!.ActivateSlot(index, new UnitControlCommandInput(press?.Right == true ? 1 : 0, modifiers, press?.Clicks ?? 1));
                return null;
            }
            return $"the panel shows no {id} cell";
        }

        // The notification feed's lines, oldest first: a press of one with a
        // place (ui.press of its selector) takes the camera there, selects
        // what it names and outlines its command, as a click does.
        [C3ScriptFunction("hud.notices")]
        private List<C3ScriptHudNotice> HudNotices()
        {
            var answer = new List<C3ScriptHudNotice>();
            if (Hud.hud?.Notifications is not { } feed) return answer;
            for (int index = 0; index < feed.Model.Count; index++)
            {
                ref readonly C3UI.Controls.Hud.C3NotificationFeedModel.Line line = ref feed.Model[index];
                answer.Add(new C3ScriptHudNotice
                {
                    Text = line.Text, Message = line.Message, Place = feed.Clickable && line.Place.HasValue,
                    Selector = C3UI.Scripting.C3UiQuery.DataSelector(C3UI.Controls.Hud.C3HudNotifications.LineData(line.Serial), "notices")
                });
            }
            return answer;
        }

        // The selection panel's first row of stats, in order.
        [C3ScriptFunction("hud.stats")]
        private List<C3ScriptHudStat> Stats()
        {
            var answer = new List<C3ScriptHudStat>();
            foreach (UnitControlStatState stat in Hud.State.PrimaryStats)
                answer.Add(new C3ScriptHudStat { Icon = stat.Icon, Text = stat.Value, Visible = stat.Visible });
            return answer;
        }

        // The selection panel's "inside" line as it shows (a ferry's
        // passengers, a mine's workers), "" where it shows none.
        [C3ScriptFunction("hud.inside")]
        private string Inside() => Hud.State.Inside ?? string.Empty;

        // The HUD's status line as it reads now.
        [C3ScriptFunction("hud.status")]
        private C3ScriptHudStatus Status()
        {
            _ = Hud;
            Entities.CompleteAllTrackedJobs();
            HudStatusState status = Client.World.GetExistingSystemManaged<C3SelectionUiSystem>().HudStatus();
            return new C3ScriptHudStatus
            {
                Population = status.Population, Housing = status.Housing, IdlePeasants = status.IdlePeasants, IdleMines = status.IdleMines
            };
        }

        // Holds a key down on the game's virtual keyboard, as a player's
        // key does, beside those held already: an Input System key name
        // (H, LeftCtrl, Digit1, Escape). The game reads it from its next frame.
        [C3ScriptFunction("input.hold")]
        private void Hold(string key)
        {
            Staged("input.hold");
            if (!Enum.TryParse(key, ignoreCase: true, out Key named) || named is Key.None or Key.IMESelected)
                throw new C3LuaException($"input.hold: no key is named {key}.");
            held.Add(named);
            Driver().Keys(new List<Key>(held).ToArray());
        }

        // Releases one key input.hold holds.
        [C3ScriptFunction("input.lift")]
        private void Lift(string key)
        {
            if (!Enum.TryParse(key, ignoreCase: true, out Key named) || !held.Remove(named)) return;
            Driver().Keys(new List<Key>(held).ToArray());
        }

        // Releases every key input.hold holds.
        [C3ScriptFunction("input.release")]
        internal void Release()
        {
            if (held.Count == 0) return;
            held.Clear();
            Driver().Keys();
        }

        // Where the virtual mouse holds a button down, if it does.
        private Vector2? pressedAt;

        // Lets go of every key and mouse button the script holds, as a
        // paused or failed script must: the player gets their input back.
        internal void ReleaseInput()
        {
            if (held.Count > 0)
            {
                held.Clear();
                Driver().Keys();
            }
            if (pressedAt is { } at) Driver().Pointer(at);
            pressedAt = null;
        }

        // The process's virtual input, the test's where it drives one.
        private C3InputFlowDriver Driver()
        {
            C3Runtime.C3Process game = process ?? throw new C3LuaException("This runtime has no input.");
            return game.InputFlow ?? (input ??= new C3InputFlowDriver(game));
        }

        // Captures the screen as the player sees it, the interface included,
        // into name.png in the user's screenshots folder. Waits until it is
        // written and answers its path; nil where the match shows no frame.
        [C3ScriptFunction("capture")]
        private Task<string?> Capture(string name, CancellationToken cancellationToken)
        {
            Staged("capture");
            return Shoot(name, cancellationToken);
        }

        // A capture with the camera moved first to look at the point, where
        // the match shows a camera.
        [C3ScriptFunction("capture")]
        private Task<string?> Capture(string name, float2 at, CancellationToken cancellationToken)
        {
            Staged("capture");
            if (view.Rig() is { } controller && controller != null) Center(at);
            return Shoot(name, cancellationToken);
        }

        private async Task<string?> Shoot(string name, CancellationToken cancellationToken)
        {
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
                throw new C3LuaException($"capture: {name} is no file name.");
            if (view.Capture != null) return await view.Capture(name, cancellationToken);
            if (view.Rig() is not { } controller || controller == null || !controller.TryGetComponent(out Camera screen)) return null;
            string folder = process!.UserData.Screenshots;
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, name + ".png");
            await C3Screenshots.Capture(screen, includeInterface: true, path, cancellationToken);
            return path;
        }
    }
}
