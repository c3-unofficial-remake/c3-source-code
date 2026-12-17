// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;

namespace C3UI.Screens.Lobby
{
    // A row of the multiplayer room list: a LAN announcement or a game
    // coordinator listing, as the screen shows it.
    public sealed class C3MultiplayerRoom
    {
        public C3MultiplayerRoom(string key, string name, string host, int hostColor, C3MapGenerator.MapParameters map,
            string resources, string peaceTime, bool password, int players, int capacity,
            int? ping, bool cheats = false, bool incompatible = false, string? otherBuild = null,
            bool buildRefused = false, bool hostReconnecting = false, bool started = false,
            string version = "", C3SpectatorsRule spectators = C3SpectatorsRule.Off,
            C3SpectatorDelayRule spectatorDelay = C3SpectatorDelayRule.Minutes2,
            string watchEndpoint = "")
        {
            Key = key;
            Name = name;
            Host = host;
            HostColor = hostColor;
            Map = map;
            Resources = resources;
            PeaceTime = peaceTime;
            Password = password;
            Players = players;
            Capacity = capacity;
            Ping = ping;
            Cheats = cheats;
            Incompatible = incompatible;
            OtherBuild = otherBuild;
            BuildRefused = buildRefused;
            HostReconnecting = hostReconnecting;
            Started = started;
            Version = version ?? string.Empty;
            Spectators = spectators;
            SpectatorDelay = spectatorDelay;
            WatchEndpoint = watchEndpoint ?? string.Empty;
        }

        // What the owner joins by: a LAN address:port or a coordinator room name.
        public string Key { get; }
        public string Name { get; }
        public bool Cheats { get; }
        // Settings this build cannot read: listed, never joinable. Its settings
        // fields hold defaults and are not shown.
        public bool Incompatible { get; }
        // The room's version when its protocol differs from this build's, null
        // when the protocol matches.
        public string? OtherBuild { get; }
        // A strict build joins no room on another protocol: listed, not joinable.
        public bool BuildRefused { get; }
        public bool Joinable => !Incompatible && !BuildRefused && !Started && !HostReconnecting && !Full;
        public bool Watchable => !Incompatible && !BuildRefused && Started && !HostReconnecting &&
            Spectators != C3SpectatorsRule.Off && WatchEndpoint.Length != 0;
        // A listing that names no seats is never full.
        public bool Full => Capacity > 0 && Players >= Capacity;
        public bool Started { get; }
        // The newly created room is waiting for its host connection.
        public bool HostReconnecting { get; }
        public string Version { get; }
        public C3SpectatorsRule Spectators { get; }
        public C3SpectatorDelayRule SpectatorDelay { get; }
        public string WatchEndpoint { get; }
        public string Host { get; }
        public int HostColor { get; }
        // The room's map settings: the list names its terrain type and size.
        public C3MapGenerator.MapParameters Map { get; }
        // Preset ids (C3MatchPresets).
        public string Resources { get; }
        public string PeaceTime { get; }
        public bool Password { get; }
        // C3LobbySummary.Players and Seats: below Capacity, a seat is free.
        public int Players { get; }
        public int Capacity { get; }

        // Milliseconds, once measured.
        public int? Ping { get; }

        // A hosted room's addons that are always on, by name.
        public IReadOnlyList<string> RequiredAddons { get; set; } = Array.Empty<string>();
    }

    public enum C3MultiplayerUserStatus { Idle, Lobby, Game }

    // A row of the online players list.
    public sealed class C3MultiplayerUser
    {
        public C3MultiplayerUser(string nickname, C3MultiplayerUserStatus status)
        {
            Nickname = nickname;
            Status = status;
        }

        public string Nickname { get; }
        public C3MultiplayerUserStatus Status { get; }
    }
}
