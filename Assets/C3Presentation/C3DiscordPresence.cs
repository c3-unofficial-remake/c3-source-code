// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Runtime;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // This player's Discord activity: a client to the
    // local Discord while the setting is on and an application is
    // configured, showing the activity the UI host last gave it.
    internal sealed class C3DiscordPresence : IDisposable
    {
        private readonly C3Process process;
        private C3DiscordClient? client;
        private C3DiscordActivity? activity;
        private bool started;

        public C3DiscordPresence(C3Process process)
        {
            this.process = process;
        }

        public void Start()
        {
            if (started) return;
            started = true;
            process.Settings.Changed += Apply;
            Apply();
        }

        public void Show(C3DiscordActivity next)
        {
            activity = next;
            client?.Show(next);
        }

        public void Dispose()
        {
            if (started) process.Settings.Changed -= Apply;
            started = false;
            client?.Dispose();
            client = null;
        }

        // The setting applies at once: off closes the connection, which
        // clears the activity.
        private void Apply()
        {
            string application = process.Config.Server.DiscordApplication;
            bool on = process.Settings.Current.DiscordActivity && application.Length > 0;
            if (on == (client != null)) return;
            if (!on)
            {
                client!.Dispose();
                client = null;
                return;
            }
            bool windows = Application.platform is RuntimePlatform.WindowsPlayer or RuntimePlatform.WindowsEditor;
            client = new C3DiscordClient(application, () => C3DiscordIpc.Connect(windows, Environment.GetEnvironmentVariable),
                Debug.Log, System.Diagnostics.Process.GetCurrentProcess().Id, C3DiscordClient.FirstRetry,
                C3DiscordClient.PingInterval);
            client.Start();
            if (activity != null) client.Show(activity);
        }
    }

    // The activity of each thing a player does. text: a UI text by key,
    // with its English.
    internal static class C3DiscordActivities
    {
        public static C3DiscordActivity Menu(Func<string, string, string> text) => new()
        {
            Details = text("ui.discord.menu", "In menu"),
            SmallImage = C3DiscordAssets.Menu
        };

        // join: the https page that opens the room in the game, null where
        // none may: a room with a password shows neither its name nor one.
        public static C3DiscordActivity Room(Func<string, string, string> text, string name, bool password, int players,
            int seats, string? map, string? room, string? join) => new()
        {
            Details = password || name.Length == 0 ? text("ui.discord.room", "In a room") : name,
            State = map,
            SmallImage = C3DiscordAssets.Room,
            PartyId = players > 0 && seats > 0 ? room ?? "room" : null,
            PartySize = players,
            PartyMax = Math.Max(players, seats),
            JoinUrl = password ? null : join,
            JoinLabel = text("ui.discord.join", "Join")
        };

        public static C3DiscordActivity Match(Func<string, string, string> text, string mode, string? nation, string? map,
            DateTimeOffset start) => new()
        {
            Details = string.Format(text("ui.discord.playing", "Playing {0}"), mode),
            State = Join(nation, map),
            SmallImage = C3DiscordAssets.Playing,
            SmallText = nation,
            Start = start
        };

        public static C3DiscordActivity Spectating(Func<string, string, string> text, string mode, string? map,
            DateTimeOffset start) => new()
        {
            Details = string.Format(text("ui.discord.spectating", "Spectating {0}"), mode),
            State = map,
            SmallImage = C3DiscordAssets.Spectating,
            Start = start
        };

        public static C3DiscordActivity Replay(Func<string, string, string> text, string mode, string? map) => new()
        {
            Details = text("ui.discord.replay", "Watching a replay"),
            State = Join(mode, map),
            SmallImage = C3DiscordAssets.Replay
        };

        // playing: the editor's Play runs the map.
        public static C3DiscordActivity Editor(Func<string, string, string> text, string? map, bool playing = false) => new()
        {
            Details = playing
                ? text("ui.discord.editor_play", "Playing a map in the editor")
                : text("ui.discord.editor", "In the map editor"),
            State = map,
            SmallImage = C3DiscordAssets.Editor
        };

        public static C3DiscordActivity Loading(Func<string, string, string> text, string? map) => new()
        {
            Details = text("ui.discord.loading", "Loading a match"),
            State = map,
            SmallImage = C3DiscordAssets.Loading
        };

        public static C3DiscordActivity Browsing(Func<string, string, string> text, bool online) => new()
        {
            Details = text("ui.discord.browsing", "Browsing rooms"),
            State = online ? text("ui.discord.online", "Online") : text("ui.discord.lan", "LAN"),
            SmallImage = C3DiscordAssets.Browsing
        };

        public static C3DiscordActivity Setup(Func<string, string, string> text) => new()
        {
            Details = text("ui.discord.setup", "Setting up a game"),
            SmallImage = C3DiscordAssets.Setup
        };

        public static C3DiscordActivity Mission(Func<string, string, string> text, C3MatchMissionKind kind, string name,
            string? nation, DateTimeOffset start) => new()
        {
            Details = kind == C3MatchMissionKind.Campaign
                ? string.Format(text("ui.discord.campaign", "Campaign: {0}"), name)
                : string.Format(text("ui.discord.battle", "Historical battle: {0}"), name),
            State = nation,
            SmallImage = kind == C3MatchMissionKind.Campaign ? C3DiscordAssets.Campaign : C3DiscordAssets.Battle,
            SmallText = nation,
            Start = start
        };

        // A match's sides as the load list names them, "2v2" or "1v1v1";
        // sides of one each from three up are a free for all. teams: each
        // country's team, 0 for none.
        public static string Mode(Func<string, string, string> text, IEnumerable<int> teams)
        {
            int[] all = teams.ToArray();
            int[] sizes = all.Where(team => team != 0).GroupBy(team => team).OrderBy(team => team.Key)
                .Select(team => team.Count()).Concat(all.Where(team => team == 0).Select(_ => 1)).ToArray();
            if (sizes.Length <= 1) return text("ui.discord.solo", "solo");
            if (sizes.Length >= 3 && sizes.All(size => size == 1)) return text("ui.discord.ffa", "free for all");
            return string.Join("v", sizes);
        }

        // The https page of the coordinator that opens a room in the game;
        // null without an https coordinator or a room.
        public static string? JoinUrl(string coordinator, string? room)
        {
            if (room == null || !Uri.TryCreate(coordinator, UriKind.Absolute, out Uri? server) || server.Scheme != "https")
                return null;
            return new Uri(server, "/join/" + Uri.EscapeDataString(room)).ToString();
        }

        private static string? Join(string? first, string? second) =>
            first == null ? second : second == null ? first : first + " · " + second;
    }
}
