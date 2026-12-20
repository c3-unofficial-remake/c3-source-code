// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Replication;
using C3Runtime;
using C3UI.Localization;
using C3UI.Screens.Lobby;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // What this player's Discord activity shows (C3DiscordPresence): read
    // from the screens and the match a few times a second; the presence
    // sends it only when it changed.
    public sealed partial class C3UIHost
    {
        private const float DiscordInterval = 1;

        private C3DiscordPresence? discord;
        // A launch is loading its match, replay or editor map.
        private bool discordLoading;
        private float discordNext;
        // What a match's activity keeps from its start: its map, and when its
        // clock started.
        private C3Match? discordMatch;
        private string? discordMatchMap;
        private DateTimeOffset? discordMatchStart;
        // The map of the room the player was last in, for a match whose world
        // came from its server.
        private string? discordRoomMap;
        private ((C3AddonRegistry Registry, string Addons, string? Enabled, string? Order) Selection,
            Task<C3MatchPresets> Loading, CancellationTokenSource Cancellation)? discordMapLoad;
        private ((C3AddonRegistry Registry, string? Enabled, string? Order) Selection, Task<C3UiOverlayLocalization> Loading)?
            discordTextLoad;

        private void StartDiscord()
        {
            // A test's or the Director's host over another session shows
            // nothing, nor does a recording, whatever its settings say.
            if (!ownsSession || process.Config.Dev.Record.Length > 0) return;
            discord = new C3DiscordPresence(process);
            discord.Start();
        }

        private void ReleaseDiscord()
        {
            discord?.Dispose();
            discord = null;
            CancelDiscordMapLoad();
            discordTextLoad = null;
        }

        private void UpdateDiscord()
        {
            if (discord == null || Time.unscaledTime < discordNext) return;
            discordNext = Time.unscaledTime + DiscordInterval;
            try
            {
                discord.Show(DiscordActivity());
            }
            catch (Exception exception)
            {
                // Reading the screens failed: the activity stops for this
                // session rather than failing every second.
                Debug.LogException(exception);
                ReleaseDiscord();
            }
        }

        private C3UiOverlayLocalization? DiscordTexts()
        {
            C3SettingsValues values = process.Settings.Current;
            var selection = (Registry: process.Install.KnownAddons, values.Addons, values.AddonOrder);
            if (discordTextLoad is not { } current || current.Selection != selection)
            {
                Task<C3UiOverlayLocalization> loading = process.TextCatalogs.LoadProjectAsync(selection.Registry, values);
                C3Background.Run("Discord text", () => loading, process.Lifetime);
                discordTextLoad = current = (selection, loading);
            }
            return current.Loading.IsCompletedSuccessfully ? current.Loading.Result : C3UiOverlayLocalization.ReadyBase;
        }

        internal C3DiscordActivity DiscordActivity()
        {
            C3UiOverlayLocalization? texts = DiscordTexts();
            string DiscordText(string key, string fallback) => session.Text.ReadyKey(key, fallback, texts);
            C3Match? match = session.Match.Current;
            if (match != discordMatch)
            {
                discordMatch = match;
                discordMatchMap = null;
                discordMatchStart = null;
            }
            if (match != null) discordMatchMap = DiscordMatchMap(match, texts);

            if (discordLoading) return C3DiscordActivities.Loading(DiscordText, discordMatchMap);
            if (session.MapEditor.IsOpen)
                return C3DiscordActivities.Editor(DiscordText, session.MapEditor.Open?.Name, session.MapEditor.InPlay);
            if (match is ReplayMatch { IsLiveSpectator: false } replay)
                return C3DiscordActivities.Replay(DiscordText,
                    C3DiscordActivities.Mode(DiscordText, replay.Players.Select(player => player.team)), discordMatchMap);
            C3ClientSession? client = MatchClientOf(match) ?? (match as ReplayMatch)?.Client;
            if (match != null && client != null)
            {
                string mode = C3DiscordActivities.Mode(DiscordText, client.Bootstrap.Blueprint.Participants
                    .Where(side => !C3MatchRoster.IsNeutral(side)).Select(side => (int)side.Team));
                // The clock starts once the start hold ends; a continued
                // match counts from its saved time.
                if (discordMatchStart == null && !client.Control.WaitingForPlayers)
                    discordMatchStart = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(C3MatchSave.GameSeconds(client));
                DateTimeOffset start = discordMatchStart ?? DateTimeOffset.UtcNow;
                if (match is ReplayMatch || client.Players.IsSpectator)
                    return C3DiscordActivities.Spectating(DiscordText, mode, discordMatchMap, start);
                string? nation = client.Bootstrap.Blueprint.Participants
                    .FirstOrDefault(side => side.SlotId.Equals(client.PrimarySlot)) is { } own
                    ? session.Text.CountryReady(own.CountrySid, texts)
                    : null;
                if (match.Mission is { } mission)
                    return C3DiscordActivities.Mission(DiscordText, mission.Kind, mission.Name, nation, start);
                return C3DiscordActivities.Match(DiscordText, mode, nation, discordMatchMap, start);
            }

            if (hostRoom != null)
            {
                C3LobbySummary summary = hostRoom.Summary;
                return C3DiscordActivities.Room(DiscordText, summary.GameName, summary.HasPassword, summary.Players,
                    summary.Seats, discordRoomMap = CurrentDiscordMapLabel(summary.Map.Parameters(1), summary.Rules, texts), hostRoom.RoomKey,
                    C3DiscordActivities.JoinUrl(process.Config.Server.Coordinator, hostRoom.RoomKey));
            }
            if (joinRoom?.Client.Room is { } room)
            {
                // Counted as the room list counts them (C3LobbySummary).
                int players = room.Seats.Count(seat => seat.Plays);
                int seats = room.Seats.Count(seat => seat.Kind is C3LobbySeatKind.Open or C3LobbySeatKind.Ai);
                return C3DiscordActivities.Room(DiscordText, room.GameName, joinRoom.Password.Length > 0, players, seats,
                    discordRoomMap = CurrentDiscordMapLabel(room.Map.Parameters(1), room.Rules, texts), joinRoom.RoomKey,
                    C3DiscordActivities.JoinUrl(process.Config.Server.Coordinator, joinRoom.RoomKey));
            }
            CancelDiscordMapLoad();
            if (multiplayer != null)
                return C3DiscordActivities.Browsing(DiscordText, multiplayer.Mode == C3MultiplayerMode.Online);
            if (customGame != null) return C3DiscordActivities.Setup(DiscordText);
            return C3DiscordActivities.Menu(DiscordText);
        }

        // A generated map as the room list names it: its size and shape.
        // Null where its generator names neither.
        private static string? DiscordMapLabel(C3MatchPresets presets, C3MapGenerator.MapParameters map, Func<string, string> translate)
        {
            string[] labels = new[] { C3MatchChoices.MapSize, C3MatchChoices.TerrainType }
                .Select(field => C3MatchChoices.Label(presets, map, field))
                .Where(label => label != "?")
                .Select(translate)
                .ToArray();
            return labels.Length == 0 ? null : string.Join(" · ", labels);
        }

        // A match's map: a generated one's size and shape, never the name
        // its world goes by, which is the generator's terrain mask; else the
        // map's name.
        internal static async Task<string?> DiscordMatchMapAsync(C3GameInstallation install, C3UiText text, C3MatchSetup? generated,
            string? name) =>
            generated != null
                ? DiscordMapLabel(await C3WorldCatalogLoader.SummaryPresetsAsync(install, generated.Rules), generated.Map, text.Translate)
                : name;

        private void CancelDiscordMapLoad()
        {
            if (discordMapLoad is not { } request) return;
            request.Cancellation.Cancel();
            request.Cancellation.Dispose();
            discordMapLoad = null;
        }

        private string? CurrentDiscordMapLabel(C3MapGenerator.MapParameters map, C3MatchRules rules, C3UiOverlayLocalization? texts)
        {
            C3SettingsValues values = process.Settings.Current;
            var selection = (process.Install.KnownAddons, string.Join(",", rules.Addons), values.Addons, values.AddonOrder);
            if (discordMapLoad is not { } current || current.Selection != selection)
            {
                CancelDiscordMapLoad();
                var cancellation = new CancellationTokenSource();
                Task<C3MatchPresets> loading = C3WorldCatalogLoader.SummaryPresetsAsync(process.Install, rules,
                    cancellationToken: cancellation.Token);
                C3Background.Run("Discord map labels", () => loading, cancellation.Token);
                discordMapLoad = current = (selection, loading, cancellation);
            }
            return current.Loading.IsCompletedSuccessfully
                ? DiscordMapLabel(current.Loading.Result, map, label => session.Text.TranslateReady(label, texts)) : null;
        }

        private string? DiscordMatchMap(C3Match match, C3UiOverlayLocalization? texts)
        {
            if (match is ReplayMatch replay)
                return replay.Meta.setup.Length > 0 && DiscordSetup(replay.Meta.setup) is { } recorded
                    ? CurrentDiscordMapLabel(recorded.Map, recorded.Rules, texts)
                    : replay.Meta.map.name is { Length: > 0 } name ? name : null;
            return match.GeneratedSetup is { } generated
                ? CurrentDiscordMapLabel(generated.Map, generated.Rules, texts)
                : match.PerformanceMap != "unknown" ? match.PerformanceMap : discordRoomMap;
        }

        private static C3MatchSetup? DiscordSetup(string[] arguments)
        {
            try
            {
                return C3MatchSetup.FromArguments(arguments);
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                return null;
            }
        }
    }
}
