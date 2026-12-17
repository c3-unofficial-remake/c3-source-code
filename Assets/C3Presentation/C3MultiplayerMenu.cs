// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Runtime;
using C3UI.Localization;
using C3UI.Screens.Lobby;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // The multiplayer screen with its rooms' networks (IC3RoomConnector), each
    // listing its rooms in its mode: the LAN's, and online play's
    // coordinator rooms, players and chat. Rooms themselves are the menu's
    // (C3UIHost); this only lists and asks.
    internal sealed class C3MultiplayerMenu : IDisposable
    {
        private readonly Action<string> openBrowser;
        private readonly (C3MultiplayerMode Mode, IC3RoomDirectory Rooms)[] directories;
        private CancellationTokenSource roomEntry = new();
        internal CancellationToken RoomEntryCancellation => roomEntry.Token;

        private readonly C3Process process;
        private readonly C3UiText text;

        // mode: the one the screen opens in, where a network lists rooms in it.
        public C3MultiplayerMenu(C3Process process, C3UiText text, C3MultiplayerMode mode,
            IReadOnlyList<IC3RoomConnector> networks, Action<string>? openBrowser = null)
        {
            if (networks.All(network => network.Mode != mode)) mode = networks[0].Mode;
            this.process = process;
            this.text = text;
            this.openBrowser = openBrowser ?? Application.OpenURL;
            Screen = new C3MultiplayerScreen(process, text, mode) { DefaultGameName = DefaultGameName() };
            if (networks.Count == 1) Screen.BrowseLanOnly();
            Screen.ModeChanged += Show;
            Screen.RefreshRequested += () => Show(Screen.Mode);
            directories = networks.Select(network => (network.Mode, network.Directory(this))).ToArray();
            Show(mode);
        }

        public C3MultiplayerScreen Screen { get; }

        internal C3UiText Text => text;

        // The mode the player last used.
        public C3MultiplayerMode Mode { get; private set; }

        public void Update()
        {
            foreach ((_, IC3RoomDirectory rooms) in directories) rooms.Update();
        }

        // A c3:// link's room opens once its network lists the rooms, after
        // a sign-in where one is needed.
        public void OpenLink(C3GameLink link)
        {
            foreach ((_, IC3RoomDirectory rooms) in directories) rooms.OpenLink(link);
        }

        internal void OpenUrl(string url) => openBrowser(url);

        public void ShowStatus(string text, string? details = null) => Screen.ShowStatus(text, details);

        public void ShowEntering(string text, Action? cancel = null) => Screen.ShowEntering(text, cancel);

        public void Dispose()
        {
            roomEntry.Cancel();
            roomEntry.Dispose();
            foreach ((_, IC3RoomDirectory rooms) in directories) rooms.Hide();
            Screen.RemoveFromHierarchy();
        }

        internal string DefaultGameName(string? name = null) =>
            text.Key("ui.multiplayer.default_game", "%name%'s game")
                .Replace("%name%", text.StreamerNames.Display(name ?? process.Settings.Current.EffectivePlayerName, process.Settings.Current));

        internal void Show(C3MultiplayerMode mode)
        {
            roomEntry.Cancel();
            roomEntry.Dispose();
            roomEntry = new CancellationTokenSource();
            foreach ((_, IC3RoomDirectory rooms) in directories) rooms.Hide();
            Mode = mode;
            Screen.ShowStatus(string.Empty);
            // The player turned to another network: a link waits no longer.
            foreach ((C3MultiplayerMode listed, IC3RoomDirectory rooms) in directories)
                if (listed != mode) rooms.ForgetLink();
            foreach ((C3MultiplayerMode listed, IC3RoomDirectory rooms) in directories)
                if (listed == mode) rooms.Show();
        }

        // Every room lists, of any protocol; a strict build refuses to join
        // another protocol's.
        internal static string? OtherBuild(int protocol, string version, string build = "",
            int ownProtocol = C3NetworkProtocol.Version) =>
            protocol == ownProtocol ? null
            : !string.IsNullOrEmpty(version) ? version
            : !string.IsNullOrEmpty(build) ? build
            : $"protocol {protocol}";

        internal static bool Refused(int protocol, int ownProtocol = C3NetworkProtocol.Version,
            bool? strict = null) => C3JoinCheck.Refuses(protocol, ownProtocol, strict ?? C3Build.Strict);
    }
}
