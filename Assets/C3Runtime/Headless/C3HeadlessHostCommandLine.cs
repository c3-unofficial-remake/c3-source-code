// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using C3World;
using C3Net;

namespace C3Runtime
{
    internal enum C3ServerRole
    {
        None,
        Dedicated,
        Room
    }

    internal sealed class C3HeadlessHostOptions
    {
        // The configured root, or empty; the host resolves it before loading.
        public string GameRoot { get; set; } = string.Empty;
        public string MapPath { get; private set; } = string.Empty;

        // A generated map's setup; the server regenerates the map from it.
        public C3MatchSetup? MatchSetup { get; private set; }

        // A save to continue, in server mode with a local human, from the
        // checkpoint at a tick or in a game minute, else the last saved.
        public string ContinuePath { get; private set; } = string.Empty;
        public ulong? ContinueTick { get; private set; }
        public int? ContinueMinute { get; private set; }
        // The rules a continued match changes (C3MatchRules.Continued), or null.
        public IReadOnlyDictionary<string, string>? ContinueRules { get; private set; }


        // A hosted room's match plays on this long after its result.
        public int EndGraceSeconds { get; private set; }

        // Local play: the local roster's one player joins with this
        // credential.
        public C3JoinCredential Credential { get; private set; }

        // That player's name.
        public string PlayerName { get; private set; } = C3MatchRoster.DefaultPlayerName;

        // A LAN match's finalized roster with every player's credential.
        public C3MatchRoster? Roster { get; private set; }

        // A parent-owned local match server.
        public bool LocalPlayer { get; private set; }

        public bool UsesConsole => !LocalPlayer;
        public bool Stepped { get; private set; }

        // Answers match control Debug messages; development builds always do.
        public bool Debug { get; private set; }

        // Overrides the match rule's initial speed (-c3-speed): a factor, or
        // a game speed preset's id (SpeedOf); null keeps it.
        public string? Speed { get; private set; }

        // The archive the server records the match to (-c3-match); empty
        // records nothing.
        public string ReplayPath { get; private set; } = string.Empty;

        // Measurement fixture: resources granted to every player at launch.
        public int FixtureSupply { get; private set; }
        public NetworkListenEndpoint ListenEndpoint { get; private set; }
        [C3Secret]
        public string SpectatorPassword { get; private set; } = string.Empty;

        // -c3-server takes its role from the settings: match input runs a
        // dedicated server, anything else a room server, whose hosting token
        // the coordinator may or may not ask for; a token with match input
        // is refused as ambiguous. A child server has its parent's flag; a
        // batch process given a match from any source is a dedicated server
        // too, so a hoster's runs with no arguments. A player host plays its
        // own match.
        public static C3ServerRole RoleOf(C3DevFlags dev, C3MatchInput match, C3ServerConfig server)
        {
            if (dev.ChildServer) return C3ServerRole.Dedicated;
            bool hasMatch = match.HasSetup || match.Continue;
            if (dev.Stepped && !dev.Server) return C3ServerRole.Dedicated;
            if (!dev.Server)
            {
                return !dev.PlayerHost && !dev.PlayerPerformanceHost && hasMatch
                    ? C3ServerRole.Dedicated : C3ServerRole.None;
            }

            hasMatch |= match.MapFile.Length != 0;
            if (hasMatch && server.HostingToken.Length != 0)
            {
                throw new C3CommandLineException("-c3-server",
                    "A hosting token runs a room server and match input a dedicated server; give one, never both.");
            }

            return hasMatch || dev.Stepped ? C3ServerRole.Dedicated : C3ServerRole.Room;
        }

        public static C3HeadlessHostOptions Read(C3ConfigSources sources)
        {
            C3ServerConfig server = C3Config.Bind<C3ServerConfig>(sources);
            C3MatchInput match = C3Config.Bind<C3MatchInput>(sources);
            C3DevFlags dev = C3Config.Bind<C3DevFlags>(sources);
            bool hasMap = match.MapFile.Length != 0;
            bool hasContinue = match.Continue;
            if (hasContinue && match.MatchFile.Length == 0)
                throw new C3CommandLineException("-c3-match", "continue requires a match file.");
            // A continued match's slots seat the save's countries, not a new map.
            bool hasSetup = match.HasSetup && !hasContinue;
            bool hasPlayers = match.Players.Count != 0;
            if ((hasMap ? 1 : 0) + (hasSetup ? 1 : 0) + (hasContinue ? 1 : 0) != 1)
            {
                throw new C3CommandLineException(
                    "-c3-map-file",
                    "One of map-file, a map and slots, or continue is required.");
            }

            // A continued match seats its saved roster for the credential, or
            // the save's countries as the slot and player items seat them.
            if (hasContinue && (match.Map != null || hasPlayers != (match.Slots.Count != 0)))
            {
                throw new C3CommandLineException(
                    "-c3-continue",
                    "continue takes a credential, or slots with players; never a map.");
            }

            // A continued match's rules change only the checkpoint's rules
            // that may change.
            if (hasContinue && match.Rules != null)
            {
                try
                {
                    C3MatchRules.Default.Continued(match.Rules, fromMap: true);
                }
                catch (FormatException exception)
                {
                    throw new C3CommandLineException("-c3-rules", exception.Message);
                }
            }

            if (!hasContinue && (match.ContinueTick != null || match.ContinueMinute != null) ||
                match.ContinueTick != null && match.ContinueMinute != null)
            {
                throw new C3CommandLineException(
                    "-c3-continue-tick",
                    "continue-tick or continue-minute picks one checkpoint of continue.");
            }

            if (match.ContinueTick < 0 || match.ContinueMinute < 0)
                throw new C3CommandLineException("-c3-continue-tick", "A checkpoint's tick or minute is never negative.");

            C3MatchSetup? setup = null;
            if (hasSetup)
            {
                try
                {
                    setup = C3MatchSetup.FromInput(match);
                }
                catch (Exception exception) when (
                    exception is FormatException or ArgumentException or OverflowException)
                {
                    throw new C3CommandLineException("-c3-map", $"The match setup is invalid: {exception.Message}");
                }
            }

            C3JoinCredential credential = default;
            C3MatchRoster? roster = null;
            // Slots without players or a credential still seat their AI
            // countries: a bots-only match nobody holds.
            if (hasPlayers || hasSetup && match.Credential.Length == 0)
            {
                if (match.Credential.Length != 0)
                {
                    throw new C3CommandLineException(
                        "-c3-credential",
                        "A credential is for local play; the players carry every credential.");
                }

                try
                {
                    roster = C3MatchRoster.FromInput(match);
                }
                catch (Exception exception) when (
                    exception is FormatException or ArgumentException or OverflowException)
                {
                    throw new C3CommandLineException("-c3-player", "The player items are invalid.");
                }
            }

            if (match.Credential.Length != 0)
            {
                try
                {
                    credential = C3JoinCredential.Parse(match.Credential);
                }
                catch (FormatException exception)
                {
                    throw new C3CommandLineException("-c3-credential", exception.Message);
                }
            }

            if (dev.Stepped && (dev.LocalPlayer || hasPlayers || match.Credential.Length != 0))
                throw new C3CommandLineException("-c3-stepped", "Stepped mode plays bots only.");

            string bindAddress = server.BindAddress;
            if (bindAddress.Length == 0)
            {
                bindAddress = "0.0.0.0";
            }
            else if (!IPAddress.TryParse(bindAddress, out _))
            {
                throw new C3CommandLineException("-c3-bind-address", "The bind address is not a valid IP address.");
            }

            return new C3HeadlessHostOptions
            {
                GameRoot = server.GameRoot,
                MapPath = match.MapFile,
                MatchSetup = setup,
                ContinuePath = hasContinue ? match.MatchFile : string.Empty,
                ContinueTick = match.ContinueTick is { } tick ? (ulong)tick : null,
                ContinueMinute = match.ContinueMinute,
                ContinueRules = hasContinue ? match.Rules : null,
                EndGraceSeconds = server.EndGraceSeconds,
                Credential = credential,
                PlayerName = match.PlayerName.Length != 0 ? match.PlayerName : C3MatchRoster.DefaultPlayerName,
                Roster = roster,
                LocalPlayer = dev.LocalPlayer,
                Stepped = dev.Stepped,
                Debug = dev.Debug,
                Speed = dev.Speed.Length != 0 ? ReadSpeed(dev.Speed) : null,
                ReplayPath = match.MatchFile,
                FixtureSupply = dev.FixtureSupply ?? 0,
                ListenEndpoint = new NetworkListenEndpoint(bindAddress, checked((ushort)server.Port)),
                SpectatorPassword = match.SpectatorPassword
            };
        }

        // A factor such as 1.5, or a game speed preset's id.
        internal static string ReadSpeed(string text)
        {
            if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float factor)
                    ? C3MatchSpeeds.IsValid(factor)
                    : text.Length != 0 && char.IsLetter(text[0]) && C3MatchRules.IsPresetId(text))
                return text;

            throw new C3CommandLineException("-c3-speed", FormattableString.Invariant(
                $"-c3-speed must be a game speed or a factor from {C3MatchSpeeds.Minimum} to {C3MatchSpeeds.Maximum}."));
        }

        // The speed -c3-speed names: its factor, or the match's preset of that id.
        internal static float SpeedOf(string text, C3MatchPresets presets) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float factor) ? factor
            : presets.Speeds.Find(text)?.Speed ??
              throw new C3CommandLineException("-c3-speed", $"-c3-speed names no game speed of the match: '{text}'.");
    }
}
