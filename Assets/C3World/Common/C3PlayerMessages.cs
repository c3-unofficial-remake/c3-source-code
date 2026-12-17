// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // Match context, including when local play uses a child server.
    public struct C3MultiplayerMatch : IComponentData { }

    // Players on the wire: the join handshake and the roster, one packet kind
    // each.

    // A player of the match roster: a human who commands its control set, or
    // a spectator, whose control set is empty.
    public enum C3PlayerKind : byte { Human, Spectator }

    public enum C3CommandRejectReason : byte
    {
        // The connection has not joined, or has no live replica yet.
        NotJoined = 1,
        // An entity's owner or the command's target slot is outside the
        // sender's control set, or an entity belongs to another country than
        // the target slot.
        NotControlled = 2,
        // The named entities that were rejected do not exist.
        UnknownEntity = 3,
        // The named entities may not take this order (ground fire from
        // units that are not artillery or towers); the others carry it out.
        Ineligible = 4
    }

    public enum C3JoinRejectReason : byte
    {
        UnknownCredential = 1,
        // The connection already plays another player.
        AlreadyJoined = 2,
        // The connection did not join in time after connecting, or, before
        // joining, stopped asking for the match status.
        // These keep their numbers: a refusal crosses builds.
        Timeout = 4,
        // The server holds as many pre-join connections as it takes.
        Busy = 5,
        // The two ends use different multiplayer protocol versions
        // (C3NetworkProtocol.Version), which a strict build refuses.
        BuildMismatch = 6,
        // The server could not make the match's world for its joiners; it
        // makes it again when asked again.
        WorldUnavailable = 7
    }

    public static class C3JoinRejection
    {
        // The text key of what the player reads (Describe in English).
        public static string Key(C3JoinRejectReason reason) => reason switch
        {
            C3JoinRejectReason.UnknownCredential => "ui.join.rejected.unknown_credential",
            C3JoinRejectReason.AlreadyJoined => "ui.join.rejected.already_joined",
            C3JoinRejectReason.Timeout => "ui.join.rejected.timeout",
            C3JoinRejectReason.Busy => "ui.join.rejected.busy",
            C3JoinRejectReason.BuildMismatch => "ui.join.rejected.build_mismatch",
            C3JoinRejectReason.WorldUnavailable => "ui.join.rejected.world_unavailable",
            _ => "ui.join.rejected.other"
        };

        // What the player reads when the server refused it.
        public static string Describe(C3JoinRejectReason reason) => reason switch
        {
            C3JoinRejectReason.UnknownCredential => "The match has no seat for this player.",
            C3JoinRejectReason.AlreadyJoined => "This connection already plays another seat of the match.",
            C3JoinRejectReason.Timeout => "The match server waited too long for this player to join.",
            C3JoinRejectReason.Busy => "The match server is busy; try again shortly.",
            C3JoinRejectReason.BuildMismatch =>
                "The match server runs a different game version. Both need the same version to play together.",
            C3JoinRejectReason.WorldUnavailable => "The match server could not prepare the match's world. Try joining again.",
            _ => "The match server refused this player."
        };
    }

    // The server refused this player: the reason says why, in the player's
    // language (C3JoinRejection.Key).
    public sealed class C3JoinRejectedException : InvalidOperationException
    {
        public C3JoinRejectedException(C3JoinRejectReason reason) : base(C3JoinRejection.Describe(reason)) => Reason = reason;

        public C3JoinRejectReason Reason { get; }
    }

    // A country slot of the match: the owner of entities, played by the
    // players whose control sets hold it, or by its bot otherwise; with
    // neither, it stays idle.
    public readonly struct C3RosterCountry : IEquatable<C3RosterCountry>
    {
        public const int MaximumNameKeyBytes = 64;

        public C3RosterCountry(PlayerSlotId slot, C3BotType? bot, string? nameKey = null)
        {
            if (!slot.IsValid || slot.Value > C3ControlSet.MaximumSlot)
                throw new ArgumentOutOfRangeException(nameof(slot), slot, "The country slot is invalid.");
            if (nameKey != null && (bot == null || !IsValidNameKey(nameKey)))
                throw new ArgumentException("Only a bot country has a name key, a short one.", nameof(nameKey));
            Slot = slot;
            Bot = bot;
            NameKey = nameKey;
        }

        public PlayerSlotId Slot { get; }

        // Null: players control this country.
        public C3BotType? Bot { get; }

        // A bot country's player name: a key of the bot name pool
        // (C3Bot.C3BotPlayerNames), which every viewer reads in its own language.
        // Null names it by its bot type.
        public string? NameKey { get; }

        public static bool IsValidNameKey(string key) =>
            key.Length != 0 && System.Text.Encoding.UTF8.GetByteCount(key) <= MaximumNameKeyBytes;

        public bool Equals(C3RosterCountry other) =>
            Slot == other.Slot && Equals(Bot, other.Bot) && NameKey == other.NameKey;
        public override bool Equals(object? obj) => obj is C3RosterCountry other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Slot, Bot, NameKey);
    }

    // What a client knows about one player. It never carries a credential.
    public readonly struct C3RosterPlayer : IEquatable<C3RosterPlayer>
    {
        public C3RosterPlayer(string name, C3PlayerKind kind, bool isHost, C3ControlSet controls, bool connected,
            bool loaded = false, uint surrendersIn = 0, uint pingMilliseconds = 0)
        {
            Name = name;
            Kind = kind;
            IsHost = isHost;
            Controls = controls;
            Connected = connected;
            Loaded = loaded;
            SurrendersIn = surrendersIn;
            PingMilliseconds = pingMilliseconds;
        }

        public string Name { get; }
        public C3PlayerKind Kind { get; }
        public bool IsHost { get; }
        public C3ControlSet Controls { get; }

        // A connection currently plays this player.
        public bool Connected { get; }

        // That connection has loaded the match; the start hold waits for it.
        public bool Loaded { get; }

        // A disconnected player surrenders after this many more seconds of
        // running match; zero while connected or out.
        public uint SurrendersIn { get; }

        // The connection's round trip to the server as the server measured
        // it; zero while disconnected and for one in the server's process.
        public uint PingMilliseconds { get; }

        public C3RosterPlayer WithPing(uint milliseconds) =>
            new(Name, Kind, IsHost, Controls, Connected, Loaded, SurrendersIn, milliseconds);

        // Equality leaves the round trip out: a roster that only re-measured
        // it changes nobody's seat (C3MatchPlayersClient).
        public bool Equals(C3RosterPlayer other) => Name == other.Name && Kind == other.Kind &&
            IsHost == other.IsHost && Controls == other.Controls && Connected == other.Connected &&
            Loaded == other.Loaded && SurrendersIn == other.SurrendersIn;
        public override bool Equals(object? obj) => obj is C3RosterPlayer other && Equals(other);
        public override int GetHashCode() =>
            HashCode.Combine(Name, Kind, IsHost, Controls, Connected, Loaded, SurrendersIn);
        public override string ToString() =>
            $"{Name} {Kind}{(IsHost ? " host" : string.Empty)} {Controls} " +
            $"{(Loaded ? "loaded" : Connected ? "connected" : SurrendersIn > 0 ? $"surrenders in {SurrendersIn} s" : "-")}";
    }

    // The client's view of the roster: every country and every player.
    public sealed class C3RosterView
    {
        public static readonly C3RosterView Empty =
            new(Array.Empty<C3RosterCountry>(), Array.Empty<C3RosterPlayer>());

        public C3RosterView(IReadOnlyList<C3RosterCountry> countries, IReadOnlyList<C3RosterPlayer> players,
            bool hosted = false, C3ControlSet idleBots = default)
        {
            Countries = countries;
            Players = players;
            Hosted = hosted;
            IdleBots = idleBots;
        }

        public IReadOnlyList<C3RosterCountry> Countries { get; }
        public IReadOnlyList<C3RosterPlayer> Players { get; }

        // A hosted room's match: its host controls it even while spectating.
        public bool Hosted { get; }

        // The AI countries whose bot does not run: they stand idle.
        public C3ControlSet IdleBots { get; }

        // The names of the players controlling a country, empty for an AI country.
        public IEnumerable<C3RosterPlayer> ControllersOf(PlayerSlotId slot)
        {
            foreach (C3RosterPlayer player in Players)
            {
                if (player.Controls.Contains(slot))
                {
                    yield return player;
                }
            }
        }
    }

    // Client to server after ServerHello.
    public readonly struct C3Join
    {
        public C3Join(C3JoinCredential credential, int protocol, string build = "")
        {
            Credential = credential;
            Protocol = protocol;
            Build = build ?? string.Empty;
        }

        public C3JoinCredential Credential { get; }
        // The client's C3NetworkProtocol.Version.
        public int Protocol { get; }
        // The client's human-readable version (C3Build.Version) for logs.
        public string Build { get; }
    }

    // Server to the joining client: which player of the roster it plays.
    public readonly struct C3JoinAccepted
    {
        public C3JoinAccepted(int player, C3RosterView roster, C3PlayerCamera? camera = null)
            : this(player, roster, camera, null) { }

        internal C3JoinAccepted(int player, C3RosterView roster, C3PlayerCamera? camera, byte[]? view)
        {
            Player = player;
            Roster = roster;
            Camera = camera;
            View = view;
        }

        public int Player { get; }
        public C3RosterView Roster { get; }
        public C3PlayerCamera? Camera { get; }
        // An encoded player-view sample: what this player last reported of
        // their selection, control groups, formation and market choices.
        internal byte[]? View { get; }
        public C3RosterPlayer Self => Roster.Players[Player];
    }

    // Server to a client, with the server's disconnect.
    public readonly struct C3JoinRejected
    {
        public C3JoinRejected(C3JoinRejectReason reason)
        {
            Reason = reason;
        }

        public C3JoinRejectReason Reason { get; }
    }

    // Server to every other joined client when a player joins, leaves or reconnects.
    // The external spectators watching the match's delayed broadcast
    // (C3SpectatorStreamServerSystem), as each player may see them.
    public readonly struct C3MatchWatchers
    {
        public C3MatchWatchers(IReadOnlyList<C3MatchWatcher> watchers)
        {
            Watchers = watchers;
        }

        public IReadOnlyList<C3MatchWatcher> Watchers { get; }
    }

    public readonly struct C3MatchWatcher
    {
        public C3MatchWatcher(uint id, string name, string identity = "")
        {
            Id = id;
            Name = name;
            Identity = identity ?? string.Empty;
        }

        // The server's for the watcher's connection, unique in the match:
        // what a kick names.
        public uint Id { get; }
        public string Name { get; }

        // The watcher's peer identity on the match server's link, the
        // identity part of a coordinator member's p2p endpoint; empty
        // without one, and for a player that may not control the match.
        public string Identity { get; }
    }

    public readonly struct C3RosterChanged
    {
        public C3RosterChanged(C3RosterView roster)
        {
            Roster = roster;
        }

        public C3RosterView Roster { get; }
    }

    // Server to the sending client: some or all of a command's entities were
    // not applied. Sent once per command, not per entity.
    public readonly struct C3CommandRejected
    {
        public C3CommandRejected(ulong requestId, C3CommandRejectReason reason, int rejectedCount)
        {
            RequestId = requestId;
            Reason = reason;
            RejectedCount = rejectedCount;
        }

        public ulong RequestId { get; }
        public C3CommandRejectReason Reason { get; }
        public int RejectedCount { get; }
    }

    // Client world: rejections not yet shown, collected by the replication
    // receiver and consumed by the command feedback.
    public struct C3CommandRejection : IBufferElementData
    {
        public ulong RequestId;
        public C3CommandRejectReason Reason;
        public int RejectedCount;
    }

    // The player a server connection plays, set by the join handshake
    // (C3MatchPlayersServer, its only writer). A connection without it has not
    // joined: it gets no replication and its commands are rejected.
    internal struct C3ConnectionPlayer : IComponentData
    {
        // The slots its commands may name.
        public C3ControlSet Controls;

        // Original countries after losing command access. Their allied view
        // remains private to the team while any mutual ally is still playing.
        public C3ControlSet FinishedControls;

        // The slot whose resources and economy it receives; zero for a spectator.
        public uint PrimarySlot;
    }

    // Client world singleton: the player this client plays, written by
    // C3MatchPlayersClient when the join is accepted, or by a replay's
    // playback for the player the viewer watches.
    public struct C3LocalPlayer : IComponentData
    {
        public C3ControlSet Controls;

        // Real spectators and replay viewers may choose another country's fog.
        public bool IsSpectator;

        // A revealed player chose to see its own sight's fog.
        public bool ShowsFog;

        // The player turned fog drawing off (the editor's View > Fog).
        public bool HidesFog;

        // The original countries' sight, retained after defeat until authority
        // reveals fog; for a spectator, the watched country's. Empty sees all.
        public C3ControlSet Sight;

        // The controlled or watched slot: resource bar, colours, local nation.
        // Invalid for an all-seeing spectator.
        public PlayerSlotId PrimarySlot;
    }

    // Construction, production and research act for a country: their packet
    // names the target slot right after the request id.
    internal static class C3CountryCommand
    {
        public static bool IsValidTargetSlot(PlayerSlotId slot) =>
            slot.IsValid && slot.Value <= C3ControlSet.MaximumSlot;

        public static uint ReadTargetSlot(ref C3WireReader reader)
        {
            uint slot = reader.ReadVarUInt32();
            if (slot == 0 || slot > C3ControlSet.MaximumSlot)
            {
                throw new C3WireFormatException("The command's target slot is invalid.");
            }

            return slot;
        }
    }

    internal static class C3CommandRejectedCodec
    {
        public static void Marshal(in C3CommandRejected message, ref C3WireWriter writer)
        {
            writer.WriteVarUInt64(message.RequestId);
            writer.WriteByte((byte)message.Reason);
            writer.WriteVarUInt32(checked((uint)message.RejectedCount));
        }

        public static C3CommandRejected Unmarshal(ref C3WireReader reader)
        {
            ulong requestId = reader.ReadVarUInt64();
            C3CommandRejectReason reason = reader.ReadEnum<C3CommandRejectReason>("command rejection reason");
            uint rejectedCount = reader.ReadVarUInt32();
            reader.EnsureComplete();
            if (requestId == 0 || rejectedCount > int.MaxValue)
            {
                throw new C3WireFormatException("The command rejection is invalid.");
            }

            return new C3CommandRejected(requestId, reason, (int)rejectedCount);
        }
    }

    internal static class C3JoinCodec
    {
        private const int MaximumBuildBytes = 128;

        public static byte[] Packet(in C3Join message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchJoin, message, Marshal, 64);

        public static void Marshal(in C3Join message, ref C3WireWriter writer)
        {
            // The protocol goes first: a server reads it from any build's join.
            C3NetworkProtocol.WriteVersion(ref writer, message.Protocol);
            writer.WriteClippedString(message.Build, MaximumBuildBytes);
            writer.WriteBytes(message.Credential.ToBytes());
        }

        public static int ReadProtocol(byte[] payload)
        {
            C3WireReader reader = new(payload);
            return C3NetworkProtocol.ReadVersion(ref reader);
        }

        public static C3Join Unmarshal(ref C3WireReader reader)
        {
            int protocol = C3NetworkProtocol.ReadVersion(ref reader);
            string build = reader.ReadString(MaximumBuildBytes);
            C3JoinCredential credential = C3JoinCredential.FromBytes(reader.ReadBytes(C3JoinCredential.ByteCount));
            if (!credential.IsValid)
            {
                throw new C3WireFormatException("The join credential is empty.");
            }

            reader.EnsureComplete();
            return new C3Join(credential, protocol, build);
        }
    }

    internal static class C3JoinAcceptedCodec
    {
        public static byte[] Packet(in C3JoinAccepted message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchJoinAccepted, message, Marshal, 64);

        public static void Marshal(in C3JoinAccepted message, ref C3WireWriter writer)
        {
            writer.WriteVarUInt32(checked((uint)message.Player));
            C3RosterCodec.Marshal(message.Roster, ref writer);
            writer.WriteBoolean(message.Camera.HasValue);
            if (message.Camera is { } camera) camera.Write(ref writer);
            writer.WriteVarUInt32(checked((uint)(message.View?.Length ?? 0)));
            writer.WriteBytes(message.View ?? Array.Empty<byte>());
        }

        public static C3JoinAccepted Unmarshal(ref C3WireReader reader)
        {
            uint player = reader.ReadVarUInt32();
            C3RosterView roster = C3RosterCodec.Unmarshal(ref reader);
            C3PlayerCamera? camera = reader.ReadBoolean() ? C3PlayerCamera.Read(ref reader) : null;
            uint viewBytes = reader.ReadVarUInt32();
            if (viewBytes > reader.RemainingBytes) throw new C3WireFormatException("The joined player view is truncated.");
            byte[]? view = viewBytes == 0 ? null : reader.ReadBytes((int)viewBytes);
            reader.EnsureComplete();
            if (player >= roster.Players.Count)
            {
                throw new C3WireFormatException("The joined player is not in the roster.");
            }

            return new C3JoinAccepted((int)player, roster, camera, view);
        }
    }

    internal static class C3JoinRejectedCodec
    {
        public static byte[] Packet(in C3JoinRejected message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchJoinRejected, message, Marshal, 64);

        public static void Marshal(in C3JoinRejected message, ref C3WireWriter writer) =>
            writer.WriteByte((byte)message.Reason);

        public static C3JoinRejected Unmarshal(ref C3WireReader reader)
        {
            C3JoinRejectReason reason = reader.ReadEnum<C3JoinRejectReason>("join rejection reason");
            reader.EnsureComplete();
            return new C3JoinRejected(reason);
        }
    }

    internal static class C3MatchWatchersCodec
    {
        // C3SpectatorStreamServerSystem.MaximumConnections.
        public const int MaximumWatchers = 32;

        public static byte[] Packet(in C3MatchWatchers message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchWatchers, message, Marshal, 64);

        // A GameNetworkingSockets identity's text (C3GnsLink.TryGetRoute).
        public const int MaximumIdentityBytes = 128;

        public static void Marshal(in C3MatchWatchers message, ref C3WireWriter writer)
        {
            int count = Math.Min(message.Watchers.Count, MaximumWatchers);
            writer.WriteVarUInt32((uint)count);
            for (int index = 0; index < count; index++)
            {
                C3MatchWatcher watcher = message.Watchers[index];
                writer.WriteVarUInt32(watcher.Id);
                writer.WriteClippedString(watcher.Name, C3RosterCodec.MaximumNameBytes);
                writer.WriteClippedString(watcher.Identity, MaximumIdentityBytes);
            }
        }

        public static C3MatchWatchers Unmarshal(ref C3WireReader reader)
        {
            uint count = reader.ReadVarUInt32();
            if (count > MaximumWatchers) throw new C3WireFormatException("The spectator list is too long.");
            var watchers = new C3MatchWatcher[count];
            for (int index = 0; index < watchers.Length; index++)
            {
                uint id = reader.ReadVarUInt32();
                string name = reader.ReadString(C3RosterCodec.MaximumNameBytes);
                watchers[index] = new C3MatchWatcher(id, name, reader.ReadString(MaximumIdentityBytes));
            }
            reader.EnsureComplete();
            return new C3MatchWatchers(watchers);
        }
    }

    internal static class C3RosterChangedCodec
    {
        public static byte[] Packet(in C3RosterChanged message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchRosterChanged, message, Marshal, 64);

        public static void Marshal(in C3RosterChanged message, ref C3WireWriter writer) =>
            C3RosterCodec.Marshal(message.Roster, ref writer);

        public static C3RosterChanged Unmarshal(ref C3WireReader reader) =>
            reader.ReadComplete(static (ref C3WireReader r) => new C3RosterChanged(C3RosterCodec.Unmarshal(ref r)));
    }

    // The roster shared by JoinAccepted and RosterChanged: the countries,
    // then the players with their control sets.
    internal static class C3RosterCodec
    {
        public const int MaximumNameBytes = 64;
        public const int MaximumCountries = 16;
        public const int MaximumPlayers = 20;

        public static void Marshal(C3RosterView roster, ref C3WireWriter writer)
        {
            if (roster.Countries.Count > MaximumCountries || roster.Players.Count > MaximumPlayers)
            {
                throw new ArgumentException("The roster is too large.", nameof(roster));
            }

            writer.WriteVarUInt32((uint)roster.Countries.Count);
            foreach (C3RosterCountry country in roster.Countries)
            {
                writer.WriteVarUInt32(country.Slot.Value);
                C3BotTypeCodec.Marshal(country.Bot, ref writer);
            }

            writer.WriteVarUInt32((uint)roster.Players.Count);
            foreach (C3RosterPlayer player in roster.Players)
            {
                writer.WriteClippedString(player.Name, MaximumNameBytes);
                writer.WriteByte((byte)player.Kind);
                writer.WriteBoolean(player.IsHost);
                writer.WriteVarUInt32(player.Controls.Mask);
                writer.WriteBoolean(player.Connected);
                writer.WriteBoolean(player.Loaded);
                writer.WriteVarUInt32(player.SurrendersIn);
            }

            writer.WriteBoolean(roster.Hosted);
            writer.WriteVarUInt32(roster.IdleBots.Mask);
            // The bots' names, then the players' round trips.
            uint bots = 0;
            foreach (C3RosterCountry country in roster.Countries) bots += country.Bot != null ? 1u : 0;
            if (bots != 0)
            {
                writer.WriteVarUInt32(bots);
                foreach (C3RosterCountry country in roster.Countries)
                    if (country.Bot != null) writer.WriteString(country.NameKey ?? string.Empty);
            }

            foreach (C3RosterPlayer player in roster.Players) writer.WriteVarUInt32(player.PingMilliseconds);
        }

        public static C3RosterView Unmarshal(ref C3WireReader reader)
        {
            uint countryCount = reader.ReadVarUInt32();
            if (countryCount > MaximumCountries)
            {
                throw new C3WireFormatException("The roster has too many countries.");
            }

            C3RosterCountry[] countries = new C3RosterCountry[countryCount];
            uint slots = 0;
            uint bots = 0;
            for (int index = 0; index < countries.Length; index++)
            {
                PlayerSlotId slot = ReadSlot(ref reader);
                C3BotType? bot = C3BotTypeCodec.Unmarshal(ref reader);
                if ((slots & C3ControlSet.Bit(slot.Value)) != 0)
                {
                    throw new C3WireFormatException("A roster country is invalid.");
                }

                slots |= C3ControlSet.Bit(slot.Value);
                if (bot != null) bots |= C3ControlSet.Bit(slot.Value);
                countries[index] = new C3RosterCountry(slot, bot);
            }

            uint playerCount = reader.ReadVarUInt32();
            if (playerCount > MaximumPlayers)
            {
                throw new C3WireFormatException("The roster has too many players.");
            }

            C3RosterPlayer[] players = new C3RosterPlayer[playerCount];
            int hosts = 0;
            for (int index = 0; index < players.Length; index++)
            {
                string name = reader.ReadString(MaximumNameBytes);
                byte kind = reader.ReadByte();
                bool host = reader.ReadBoolean();
                uint controls = reader.ReadVarUInt32();
                bool connected = reader.ReadBoolean();
                bool loaded = reader.ReadBoolean();
                uint surrendersIn = reader.ReadVarUInt32();
                if (!Enum.IsDefined(typeof(C3PlayerKind), kind) ||
                    loaded && !connected ||
                    surrendersIn > 0 && loaded ||
                    (controls & ~slots) != 0 ||
                    (controls == 0) != (kind == (byte)C3PlayerKind.Spectator))
                {
                    throw new C3WireFormatException("A roster player is invalid.");
                }

                hosts += host ? 1 : 0;
                players[index] = new C3RosterPlayer(name, (C3PlayerKind)kind, host,
                    C3ControlSet.FromMask(controls), connected, loaded, surrendersIn);
            }

            if (hosts > 1)
            {
                throw new C3WireFormatException("The roster has two hosts.");
            }

            bool hosted = reader.ReadBoolean();
            uint idle = reader.ReadVarUInt32();
            if ((idle & ~bots) != 0)
            {
                throw new C3WireFormatException("An idle bot is no AI country.");
            }

            if (bots != 0)
            {
                if (reader.ReadVarUInt32() != (uint)Array.FindAll(countries, country => country.Bot != null).Length)
                    throw new C3WireFormatException("The roster names other bots than it has.");
                for (int index = 0; index < countries.Length; index++)
                {
                    if (countries[index].Bot is not { } bot) continue;
                    string nameKey = reader.ReadString(C3RosterCountry.MaximumNameKeyBytes);
                    countries[index] = new C3RosterCountry(countries[index].Slot, bot, nameKey.Length == 0 ? null : nameKey);
                }
            }

            for (int index = 0; index < players.Length; index++)
            {
                uint ping = reader.ReadVarUInt32();
                if (ping != 0 && !players[index].Connected)
                    throw new C3WireFormatException("A disconnected roster player has a round trip.");
                players[index] = players[index].WithPing(ping);
            }

            return new C3RosterView(countries, players, hosted, C3ControlSet.FromMask(idle));
        }

        public static PlayerSlotId ReadSlot(ref C3WireReader reader)
        {
            uint slot = reader.ReadVarUInt32();
            if (slot == 0 || slot > C3ControlSet.MaximumSlot)
            {
                throw new C3WireFormatException("The player slot is invalid.");
            }

            return new PlayerSlotId(slot);
        }
    }
}
