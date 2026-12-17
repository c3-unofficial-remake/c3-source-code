// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Bot;
using C3Runtime;

namespace C3World
{
    // A player of the match: a human identity with its secret credential and
    // the country slots it may command. Server-side only; clients see
    // C3RosterPlayer.
    public readonly struct C3MatchPlayer
    {
        public C3MatchPlayer(string name, C3PlayerKind kind, C3ControlSet controls,
            C3JoinCredential credential, bool isHost = false)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A player needs a name.", nameof(name));
            if (!Enum.IsDefined(typeof(C3PlayerKind), kind)) throw new ArgumentOutOfRangeException(nameof(kind));
            if (controls.IsEmpty != (kind == C3PlayerKind.Spectator))
                throw new ArgumentException("A spectator controls nothing and a human controls a country.",
                    nameof(controls));
            if (!credential.IsValid) throw new ArgumentException("A player needs a join credential.", nameof(credential));
            Name = name;
            Kind = kind;
            Controls = controls;
            Credential = credential;
            IsHost = isHost;
        }

        public string Name { get; }
        public C3PlayerKind Kind { get; }
        public C3ControlSet Controls { get; }

        // Never log it.
        public C3JoinCredential Credential { get; }

        // The only player that may change the speed or shut the match down,
        // unless it spectates outside a hosted room
        // (C3MatchRoster.MayControlMatch).
        public bool IsHost { get; }
    }

    // The countries and players of a match: who may join and what each
    // player may command. Server-side only; clients see C3RosterView.
    public sealed class C3MatchRoster
    {
        public const string DefaultPlayerName = "Player";
        private const string NeutralParticipantName = "neutral";

        // hosted: a hosted room's match, whose host is the room's controller.
        public C3MatchRoster(IReadOnlyList<C3RosterCountry> countries, IReadOnlyList<C3MatchPlayer> players,
            bool hosted = false)
        {
            if (countries.Count > C3RosterCodec.MaximumCountries || players.Count > C3RosterCodec.MaximumPlayers)
                throw new ArgumentException("The roster is too large.");
            uint slots = 0;
            foreach (C3RosterCountry country in countries)
            {
                uint bit = C3ControlSet.Bit(country.Slot.Value);
                if ((slots & bit) != 0)
                    throw new ArgumentException($"Slot {country.Slot} is listed twice.", nameof(countries));
                slots |= bit;
            }

            uint controlled = 0;
            int hosts = 0;
            HashSet<C3JoinCredential> credentials = new();
            foreach (C3MatchPlayer player in players)
            {
                if ((player.Controls.Mask & ~slots) != 0)
                    throw new ArgumentException($"{player.Name} controls a slot that is not a country.", nameof(players));
                if (!credentials.Add(player.Credential))
                    throw new ArgumentException("Two players share a join credential.", nameof(players));
                controlled |= player.Controls.Mask;
                hosts += player.IsHost ? 1 : 0;
            }

            if (hosts > 1) throw new ArgumentException("A match has at most one host.", nameof(players));
            // A country with neither stays idle, as a continued save's
            // country nobody takes.
            foreach (C3RosterCountry country in countries)
            {
                if (country.Bot != null && (controlled & C3ControlSet.Bit(country.Slot.Value)) != 0)
                    throw new ArgumentException(
                        $"Slot {country.Slot} is controlled by a player and has a bot.", nameof(countries));
            }

            Countries = countries;
            Players = players;
            Hosted = hosted;
        }

        public IReadOnlyList<C3RosterCountry> Countries { get; }
        public IReadOnlyList<C3MatchPlayer> Players { get; }
        public bool Hosted { get; }

        // The host changes speed, starts without the players still loading
        // and shuts down; a hosted room's controller does so even while it
        // spectates, and so does a host that spectates a match nobody
        // plays (bots only). Pausing is every playing player's.
        public bool MayControlMatch(int player) =>
            Players[player].IsHost && (Hosted || Players[player].Kind == C3PlayerKind.Human ||
                Players.All(other => other.Kind != C3PlayerKind.Human));

        // The same roster with another host, or none: a hosted room's
        // controller changed.
        public C3MatchRoster WithHost(int? host)
        {
            C3MatchPlayer[] players = new C3MatchPlayer[Players.Count];
            for (int index = 0; index < players.Length; index++)
            {
                C3MatchPlayer player = Players[index];
                players[index] = new C3MatchPlayer(player.Name, player.Kind, player.Controls, player.Credential,
                    index == host);
            }

            return new C3MatchRoster(Countries, players, Hosted);
        }

        // The same roster with each bot naming the addon of the offered type
        // of its id: a setup read from arguments or a save keeps none.
        public C3MatchRoster WithBotAddons(IReadOnlyList<C3BotType>? offered)
        {
            if (offered == null) return this;
            C3RosterCountry[] countries = new C3RosterCountry[Countries.Count];
            for (int index = 0; index < countries.Length; index++)
            {
                C3RosterCountry country = Countries[index];
                countries[index] = country.Bot is { Addon: null } bot && C3BotTypes.Find(offered, bot.Id) is { Addon: { } addon }
                    ? new C3RosterCountry(country.Slot, new C3BotType(bot.Id, bot.Name, bot.Key, addon), country.NameKey)
                    : country;
            }

            return new C3MatchRoster(countries, Players, Hosted);
        }

        // A generated match's countries with the given players.
        public static C3MatchRoster FromSetup(C3MatchSetup setup, IReadOnlyList<C3MatchPlayer> players,
            bool hosted = false)
        {
            C3RosterCountry[] countries = new C3RosterCountry[setup.Countries.Count];
            for (int index = 0; index < countries.Length; index++)
                countries[index] = new C3RosterCountry(C3MatchSetup.SlotOf(index), setup.Countries[index].Bot,
                    setup.Countries[index].NameKey);
            return new C3MatchRoster(countries, players, hosted);
        }

        // Local play: one host player controls every country the setup marks
        // as played by humans, or spectates when there is none. Map files, the
        // editor map and test worlds: the player controls the first
        // non-neutral participant (the first participant if all are neutral);
        // every other non-neutral participant is an AI country of the first
        // offered bot type (C3Process.OfferedBots), or, without any (the
        // editor, whose Play seats its own), a country nobody plays.
        public static C3MatchRoster Local(
            IWorldSource source,
            IReadOnlyList<WorldParticipant> participants,
            C3JoinCredential credential,
            IReadOnlyList<C3BotType>? offered,
            string name = DefaultPlayerName)
        {
            if (source is C3GeneratedWorldSource { Setup: { } setup })
            {
                return Local(setup, credential, name);
            }

            C3BotType? bot = offered is not { Count: > 0 } ? null : offered[0];
            List<C3RosterCountry> countries = new();
            foreach (WorldParticipant participant in participants)
            {
                if (IsNeutral(participant)) continue;
                countries.Add(new C3RosterCountry(participant.SlotId, countries.Count == 0 ? null : bot));
            }

            if (countries.Count == 0 && participants.Count != 0)
                countries.Add(new C3RosterCountry(participants[0].SlotId, null));
            if (countries.Count == 0) return new C3MatchRoster(countries, Array.Empty<C3MatchPlayer>());
            return new C3MatchRoster(countries, new[]
            {
                new C3MatchPlayer(name, C3PlayerKind.Human, C3ControlSet.Of(countries[0].Slot), credential,
                    isHost: true)
            });
        }

        // Local play of given countries: the host player controls every
        // country without a bot, or spectates when there is none.
        public static C3MatchRoster Local(IReadOnlyList<C3RosterCountry> countries, C3JoinCredential credential,
            string name = DefaultPlayerName)
        {
            C3ControlSet controls = default;
            foreach (C3RosterCountry country in countries)
                if (country.Bot == null) controls = controls.With(country.Slot);
            return new C3MatchRoster(countries, new[]
            {
                new C3MatchPlayer(name, controls.IsEmpty ? C3PlayerKind.Spectator : C3PlayerKind.Human,
                    controls, credential, isHost: true)
            });
        }

        public static C3MatchRoster Local(C3MatchSetup setup, C3JoinCredential credential,
            string name = DefaultPlayerName)
        {
            C3ControlSet controls = default;
            for (int index = 0; index < setup.Countries.Count; index++)
                if (setup.Countries[index].Bot == null) controls = controls.With(C3MatchSetup.SlotOf(index));
            return FromSetup(setup, new[]
            {
                new C3MatchPlayer(name, controls.IsEmpty ? C3PlayerKind.Spectator : C3PlayerKind.Human,
                    controls, credential, isHost: true)
            });
        }

        // What clients see: no credentials; connected per player index.
        public C3RosterView View(Func<int, bool> connected, Func<int, bool> loaded, Func<int, uint>? surrendersIn = null,
            C3ControlSet idleBots = default, Func<int, uint>? pingMilliseconds = null)
        {
            C3RosterPlayer[] players = new C3RosterPlayer[Players.Count];
            for (int index = 0; index < players.Length; index++)
            {
                C3MatchPlayer player = Players[index];
                players[index] = new C3RosterPlayer(player.Name, player.Kind, player.IsHost, player.Controls,
                    connected(index), loaded(index), surrendersIn?.Invoke(index) ?? 0, pingMilliseconds?.Invoke(index) ?? 0);
            }

            return new C3RosterView(Countries, players, Hosted, idleBots);
        }

        // Only public slot items may be stored. Every player query contains
        // a credential and is individually marked secret for process logging.
        public C3CommandLineBuilder AddArguments(C3CommandLineBuilder commandLine, bool includeSlots = true)
        {
            if (includeSlots)
                foreach (C3RosterCountry country in Countries)
                    commandLine.Add("-c3-slot", new C3MatchSlot(country.Slot.Value, bot: country.Bot,
                        nameKey: country.NameKey).ToText());
            foreach (C3MatchPlayer player in Players)
            {
                var fields = new Dictionary<string, string>
                {
                    ["host"] = player.IsHost ? "1" : "0",
                    ["kind"] = C3MatchArgument.EnumName(player.Kind),
                    ["credential"] = player.Credential.ToArgument(),
                    ["name"] = player.Name
                };
                if (!player.Controls.IsEmpty)
                {
                    var slots = new List<string>();
                    foreach (PlayerSlotId slot in player.Controls.Slots)
                        slots.Add(slot.Value.ToString(CultureInfo.InvariantCulture));
                    fields.Add("slot", string.Join("+", slots));
                }
                commandLine.AddSecret("-c3-player", C3MatchArgument.Write(fields));
            }
            if (Hosted) commandLine.Flag("-c3-hosted");
            return commandLine;
        }

        public static C3MatchRoster FromCommandLine(C3CommandLine commandLine)
        {
            C3MatchInput input;
            try
            {
                input = C3Config.Bind<C3MatchInput>(C3ConfigSources.CommandLineOnly(commandLine));
            }
            catch (C3CommandLineException exception)
            {
                throw new FormatException(exception.Message, exception);
            }

            return FromInput(input);
        }

        public static C3MatchRoster FromInput(C3MatchInput input)
        {
            try
            {
                var countries = new List<C3RosterCountry>();
                foreach (C3MatchSlot slot in C3MatchSlot.ReadAll(input.Slots, input.Players))
                    countries.Add(new C3RosterCountry(new PlayerSlotId(slot.Slot), slot.Bot, slot.NameKey));
                var players = new List<C3MatchPlayer>();
                foreach (Dictionary<string, string> item in input.Players)
                {
                    Dictionary<string, string> fields = C3MatchArgument.CheckKeys(item, "slot", "host", "kind", "credential", "name");
                    C3ControlSet controls = default;
                    if (fields.TryGetValue("slot", out string slots))
                        foreach (string slot in slots.Split('+'))
                        {
                            uint id = uint.Parse(slot, NumberStyles.None, CultureInfo.InvariantCulture);
                            if (controls.Contains(id)) throw new FormatException("A player names a slot twice.");
                            controls = controls.With(new PlayerSlotId(id));
                        }
                    string host = fields.GetValueOrDefault("host", "0");
                    if (host is not ("0" or "1")) throw new FormatException("A player's host value must be 0 or 1.");
                    players.Add(new C3MatchPlayer(C3MatchArgument.Required(fields, "name"),
                        C3MatchArgument.ParseEnum<C3PlayerKind>(fields.GetValueOrDefault("kind",
                            controls.IsEmpty ? "spectator" : "human")), controls,
                        C3JoinCredential.Parse(C3MatchArgument.Required(fields, "credential")), host == "1"));
                }
                return new C3MatchRoster(countries, players, input.Hosted);
            }
            catch (Exception exception) when (exception is ArgumentException or OverflowException)
            {
                throw new FormatException("Invalid match roster.", exception);
            }
        }

        // Neither the neutral participant nor the mercenaries are a country of
        // the roster.
        public static bool IsNeutral(WorldParticipant participant) =>
            participant.DisplayName.Equals(NeutralParticipantName, StringComparison.OrdinalIgnoreCase) ||
            C3MercenaryPlayer.Is(participant);

    }
}
