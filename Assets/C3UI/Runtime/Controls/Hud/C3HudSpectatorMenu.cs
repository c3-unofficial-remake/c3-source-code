// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // The spectator's menu bar at the screen's top left corner:
    // the menu bar's strip, as wide as its one title, Spectator, whose list
    // drops as the menu bar's do. Replay, named for what is watched, and
    // Players show or hide their windows; Free camera lets the viewer's
    // camera fly past the usual limits; Cameras and Record, a replay's only,
    // open the placed cameras and the video recorder.
    public sealed class C3HudSpectatorMenu : C3AppMenu
    {
        public C3HudSpectatorMenu() : base(C3Runtime.C3ControlKey.MacOS)
        {
            name = "replay-badge";
            AddToClassList("c3-hud-spectator-menu");
            Replay = new C3Button { name = "spectator-menu-replay", Size = C3ButtonSize.Plain };
            Replay.SetCaptionKey("ui.replay.title", "Replay");
            Replay.clicked += () => ReplayRequested?.Invoke();
            Players = new C3Button { name = "spectator-menu-players", Size = C3ButtonSize.Plain };
            Players.SetCaptionKey("internet.players", "Players");
            Players.clicked += () => PlayersRequested?.Invoke();
            FreeCamera = new C3Checkbox("Free camera") { name = "spectator-menu-free-camera" };
            C3UI.Localization.C3UiText.ApplyKey(FreeCamera.labelElement, "ui.cheats.free_camera", "Free camera");
            FreeCamera.RegisterValueChangedCallback(evt => FreeCameraToggled?.Invoke(evt.newValue));
            Cameras = new C3Button { name = "spectator-menu-cameras", Size = C3ButtonSize.Plain };
            Cameras.SetCaptionKey("ui.cameras.title", "Cameras");
            Cameras.clicked += () => CamerasRequested?.Invoke();
            Record = new C3Button { name = "spectator-menu-record", Size = C3ButtonSize.Plain };
            Record.SetCaptionKey("ui.recorder.title", "Record");
            Record.clicked += () => RecordRequested?.Invoke();
            Menu("spectator-menu", "ui.spectator.title", "Spectator",
                new[] { new C3AppMenuItem(Replay), new C3AppMenuItem(Players), new C3AppMenuItem(FreeCamera), new C3AppMenuItem(Cameras), new C3AppMenuItem(Record) });
        }

        public C3Button Replay { get; }
        public C3Button Players { get; }
        public C3Checkbox FreeCamera { get; }
        public C3Button Cameras { get; }
        public C3Button Record { get; }
        public event Action? ReplayRequested;
        public event Action? PlayersRequested;
        public event Action? CamerasRequested;
        public event Action<bool>? FreeCameraToggled;
        public event Action? RecordRequested;

        // What is watched, as Replay reads.
        public string Caption
        {
            get => Replay.Caption;
            set => Replay.Caption = value;
        }

        // Cameras and Record are a replay's only.
        public void ShowRecord(bool shown)
        {
            Cameras.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
            Record.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }
}
