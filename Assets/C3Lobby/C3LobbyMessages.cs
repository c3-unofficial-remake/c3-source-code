// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Unity.Collections;
using C3MapGenerator;
using C3World;
using C3Net;

namespace C3Lobby
{
    // The lobby protocol: its own network connection, one packet kind and
    // one codec per message.
    internal enum C3LobbyPacketKind : byte
    {
        Hello = 1,
        Rejected = 2,
        State = 3,
        SetSpectator = 4,
        SetReady = 5,
        SetNation = 6,
        RequestRejected = 7,
        Chat = 8,
        Kick = 9,
        Start = 10,
        Announce = 11,
        SetColour = 12,
        Propose = 13,
        MatchServer = 14,
        // Joiner to host after Start: it made loading progress since its
        // last report.
        LoadProgress = 15,
        // A hosted room's controller to its server: what the host changes
        // by hand in its own room, and Start.
        ControlSeat = 16,
        ControlNation = 17,
        ControlTeam = 18,
        ControlColour = 19,
        ControlSettings = 20,
        ControlStart = 21,
        // A browser to an announcing host and back, unconnected: the room's
        // ping. The host echoes the browser's send time.
        DiscoveryPing = 22,
        DiscoveryPong = 23,
        ControlKick = 24,
        ControlAssignments = 25,
        // A player to the host: it plays this empty seat of the save the
        // room continues instead of its own.
        TakeSeat = 26,
        // Either way: send me the save with this digest, whole, on the save
        // lane (C3SaveLane): the player a host hands its room to asks for the
        // room's, a hosted room's server its controller for the one it picked.
        SaveWanted = 27,
        // Host to a joiner: what its seat sees of the save (C3SavePreview).
        SavePreview = 29,
        // Host to the player it hands the room to: the save itself, by
        // digest and size; the player asks for it (SaveWanted) and answers
        // SaveReceived once its copy checks.
        SaveOffer = 30,
        SaveReceived = 31,
        // A room host to every member once its match server stopped
        // unexpectedly: nothing is left to rejoin until it resumes.
        MatchServerStopped = 32,
        // A hosted room's controller to its server: what the room continues,
        // a save the controller sends or one of the server's own matches
        // (C3LobbyControlSave). The server asks the controller for the save
        // (SaveWanted).
        ControlSave = 33,
        // A hosted room's server to its controller: its own matches it may
        // continue (C3LobbyRoomMatchesCodec).
        RoomMatches = 34,
        // A hosted room's controller to its server: a save's country goes to
        // this room player, as a host gives it by hand.
        ControlAssign = 35,
        // Host to each joiner, once per pick: the save's minimap terrain
        // (C3SaveTerrain), which the room previews it on.
        SaveTerrain = 28,
        // Host to each joiner: the room cannot preview its map. The preview
        // input itself (C3RoomPreview) comes whole on the save lane.
        NoRoomPreview = 36,
        ChatHistory = 37,
        // Joiner to host: what it still downloads for the room, and how far
        // (C3LobbySetDownloadCodec).
        SetDownload = 38,
        // A joiner to its host: send me this room addon, packed, whole on
        // the save lane (C3LobbyAddonWantedCodec).
        AddonWanted = 39,
        // Joiner to host: its own seat's team, while teams are not locked.
        SetTeam = 40,
        // A hosted room's controller to its server: turn these optional
        // addons of its policy on or off, together (C3LobbyControlAddonsCodec).
        ControlAddons = 41,
        // A member to its host: it waits for these players to get ready;
        // the host to every member: who waits for whom (C3LobbyNudge).
        Nudge = 42,
        // Host to a joiner once it is in: the room's message of the day
        // (C3LobbyHost.Motd), a local line nobody else sees.
        Motd = 43,
        // A member to its host, and the host to the drawer's team: a chunk of
        // a line drawn on the room's map or the loading screen's
        // (C3LobbyDraw).
        Draw = 44
    }

    // A room host to its members, over the room, once a resumed match server
    // runs: where the match goes on. The menu reads it off the room, as it
    // reads MatchServerStopped.
    public static class C3LobbyMatchServerMoved
    {
        public static byte[] Packet(string serverAddress, ushort port) =>
            C3LobbyMatchServerCodec.Packet(new C3LobbyMatchServer(serverAddress, port));

        public static bool TryRead(byte[] packet, out NetworkConnectEndpoint server)
        {
            server = default;
            try
            {
                if (C3LobbyProtocol.ReadHeader(packet, out C3WireReader reader) != C3LobbyPacketKind.MatchServer) return false;
                C3LobbyMatchServer moved = C3LobbyMatchServerCodec.Unmarshal(ref reader);
                if (string.IsNullOrWhiteSpace(moved.ServerAddress)) return false;
                server = new NetworkConnectEndpoint(moved.ServerAddress, moved.Port);
                return true;
            }
            catch (C3WireFormatException)
            {
                return false;
            }
        }
    }

    // The room message for MatchServerStopped; the menu reads it off the
    // room, not through a lobby client.
    public static class C3LobbyMatchServerStopped
    {
        public static byte[] Packet() => C3LobbyProtocol.Packet(C3LobbyPacketKind.MatchServerStopped);

        public static bool Is(byte[] packet) =>
            packet.Length == C3LobbyProtocol.HeaderSize && packet[0] == C3LobbyProtocol.Magic &&
            packet[1] == (byte)C3LobbyPacketKind.MatchServerStopped;
    }

    // BuildMismatch: a strict room refuses a joiner on another protocol version
    // (C3NetworkProtocol.Version), which every Hello names first.
    public enum C3LobbyRejectReason : byte { BuildMismatch = 1, Full = 2, WrongPassword = 3 }

    public enum C3LobbyKickReason : byte { Kicked = 1, RoomClosed = 2 }

    internal static class C3LobbyProtocol
    {
        // Not the match protocol's magic: a lobby packet never parses as a
        // match packet, nor the reverse. Hello compares C3NetworkProtocol.Version.
        public const byte Magic = 0xC5;
        public const int HeaderSize = 2;
        public const int MaximumBuildBytes = 128;
        public const int MaximumNameBytes = 64;
        public const int MaximumChatBytes = 256;
        public const int MaximumMotdBytes = 2048;
        public const int MaximumPasswordBytes = 64;
        public const int MaximumBotTypes = 32;
        // Within the coordinator's 60 KiB lobby payload.
        public const int MaximumPayloadBytes = 56 * 1024;

        // A room connection: the lobby's lane and the save lane (C3SaveLane).
        public static IC3NetworkLink CreateLink() => C3SaveLane.CreateLink();

        public static byte[] Packet<T>(C3LobbyPacketKind kind, in T message, C3WireMarshaller<T> marshal)
        {
            C3WireWriter writer = new(64, Allocator.Temp);
            try
            {
                writer.WriteByte(Magic);
                writer.WriteByte((byte)kind);
                marshal(message, ref writer);
                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }

        public static byte[] Packet(C3LobbyPacketKind kind) => new[] { Magic, (byte)kind };

        // The kind of a packet and a reader over its payload.
        public static C3LobbyPacketKind ReadHeader(ReadOnlySpan<byte> packet, out C3WireReader payload)
        {
            if (packet.Length > MaximumPayloadBytes)
                throw new C3WireFormatException("The lobby packet is too large.");
            if (packet.Length < HeaderSize || packet[0] != Magic ||
                !Enum.IsDefined(typeof(C3LobbyPacketKind), packet[1]))
            {
                throw new C3WireFormatException("The lobby packet header is invalid.");
            }

            payload = new C3WireReader(packet[HeaderSize..]);
            return (C3LobbyPacketKind)packet[1];
        }

        public static int ReadIndex(ref C3WireReader reader, int count, string what)
        {
            byte value = reader.ReadByte();
            if (value >= count) throw new C3WireFormatException($"The {what} is out of range.");
            return value;
        }

        // A nation by its id; empty for random.
        public static C3Nation? ReadNation(ref C3WireReader reader)
        {
            string id = reader.ReadString(C3Nation.MaximumIdLength);
            if (id.Length == 0) return null;
            try { return new C3Nation(id); }
            catch (FormatException) { throw new C3WireFormatException("The nation is unknown."); }
        }

        public static void WriteNation(ref C3WireWriter writer, C3Nation? nation) =>
            writer.WriteString(nation?.Id ?? string.Empty);
    }

    // Joiner to host on connect. The password is plain text (empty for an
    // open room).
    public readonly struct C3LobbyHello
    {
        public C3LobbyHello(int protocol, string build, string name, string password)
        {
            Protocol = protocol;
            Build = build ?? string.Empty;
            Name = name;
            Password = password;
        }
        public int Protocol { get; }
        public string Build { get; }
        public string Name { get; }
        public string Password { get; }
    }

    // Host to joiner, with the host's disconnect.
    public readonly struct C3LobbyRejected
    {
        public C3LobbyRejected(C3LobbyRejectReason reason) => Reason = reason;
        public C3LobbyRejectReason Reason { get; }
    }

    // Host to each joiner after every change; Recipient is the joiner's player id.
    // The room's options go only when the joiner has not got them yet: it
    // keeps the last ones otherwise.
    public readonly struct C3LobbyStateMessage
    {
        public C3LobbyStateMessage(C3LobbySnapshot snapshot, int recipient, bool withOptions = true)
        {
            Snapshot = snapshot;
            Recipient = recipient;
            WithOptions = withOptions;
        }

        public C3LobbySnapshot Snapshot { get; }
        public int Recipient { get; }
        public bool WithOptions { get; }
    }

    public readonly struct C3LobbySetSpectator
    {
        public C3LobbySetSpectator(bool spectating) => Spectating = spectating;
        public bool Spectating { get; }
    }

    // A joiner is ready with the digest of the room's save it holds, if
    // any: the host refuses a ready for another save than the room's.
    public readonly struct C3LobbySetReady
    {
        public C3LobbySetReady(bool ready, byte[]? saveDigest = null, bool fully = false, byte[]? addons = null)
        {
            Ready = ready;
            Fully = ready && fully;
            Addons = addons == null || addons.Length == C3RoomAddon.HeldBytes
                ? addons
                : throw new ArgumentException("An addon digest is 32 bytes.", nameof(addons));
            SaveDigest = saveDigest == null || saveDigest.Length == C3SavedGame.DigestBytes
                ? saveDigest
                : throw new ArgumentException("A save digest is 32 bytes.", nameof(saveDigest));
        }

        public bool Ready { get; }
        public bool Fully { get; }
        public byte[]? SaveDigest { get; }
        // What the joiner holds of the room's addons (C3RoomAddon.Held).
        public byte[]? Addons { get; }
    }

    public readonly struct C3LobbySetNation
    {
        public C3LobbySetNation(C3Nation? nation) => Nation = nation;

        // Null: random.
        public C3Nation? Nation { get; }
    }

    // Joiner to host: its own seat's colour, one no other playing seat has.
    public readonly struct C3LobbySetColour
    {
        public C3LobbySetColour(int colour) =>
            Colour = colour is >= 0 and < C3LobbyState.Colours ? colour : throw new ArgumentOutOfRangeException(nameof(colour));

        public int Colour { get; }
    }

    // Joiner to host: its own seat's team.
    public readonly struct C3LobbySetTeam
    {
        public C3LobbySetTeam(int team) =>
            Team = team is >= 0 and <= C3LobbySeat.MaximumTeam ? team : throw new ArgumentOutOfRangeException(nameof(team));

        public int Team { get; }
    }

    // A joiner's suggestion to change something only the host may change:
    // joiner to host, then host to every joiner, which show it in the chat.
    // The host puts the joiner's own id in Sender, whatever it wrote. A seat
    // detail's value is the index of the proposed choice; a room option's
    // is its key and value name (C3RoomOptions).
    // Any member's pointer at an option travels the same way, its value the
    // one the option held for the member.
    public readonly struct C3LobbyProposal
    {
        public const int MaximumArgument = 31;
        public const int MaximumValue = 1023;

        public C3LobbyProposal(int sender, C3LobbySetting setting, int argument, int value)
        {
            if (sender is < 0 or >= C3LobbyState.MaximumPlayers) throw new ArgumentOutOfRangeException(nameof(sender));
            if (setting is not (C3LobbySetting.SeatKind or C3LobbySetting.SeatNation or C3LobbySetting.SeatTeam))
                throw new ArgumentOutOfRangeException(nameof(setting));
            if (argument is < 0 or > MaximumArgument) throw new ArgumentOutOfRangeException(nameof(argument));
            if (value is < 0 or > MaximumValue) throw new ArgumentOutOfRangeException(nameof(value));
            Sender = sender;
            Setting = setting;
            Argument = argument;
            Value = value;
            Option = Choice = string.Empty;
        }

        public C3LobbyProposal(int sender, string option, string choice) : this(sender, C3LobbySetting.Option, option, choice)
        {
        }

        // An addon by id (Option) and version (Choice) a joiner asks for.
        public static C3LobbyProposal ForAddon(int sender, string id, string version) =>
            new(sender, C3LobbySetting.Addon, id, version);

        // An option by key (Option) and the value name it holds (Choice) a
        // member points the room at.
        public static C3LobbyProposal Pointing(int sender, string option, string choice) =>
            new(sender, C3LobbySetting.Point, option, choice);

        // The whole restrictions as the room's rules write them (Choice).
        public static C3LobbyProposal ForContent(int sender, C3MatchContentRules content) =>
            new(sender, C3LobbySetting.Content, string.Empty, C3LobbyRulesCodec.ContentText(content));

        // The whole pool: its mode's name (Option) and nations (Choice).
        public static C3LobbyProposal ForNationPool(int sender, C3NationPool pool) =>
            new(sender, C3LobbySetting.NationPool, C3MatchArgument.EnumName(pool.Mode), pool.NationsText);

        // Whether the restrictions travel in one proposal, as the room's rules
        // write them.
        public static bool FitsContent(C3MatchContentRules content) =>
            Encoding.UTF8.GetByteCount(C3LobbyRulesCodec.ContentText(content)) <= C3LobbyRulesCodec.MaximumContentBytes;

        // What a Content proposal asks for.
        public C3MatchContentRules ProposedContent => C3LobbyRulesCodec.Content(Choice);

        // What a NationPool proposal asks for.
        public C3NationPool ProposedPool => C3NationPool.Parse(Option, Choice);

        // Option and Choice carry its value rather than a setting's index.
        internal static bool Named(C3LobbySetting setting) => setting is C3LobbySetting.Option or C3LobbySetting.Addon or
            C3LobbySetting.Point or C3LobbySetting.Content or C3LobbySetting.NationPool;

        private C3LobbyProposal(int sender, C3LobbySetting setting, string option, string choice)
        {
            if (sender is < 0 or >= C3LobbyState.MaximumPlayers) throw new ArgumentOutOfRangeException(nameof(sender));
            Sender = sender;
            Setting = setting;
            Argument = Value = 0;
            Option = option;
            Choice = choice;
        }

        public int Sender { get; }
        public C3LobbySetting Setting { get; }
        public int Argument { get; }
        public int Value { get; }
        public string Option { get; }
        public string Choice { get; }

        public C3LobbyProposal From(int sender) => Named(Setting)
            ? new C3LobbyProposal(sender, Setting, Option, Choice)
            : new C3LobbyProposal(sender, Setting, Argument, Value);
    }

    // A member waits for players who are not ready: a nudge, or a start
    // they hold up. The host puts the sender's own id in Sender and only
    // ever sends it a start of its own.
    public readonly struct C3LobbyNudge
    {
        public C3LobbyNudge(int sender, bool start, IReadOnlyList<int> players)
        {
            if (sender is < 0 or >= C3LobbyState.MaximumPlayers) throw new ArgumentOutOfRangeException(nameof(sender));
            if (players.Count is 0 or > C3LobbyState.MaximumPlayers) throw new ArgumentOutOfRangeException(nameof(players));
            foreach (int player in players)
                if (player is < 0 or >= C3LobbyState.MaximumPlayers) throw new ArgumentOutOfRangeException(nameof(players));
            Sender = sender;
            Start = start;
            Players = players;
        }

        public int Sender { get; }
        public bool Start { get; }
        public IReadOnlyList<int> Players { get; }
    }

    // Host to the requesting joiner: the request changed nothing.
    public readonly struct C3LobbyRequestRejected
    {
        internal C3LobbyRequestRejected(C3LobbyPacketKind request, C3LobbyRequestRejectReason reason)
        {
            Request = request;
            Reason = reason;
        }

        internal C3LobbyPacketKind Request { get; }
        public C3LobbyRequestRejectReason Reason { get; }
    }

    // A chunk of a line drawn on the room's map, as a match drawing streams
    // (C3PingSend.Draw): the sender's stroke, the chunk's place among its
    // chunks, where its points start in the line, and its points, 0..1 of
    // the map from its bottom left. The host fills in the sender and the
    // team it was drawn for, which keeps it whatever seat the drawer takes
    // later. A ping, as a match's point ping, is one point and no line.
    public readonly struct C3LobbyDraw
    {
        public C3LobbyDraw(int sender, int team, uint strokeId, uint sequence, uint offset, Unity.Mathematics.float2[] points,
            bool ping = false)
        {
            Sender = sender;
            Team = team;
            StrokeId = strokeId;
            Sequence = sequence;
            Offset = offset;
            Points = points;
            Ping = ping;
        }

        public static C3LobbyDraw PingAt(int sender, int team, Unity.Mathematics.float2 point) =>
            new(sender, team, 0, 0, 0, new[] { point }, ping: true);

        public int Sender { get; }
        public int Team { get; }
        public uint StrokeId { get; }
        public uint Sequence { get; }
        public uint Offset { get; }
        public Unity.Mathematics.float2[] Points { get; }
        public bool Ping { get; }
    }

    internal static class C3LobbyDrawCodec
    {
        public static byte[] Packet(in C3LobbyDraw message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Draw, message, Marshal);

        public static void Marshal(in C3LobbyDraw message, ref C3WireWriter writer)
        {
            writer.WriteByte(checked((byte)message.Sender));
            writer.WriteByte(checked((byte)message.Team));
            writer.WriteBoolean(message.Ping);
            writer.WriteVarUInt32(message.StrokeId);
            writer.WriteVarUInt32(message.Sequence);
            writer.WriteVarUInt32(message.Offset);
            int count = System.Math.Min(message.Points.Length, C3World.C3PingSend.MaximumChunkPoints);
            writer.WriteVarUInt32((uint)count);
            for (int index = 0; index < count; index++) writer.WriteFloat2(message.Points[index]);
        }

        public static C3LobbyDraw Unmarshal(ref C3WireReader reader) => reader.ReadComplete(Read);

        internal static C3LobbyDraw Read(ref C3WireReader reader)
        {
            int sender = reader.ReadByte();
            if (sender >= C3LobbyState.MaximumPlayers) throw new C3WireFormatException("The drawer is out of range.");
            int team = reader.ReadByte();
            if (team > C3LobbySeat.MaximumTeam) throw new C3WireFormatException("The drawing's team is out of range.");
            bool ping = reader.ReadBoolean();
            uint strokeId = reader.ReadVarUInt32();
            uint sequence = reader.ReadVarUInt32();
            uint offset = reader.ReadVarUInt32();
            uint count = reader.ReadVarUInt32();
            if (count > C3World.C3PingSend.MaximumChunkPoints) throw new C3WireFormatException("The drawing has too many points.");
            if (ping && count != 1) throw new C3WireFormatException("A ping is one point.");
            var points = new Unity.Mathematics.float2[count];
            for (int index = 0; index < points.Length; index++) points[index] = reader.ReadFloat2();
            return new C3LobbyDraw(sender, team, strokeId, sequence, offset, points, ping);
        }
    }

    // Joiner to host (the host replaces the sender) and host to every joiner.
    public readonly struct C3LobbyChat
    {
        public const int ServerSender = byte.MaxValue;

        public C3LobbyChat(int sender, string text, string name = "", long at = 0)
        {
            Sender = sender;
            Text = text;
            Name = name;
            At = at;
        }

        public int Sender { get; }
        public string Text { get; }
        public string Name { get; }
        public long At { get; }
    }

    // Host to a joiner, with the host's disconnect.
    public readonly struct C3LobbyKick
    {
        public C3LobbyKick(C3LobbyKickReason reason) => Reason = reason;
        public C3LobbyKickReason Reason { get; }
    }

    // Host to each joiner when the host starts: the setup, or the digest of
    // the save the room continues and the rules it continues with, and this
    // joiner's own credential, never another's. The joiner loads the
    // match's world from its server; the room ends with MatchServer once the
    // match server is up.
    public readonly struct C3LobbyStartMessage
    {
        public C3LobbyStartMessage(C3MatchSetup setup, C3JoinCredential credential)
        {
            Setup = setup;
            SaveDigest = null;
            Rules = setup.Rules;
            Credential = credential;
        }

        public C3LobbyStartMessage(byte[] saveDigest, C3MatchRules rules, C3JoinCredential credential)
        {
            Setup = null;
            SaveDigest = saveDigest.Length == C3SavedGame.DigestBytes
                ? saveDigest
                : throw new ArgumentException("A save digest is 32 bytes.", nameof(saveDigest));
            Rules = rules;
            Credential = credential;
        }

        // Exactly one of Setup and SaveDigest.
        public C3MatchSetup? Setup { get; }
        public byte[]? SaveDigest { get; }
        public C3MatchRules Rules { get; }
        public C3JoinCredential Credential { get; }
    }

    // Joiner to host after Start: its loading progress (C3LoadProgress).
    public readonly struct C3LobbyLoadProgress
    {
        public C3LobbyLoadProgress(long progress) => Progress = progress;
        public long Progress { get; }
    }

    // Host to each started joiner, with the host's disconnect: where the
    // match runs.
    public readonly struct C3LobbyMatchServer
    {
        public C3LobbyMatchServer(string serverAddress, ushort port)
        {
            ServerAddress = serverAddress;
            Port = port;
        }

        // Empty: the address the joiner reached the lobby at.
        public string ServerAddress { get; }
        public ushort Port { get; }
    }

    // A hosted room's controller to its server: a seat's kind, nation, team
    // or colour (the value), as a host sets it in its own room.
    public readonly struct C3LobbyControlSeat
    {
        public C3LobbyControlSeat(int seat, int value, string? bot = null, C3Nation? nation = null)
        {
            Seat = seat is >= 0 and < C3LobbyState.MaximumPlayers ? seat : throw new ArgumentOutOfRangeException(nameof(seat));
            Value = value is >= byte.MinValue and <= byte.MaxValue ? value : throw new ArgumentOutOfRangeException(nameof(value));
            Bot = bot == null || C3BotType.IsValidId(bot) ? bot : throw new ArgumentOutOfRangeException(nameof(bot));
            Nation = nation;
        }

        public int Seat { get; }

        // The seat kind, team or colour.
        public int Value { get; }

        // With a seat kind of Ai: the bot type id.
        public string? Bot { get; }

        // With a nation: the nation, null for random.
        public C3Nation? Nation { get; }
    }

    public readonly struct C3LobbyControlKick
    {
        public C3LobbyControlKick(int player, bool closeSeat)
        {
            Player = player >= 0 ? player : throw new ArgumentOutOfRangeException(nameof(player));
            CloseSeat = closeSeat;
        }

        public int Player { get; }
        public bool CloseSeat { get; }
    }

    // A hosted room's controller to its server: the generated world's settings.
    public readonly struct C3LobbyControlSettings
    {
        public C3LobbyControlSettings(C3LobbyMap map, C3MatchRules rules)
        {
            Map = map;
            Rules = rules;
        }

        public C3LobbyMap Map { get; }
        public C3MatchRules Rules { get; }
    }

    // What a room browser shows of a room: the LAN announcement and the
    // game coordinator's listing carry it.
    public readonly struct C3LobbySummary
    {
        public C3LobbySummary(string gameName, string hostName, int hostColor, int players, int seats,
            bool hasPassword, C3LobbyMap map, C3MatchRules rules, IReadOnlyList<C3LobbyRosterSeat>? roster = null)
        {
            Roster = roster ?? Array.Empty<C3LobbyRosterSeat>();
            GameName = gameName;
            HostName = hostName;
            HostColor = hostColor;
            Players = players;
            Seats = seats;
            HasPassword = hasPassword;
            Map = map;
            Rules = rules;
        }

        public string GameName { get; }
        public string HostName { get; }
        public int HostColor { get; }
        // The seats taken among Seats: humans and AI. Spectators count in
        // neither, so a room has a seat to join while Players < Seats.
        public int Players { get; }
        // The seats that are not Closed: Open, taken or not, and AI.
        public int Seats { get; }

        // Joining asks for the room's password.
        public bool HasPassword { get; }
        // Every seat in table order; only the online listing carries it.
        public IReadOnlyList<C3LobbyRosterSeat> Roster { get; }
        public C3LobbyMap Map { get; }
        public C3MatchRules Rules { get; }
        public string Resources => Rules.Resources;
        public string PeaceTime => Rules.PeaceTime;
        public bool Cheats => Rules.Cheats;

        // A generator's field in the one table a summary's rules and map
        // share: its key behind this, so a key this build does not know is
        // never taken for one.
        private const string FieldPrefix = "map.";

        public Dictionary<string, string> Settings()
        {
            Dictionary<string, string> values = Rules.SettingsMap();
            foreach (var value in Map.ToMap())
                values.Add(C3RoomOptions.GeneratorField(value.Key) ? FieldPrefix + value.Key : value.Key, value.Value);
            return values;
        }

        internal Dictionary<string, string> AnnouncementSettings()
        {
            Dictionary<string, string> values = Settings();
            // Generator fields can outgrow the shared settings table or
            // their keys can outgrow the text limit once prefixed.
            foreach (string key in new List<string>(values.Keys))
                if (key.StartsWith(FieldPrefix, StringComparison.Ordinal) &&
                    (values.Count > C3LobbySettingsCodec.MaximumEntries ||
                     Encoding.UTF8.GetByteCount(key) > C3LobbySettingsCodec.MaximumTextBytes))
                    values.Remove(key);
            return values;
        }

        public static (C3LobbyMap Map, C3MatchRules Rules) ParseSettings(IReadOnlyDictionary<string, string> values)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var rules = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var value in values)
            {
                if (value.Key.StartsWith(FieldPrefix, StringComparison.Ordinal)) map.Add(value.Key[FieldPrefix.Length..], value.Value);
                // What is neither the map's own nor a field is a rule's, and an unknown rule a format error.
                else if (C3LobbyMap.ContainsKey(value.Key) && !C3RoomOptions.GeneratorField(value.Key)) map.Add(value.Key, value.Value);
                else rules.Add(value.Key, value.Value);
            }
            return (C3LobbyMap.FromMap(map), C3MatchRules.Received(rules));
        }
    }

    // Host to the LAN, every second, as an unconnected broadcast.
    public readonly struct C3LobbyAnnounce
    {
        public C3LobbyAnnounce(int protocol, C3LobbySummary summary, ushort lobbyPort,
            bool started = false, string version = "")
        {
            Protocol = protocol;
            Summary = summary;
            LobbyPort = lobbyPort;
            Started = started;
            Version = version ?? string.Empty;
        }
        public int Protocol { get; }
        public C3LobbySummary Summary { get; }
        public ushort LobbyPort { get; }
        public bool Started { get; }
        public string Version { get; }
    }

    // A browser's send time, in its own Stopwatch ticks; only the browser reads it.
    public readonly struct C3LobbyDiscoveryPing
    {
        public C3LobbyDiscoveryPing(long sent) => Sent = sent;
        public long Sent { get; }
    }

    internal static class C3LobbyHelloCodec
    {
        public static byte[] Packet(in C3LobbyHello message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Hello, message, Marshal);

        public static void Marshal(in C3LobbyHello message, ref C3WireWriter writer)
        {
            C3NetworkProtocol.WriteVersion(ref writer, message.Protocol);
            writer.WriteClippedString(message.Build, C3LobbyProtocol.MaximumBuildBytes);
            writer.WriteClippedString(message.Name, C3LobbyProtocol.MaximumNameBytes);
            writer.WriteClippedString(message.Password, C3LobbyProtocol.MaximumPasswordBytes);
        }

        // The protocol goes first: a host reads it from any build's Hello.
        public static int ReadProtocol(C3WireReader reader) => C3NetworkProtocol.ReadVersion(ref reader);

        public static C3LobbyHello Unmarshal(ref C3WireReader reader)
        {
            int protocol = C3NetworkProtocol.ReadVersion(ref reader);
            string build = reader.ReadString(C3LobbyProtocol.MaximumBuildBytes);
            string name = reader.ReadString(C3LobbyProtocol.MaximumNameBytes);
            string password = reader.ReadString(C3LobbyProtocol.MaximumPasswordBytes);
            reader.EnsureComplete();
            return new C3LobbyHello(protocol, build, name, password);
        }
    }

    internal static class C3LobbyRejectedCodec
    {
        public static byte[] Packet(in C3LobbyRejected message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Rejected, message, Marshal);

        public static void Marshal(in C3LobbyRejected message, ref C3WireWriter writer) =>
            writer.WriteByte((byte)message.Reason);

        public static C3LobbyRejected Unmarshal(ref C3WireReader reader)
        {
            C3LobbyRejectReason reason = reader.ReadEnum<C3LobbyRejectReason>("rejection");
            reader.EnsureComplete();
            return new C3LobbyRejected(reason);
        }
    }

    internal static class C3LobbyStateCodec
    {
        public static byte[] Packet(in C3LobbyStateMessage message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.State, message, Marshal);

        // Seats, players, bot types, addons and a continued save also need
        // space in the same reliable message as the form.
        private const int MaximumFormBytes = C3LobbyProtocol.MaximumPayloadBytes - 16 * 1024;

        internal static void CheckForm(C3LobbyMap map, C3MatchRules rules, C3RoomOptions options)
        {
            // A lobby can build a snapshot on a worker while its presets load.
            var writer = new C3WireWriter(64, Allocator.Persistent);
            try
            {
                C3LobbyMapCodec.Marshal(map, ref writer);
                C3LobbyRulesCodec.Marshal(rules, ref writer);
                C3RoomOptionsCodec.Marshal(options, ref writer);
                if (writer.Length > MaximumFormBytes)
                    throw new C3WireFormatException("The room settings and options are too large.");
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static void CheckState(C3LobbySnapshot snapshot)
        {
            var writer = new C3WireWriter(64, Allocator.Temp);
            try
            {
                // Every recipient fits if the state fits with all nations visible.
                Marshal(new C3LobbyStateMessage(snapshot, 0), ref writer, hideNames: false);
            }
            finally
            {
                writer.Dispose();
            }
        }

        public static void Marshal(in C3LobbyStateMessage message, ref C3WireWriter writer) =>
            Marshal(message, ref writer, message.Snapshot.Rules.HideNames);

        private static void Marshal(in C3LobbyStateMessage message, ref C3WireWriter writer, bool hideNames)
        {
            int start = writer.Length;
            C3LobbySnapshot snapshot = message.Snapshot;
            writer.WriteByte(checked((byte)message.Recipient));
            writer.WriteClippedString(snapshot.GameName, C3LobbyProtocol.MaximumNameBytes);
            C3LobbyMapCodec.Marshal(snapshot.Map, ref writer);
            C3LobbyRulesCodec.Marshal(snapshot.Rules, ref writer);
            writer.WriteBoolean(message.WithOptions);
            if (message.WithOptions) C3RoomOptionsCodec.Marshal(snapshot.Options, ref writer);
            if (snapshot.BotTypes.Count > C3LobbyProtocol.MaximumBotTypes)
                throw new ArgumentException("The room offers too many bot types.", nameof(message));
            writer.WriteByte((byte)snapshot.BotTypes.Count);
            foreach (C3BotType bot in snapshot.BotTypes) C3BotTypeCodec.Marshal(bot, ref writer);
            if (snapshot.MissingBotTypes.Count > C3LobbyState.MaximumPlaying)
                throw new ArgumentException("The room keeps too many bot types.", nameof(message));
            writer.WriteByte((byte)snapshot.MissingBotTypes.Count);
            foreach (C3BotType bot in snapshot.MissingBotTypes) C3BotTypeCodec.Marshal(bot, ref writer);
            if (snapshot.Seats.Count != C3LobbyState.MaximumPlayers)
                throw new ArgumentException($"A room has {C3LobbyState.MaximumPlayers} seats.", nameof(message));
            // Hide opponent names hides the nation of every human seat but
            // the recipient's own and its team's.
            int team = snapshot.Player(message.Recipient) is { Seat: >= 0 } own ? snapshot.Seats[own.Seat].Team : 0;
            foreach (C3LobbySeat seat in snapshot.Seats)
            {
                writer.WriteByte((byte)seat.Kind);
                writer.WriteString(seat.Bot ?? string.Empty);
                writer.WriteByte(unchecked((byte)seat.Player));
                bool hidden = hideNames && seat.Kind != C3LobbySeatKind.Ai &&
                    seat.Player != message.Recipient && (team == 0 || seat.Team != team);
                C3LobbyProtocol.WriteNation(ref writer, hidden ? null : seat.Nation);
                writer.WriteByte((byte)seat.Team);
                writer.WriteByte((byte)seat.Color);
                writer.WriteVarUInt32((uint)seat.Order);
                if (seat.Bot != null) writer.WriteString(seat.NameKey ?? string.Empty);
            }

            writer.WriteByte(checked((byte)snapshot.Players.Count));
            foreach (C3LobbyPlayer player in snapshot.Players)
            {
                writer.WriteByte((byte)player.Id);
                writer.WriteClippedString(player.Name, C3LobbyProtocol.MaximumNameBytes);
                writer.WriteBoolean(player.IsHost);
                writer.WriteBoolean(player.Ready);
                writer.WriteBoolean(player.FullyReady);
                writer.WriteByte((byte)player.Seat);
                writer.WriteByte((byte)player.Download);
                writer.WriteByte((byte)player.DownloadPercent);
            }
            C3LobbyAssignmentsCodec.Marshal(snapshot.Assignments, ref writer);
            writer.WriteBoolean(snapshot.Save != null);
            if (snapshot.Save is { } save) C3LobbySaveCodec.Marshal(save, ref writer);
            writer.WriteBoolean(snapshot.SavePending);
            writer.WriteBoolean(snapshot.MapFailed);
            writer.WriteByte(checked((byte)snapshot.Addons.Count));
            foreach (C3RoomAddon addon in snapshot.Addons)
            {
                writer.WriteString(addon.Id);
                writer.WriteString(addon.Version);
                writer.WriteByte((byte)addon.State);
                writer.WriteBoolean(addon.Bot);
                writer.WriteBoolean(addon.Host);
            }
            writer.WriteByte((byte)snapshot.AddonSharing);
            writer.WriteVarUInt32(snapshot.PreviewRevision);
            if (writer.Length - start > C3LobbyProtocol.MaximumPayloadBytes - C3LobbyProtocol.HeaderSize)
                throw new C3WireFormatException("The room state is too large.");
        }

        public static C3LobbyStateMessage Unmarshal(ref C3WireReader reader) => Unmarshal(ref reader, null);

        // previous: the options the joiner holds, for a state without them.
        public static C3LobbyStateMessage Unmarshal(ref C3WireReader reader, C3RoomOptions? previous)
        {
            int recipient = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "recipient");
            string gameName = reader.ReadString(C3LobbyProtocol.MaximumNameBytes);
            C3LobbyMap map = C3LobbyMapCodec.Unmarshal(ref reader);
            C3MatchRules rules = C3LobbyRulesCodec.Unmarshal(ref reader);
            bool withOptions = reader.ReadBoolean();
            C3RoomOptions options = withOptions ? C3RoomOptionsCodec.Unmarshal(ref reader)
                : previous ?? throw new C3WireFormatException("The room's options have not arrived.");
            int botTypeCount = reader.ReadByte();
            if (botTypeCount > C3LobbyProtocol.MaximumBotTypes)
                throw new C3WireFormatException("The room offers too many bot types.");
            C3BotType[] botTypes = new C3BotType[botTypeCount];
            for (int index = 0; index < botTypes.Length; index++)
            {
                botTypes[index] = C3BotTypeCodec.Unmarshal(ref reader) ??
                    throw new C3WireFormatException("A room's bot type has no id.");
                if (C3BotTypes.Find(botTypes[..index], botTypes[index].Id) != null)
                    throw new C3WireFormatException("The room offers a bot type twice.");
            }

            int missingCount = reader.ReadByte();
            if (missingCount > C3LobbyState.MaximumPlaying)
                throw new C3WireFormatException("The room keeps too many bot types.");
            C3BotType[] missing = new C3BotType[missingCount];
            for (int index = 0; index < missing.Length; index++)
            {
                missing[index] = C3BotTypeCodec.Unmarshal(ref reader) ??
                    throw new C3WireFormatException("A room's bot type has no id.");
                if (C3BotTypes.Find(botTypes, missing[index].Id) != null ||
                    C3BotTypes.Find(missing[..index], missing[index].Id) != null)
                    throw new C3WireFormatException("The room keeps a bot type twice.");
            }

            C3LobbySeat[] seats = new C3LobbySeat[C3LobbyState.MaximumPlayers];
            for (int index = 0; index < seats.Length; index++)
            {
                C3LobbySeatKind kind = reader.ReadEnum<C3LobbySeatKind>("seat kind");
                string bot = reader.ReadString(C3BotType.MaximumIdBytes);
                if (bot.Length != 0 && C3BotTypes.Find(botTypes, bot) == null && C3BotTypes.Find(missing, bot) == null)
                    throw new C3WireFormatException("A seat's bot type is not one the room knows.");
                int player = unchecked((sbyte)reader.ReadByte());
                C3Nation? nation = C3LobbyProtocol.ReadNation(ref reader);
                int team = reader.ReadByte();
                int color = reader.ReadByte();
                uint order = reader.ReadVarUInt32();
                if (order > int.MaxValue) throw new C3WireFormatException("The seat order is out of range.");
                string nameKey = bot.Length != 0 ? reader.ReadString(C3RosterCountry.MaximumNameKeyBytes) : string.Empty;
                seats[index] = Valid(() => new C3LobbySeat(kind, bot.Length == 0 ? null : bot, player, nation, team,
                    color, (int)order, nameKey.Length == 0 ? null : nameKey), "seat");
            }

            int playerCount = reader.ReadByte();
            if (playerCount is 0 or > C3LobbyState.MaximumPlayers)
                throw new C3WireFormatException("The room's player count is invalid.");
            C3LobbyPlayer[] players = new C3LobbyPlayer[playerCount];
            bool recipientPresent = false;
            bool hostSeen = false;
            for (int index = 0; index < players.Length; index++)
            {
                int id = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "player id");
                string name = reader.ReadString(C3LobbyProtocol.MaximumNameBytes);
                bool host = reader.ReadBoolean();
                bool ready = reader.ReadBoolean();
                bool fullyReady = reader.ReadBoolean();
                int seat = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "seat");
                (C3LobbyDownload download, int downloadPercent) = C3LobbySetDownloadCodec.Read(ref reader);
                // One host at most: a hosted room's controller can be anyone.
                if (host && hostSeen || (index > 0 && id <= players[index - 1].Id) || seats[seat].Player != id)
                {
                    throw new C3WireFormatException("A room player is inconsistent.");
                }

                hostSeen |= host;
                recipientPresent |= id == recipient;
                players[index] = new C3LobbyPlayer(id, name, host, ready, seat, fullyReady, download, downloadPercent);
            }

            int seated = 0;
            foreach (C3LobbySeat seat in seats) seated += seat.HasPlayer ? 1 : 0;
            int[] assignments = C3LobbyAssignmentsCodec.Unmarshal(ref reader);
            C3SavedGame? save = reader.ReadBoolean() ? C3LobbySaveCodec.Unmarshal(ref reader) : null;
            bool savePending = reader.ReadBoolean();
            bool mapFailed = reader.ReadBoolean();
            var addons = new C3RoomAddon[reader.ReadByte()];
            for (int index = 0; index < addons.Length; index++)
            {
                string id = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                string version = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                C3RoomAddonState addonState = reader.ReadEnum<C3RoomAddonState>("room addon state");
                addons[index] = new C3RoomAddon(id, version, addonState, reader.ReadBoolean(), reader.ReadBoolean());
            }
            C3Runtime.C3AddonSharing addonSharing = reader.ReadEnum<C3Runtime.C3AddonSharing>("addon sharing");
            uint previewRevision = reader.ReadVarUInt32();
            reader.EnsureComplete();
            if (seated != players.Length) throw new C3WireFormatException("A seat names a player who is not in the room.");
            if (!recipientPresent) throw new C3WireFormatException("The recipient is not in the room.");
            return new C3LobbyStateMessage(new C3LobbySnapshot(gameName, map, rules, seats, players, botTypes, assignments,
                save, missing, savePending, options, addons, mapFailed, addonSharing, previewRevision), recipient, withOptions);
        }

        internal static T Valid<T>(Func<T> create, string what)
        {
            try
            {
                return create();
            }
            catch (ArgumentException exception)
            {
                throw new C3WireFormatException($"The {what} is invalid: {exception.Message}");
            }
        }
    }

    internal static class C3LobbySettingsCodec
    {
        internal const int MaximumEntries = 256;
        internal const int MaximumTextBytes = 64;

        internal static bool FitsText(string text) => Encoding.UTF8.GetByteCount(text) <= MaximumTextBytes;

        public static void Marshal(IReadOnlyDictionary<string, string> values, ref C3WireWriter writer)
        {
            if (values.Count > MaximumEntries) throw new C3WireFormatException("Too many settings.");
            writer.WriteVarUInt32((uint)values.Count);
            foreach (var value in values)
            {
                if (!FitsText(value.Key) || !FitsText(value.Value))
                    throw new C3WireFormatException("Setting text is too long.");
                writer.WriteString(value.Key);
                writer.WriteString(value.Value);
            }
        }

        public static Dictionary<string, string> Unmarshal(ref C3WireReader reader)
        {
            uint count = reader.ReadVarUInt32();
            if (count > MaximumEntries) throw new C3WireFormatException("Too many settings.");
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (uint index = 0; index < count; index++)
            {
                string key = reader.ReadString(MaximumTextBytes);
                string value = reader.ReadString(MaximumTextBytes);
                if (!values.TryAdd(key, value)) throw new C3WireFormatException($"Duplicate setting '{key}'.");
            }
            return values;
        }
    }

    // An empty label fill or unavailability reason stands for none.
    internal static class C3RoomOptionsCodec
    {
        private const int MaximumOptions = byte.MaxValue;
        private const int MaximumValues = byte.MaxValue;
        private const int MaximumLabels = 4096, MaximumLabelBytes = 512;

        public static void Marshal(C3RoomOptions options, ref C3WireWriter writer)
        {
            if (options.Options.Count > MaximumOptions) throw new C3WireFormatException("Too many options.");
            if (options.Labels.Count > MaximumLabels) throw new C3WireFormatException("Too many option labels.");
            int start = writer.Length;
            writer.WriteByte((byte)options.Options.Count);
            foreach (C3RoomOption option in options.Options)
            {
                if (option.Values.Count > MaximumValues) throw new C3WireFormatException("Too many option values.");
                Text(option.Key, ref writer);
                Text(option.Label, ref writer);
                writer.WriteBoolean(option.Editable);
                writer.WriteByte((byte)option.Values.Count);
                foreach (C3RoomOptionValue value in option.Values)
                {
                    Text(value.Name, ref writer);
                    Text(value.Label, ref writer);
                    Text(value.LabelValue ?? string.Empty, ref writer);
                    Text(value.Unavailable ?? string.Empty, ref writer);
                }
                CheckSize(writer.Length - start);
            }
            writer.WriteVarUInt32((uint)options.Labels.Count);
            foreach ((string key, IReadOnlyDictionary<string, string> byLocale) in options.Labels)
            {
                Text(key, ref writer);
                if (byLocale.Count > byte.MaxValue) throw new C3WireFormatException("Too many locales for an option label.");
                writer.WriteByte((byte)byLocale.Count);
                foreach ((string locale, string text) in byLocale)
                {
                    Text(locale, ref writer);
                    writer.WriteClippedString(text, MaximumLabelBytes);
                }
                CheckSize(writer.Length - start);
            }
        }

        public static C3RoomOptions Unmarshal(ref C3WireReader reader)
        {
            int count = reader.ReadByte();
            var options = new C3RoomOption[count];
            for (int index = 0; index < count; index++)
            {
                string key = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                string label = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                bool editable = reader.ReadBoolean();
                int valueCount = reader.ReadByte();
                var values = new C3RoomOptionValue[valueCount];
                for (int value = 0; value < valueCount; value++)
                {
                    string name = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                    string text = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                    string fill = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                    string unavailable = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                    values[value] = new C3RoomOptionValue(name, text, fill.Length == 0 ? null : fill,
                        unavailable.Length == 0 ? null : unavailable);
                }

                options[index] = new C3RoomOption(key, label, values, editable);
            }

            uint labelCount = reader.ReadVarUInt32();
            if (labelCount > MaximumLabels) throw new C3WireFormatException("Too many option labels.");
            var labels = new Dictionary<string, IReadOnlyDictionary<string, string>>();
            for (int index = 0; index < labelCount; index++)
            {
                string key = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                int locales = reader.ReadByte();
                var byLocale = new Dictionary<string, string>();
                for (int locale = 0; locale < locales; locale++)
                    byLocale[reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes)] = reader.ReadString(MaximumLabelBytes);
                labels[key] = byLocale;
            }

            return new C3RoomOptions(options, labels);
        }

        private static void CheckSize(int bytes)
        {
            if (bytes > C3LobbyProtocol.MaximumPayloadBytes)
                throw new C3WireFormatException("The room options are too large.");
        }

        private static void Text(string text, ref C3WireWriter writer)
        {
            if (Encoding.UTF8.GetByteCount(text) > C3LobbySettingsCodec.MaximumTextBytes)
                throw new C3WireFormatException("Option text is too long.");
            writer.WriteString(text);
        }
    }

    // The options as settings, then the content rules as one text: their
    // lists outgrow a setting.
    internal static class C3LobbyRulesCodec
    {
        internal const int MaximumContentBytes = 32 * 1024;

        public static void Marshal(C3MatchRules rules, ref C3WireWriter writer)
        {
            C3LobbySettingsCodec.Marshal(rules.SettingsMap(), ref writer);
            string text = ContentText(rules.Content);
            if (Encoding.UTF8.GetByteCount(text) > MaximumContentBytes)
                throw new C3WireFormatException("The content rules are too long.");
            writer.WriteString(text);
        }

        public static C3MatchRules Unmarshal(ref C3WireReader reader)
        {
            Dictionary<string, string> values = C3LobbySettingsCodec.Unmarshal(ref reader);
            string content = reader.ReadString(MaximumContentBytes);
            try
            {
                foreach (var rule in C3MatchArgument.Read(content, C3MatchContentRules.Keys))
                    values.Add(rule.Key, rule.Value);
                return C3MatchRules.Received(values);
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                throw new C3WireFormatException(exception.Message);
            }
        }

        // The content rules as one text: their lists outgrow a setting.
        internal static string ContentText(C3MatchContentRules content)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            content.AddTo(values);
            return C3MatchArgument.Write(values);
        }

        internal static C3MatchContentRules Content(string text)
        {
            try
            {
                return C3MatchContentRules.FromMap(C3MatchArgument.Read(text, C3MatchContentRules.Keys));
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                throw new C3WireFormatException(exception.Message);
            }
        }
    }

    internal static class C3LobbyMapCodec
    {
        // Local history can hold fields from several generators. Give the
        // server the map's own settings and the likely generator fields
        // first, leaving their availability for the server to decide.
        internal static C3LobbyMap FitControlMap(C3LobbyMap map, IEnumerable<string> preferredFields)
        {
            Dictionary<string, string> fitted = map.ToMap();
            foreach (string field in map.Values.Keys) fitted.Remove(field);
            if (!C3LobbySettingsCodec.FitsText(fitted["nation-pool-nations"]))
            {
                fitted["nation-pool"] = C3MatchArgument.EnumName(C3NationPoolMode.Blacklist);
                fitted["nation-pool-nations"] = string.Empty;
            }
            IEnumerable<string> keys = preferredFields.Prepend(C3MapSettings.Generator).Concat(map.Values.Keys);
            foreach (string key in keys.Distinct(StringComparer.Ordinal))
            {
                if (fitted.Count == C3LobbySettingsCodec.MaximumEntries) break;
                if (map.Values.TryGetValue(key, out string value) && C3LobbySettingsCodec.FitsText(key) &&
                    C3LobbySettingsCodec.FitsText(value))
                    fitted.Add(key, value);
            }
            return C3LobbyMap.FromMap(fitted);
        }

        public static void Marshal(C3LobbyMap map, ref C3WireWriter writer) =>
            C3LobbySettingsCodec.Marshal(map.ToMap(), ref writer);

        public static C3LobbyMap Unmarshal(ref C3WireReader reader)
        {
            try { return C3LobbyMap.FromMap(C3LobbySettingsCodec.Unmarshal(ref reader)); }
            catch (FormatException exception) { throw new C3WireFormatException(exception.Message); }
        }
    }

    internal static class C3LobbyAssignmentsCodec
    {
        public static byte[] Packet(IReadOnlyList<int> assignments) => C3LobbyProtocol.Packet(
            C3LobbyPacketKind.ControlAssignments, assignments,
            (in IReadOnlyList<int> values, ref C3WireWriter writer) => Marshal(values, ref writer));

        public static void Marshal(IReadOnlyList<int> assignments, ref C3WireWriter writer)
        {
            writer.WriteByte(checked((byte)assignments.Count));
            foreach (int point in assignments) writer.WriteInt32(point);
        }

        public static int[] Unmarshal(ref C3WireReader reader)
        {
            int count = reader.ReadByte();
            if (count is not (0 or C3LobbyState.MaximumPlayers)) throw new C3WireFormatException("Invalid assignment count.");
            int[] points = new int[count];
            for (int index = 0; index < count; index++) points[index] = reader.ReadInt32();
            return points;
        }
    }

    // ControlSeat, ControlNation, ControlTeam and ControlColour share it.
    internal static class C3LobbyControlSeatCodec
    {
        public static byte[] Packet(C3LobbyPacketKind kind, in C3LobbyControlSeat message) =>
            C3LobbyProtocol.Packet(kind, message, Marshal);

        public static void Marshal(in C3LobbyControlSeat message, ref C3WireWriter writer)
        {
            writer.WriteByte((byte)message.Seat);
            writer.WriteByte((byte)message.Value);
            writer.WriteString(message.Bot ?? string.Empty);
            C3LobbyProtocol.WriteNation(ref writer, message.Nation);
        }

        public static C3LobbyControlSeat Unmarshal(ref C3WireReader reader)
        {
            int seat = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "seat");
            int value = reader.ReadByte();
            string bot = reader.ReadString(C3BotType.MaximumIdBytes);
            C3Nation? nation = C3LobbyProtocol.ReadNation(ref reader);
            reader.EnsureComplete();
            return C3LobbyStateCodec.Valid(() => new C3LobbyControlSeat(seat, value, bot.Length == 0 ? null : bot, nation),
                "seat control");
        }
    }

    internal static class C3LobbyControlKickCodec
    {
        public static byte[] Packet(in C3LobbyControlKick message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.ControlKick, message, Marshal);

        public static void Marshal(in C3LobbyControlKick message, ref C3WireWriter writer)
        {
            writer.WriteVarUInt32((uint)message.Player);
            writer.WriteBoolean(message.CloseSeat);
        }

        public static C3LobbyControlKick Unmarshal(ref C3WireReader reader)
        {
            uint player = reader.ReadVarUInt32();
            bool closeSeat = reader.ReadBoolean();
            reader.EnsureComplete();
            if (player > int.MaxValue) throw new C3WireFormatException("The player is out of range.");
            return new C3LobbyControlKick((int)player, closeSeat);
        }
    }

    internal static class C3LobbyControlAddonsCodec
    {
        public static byte[] Packet(IReadOnlyList<(string Id, bool On)> turned) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.ControlAddons, turned,
                (in IReadOnlyList<(string Id, bool On)> message, ref C3WireWriter writer) =>
                {
                    if (message.Count is 0 or > C3MatchRules.MaximumAddons * 2)
                        throw new ArgumentOutOfRangeException(nameof(turned), "One apply turns one to a few dozen addons.");
                    writer.WriteVarUInt32((uint)message.Count);
                    foreach ((string id, bool on) in message)
                    {
                        writer.WriteString(id);
                        writer.WriteBoolean(on);
                    }
                });

        public static (string Id, bool On)[] Unmarshal(ref C3WireReader reader)
        {
            uint count = reader.ReadVarUInt32();
            if (count is 0 or > C3MatchRules.MaximumAddons * 2)
                throw new C3WireFormatException("The addon count is out of range.");
            var turned = new (string Id, bool On)[count];
            for (int index = 0; index < turned.Length; index++)
                turned[index] = (reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes), reader.ReadBoolean());
            reader.EnsureComplete();
            return turned;
        }
    }

    internal static class C3LobbyControlSettingsCodec
    {
        public static byte[] Packet(in C3LobbyControlSettings message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.ControlSettings, message, Marshal);

        public static void Marshal(in C3LobbyControlSettings message, ref C3WireWriter writer)
        {
            C3LobbyMapCodec.Marshal(message.Map, ref writer);
            C3LobbyRulesCodec.Marshal(message.Rules, ref writer);
        }

        public static C3LobbyControlSettings Unmarshal(ref C3WireReader reader)
        {
            C3LobbyMap map = C3LobbyMapCodec.Unmarshal(ref reader);
            C3MatchRules rules = C3LobbyRulesCodec.Unmarshal(ref reader);
            reader.EnsureComplete();
            return new C3LobbyControlSettings(map, rules);
        }
    }

    internal static class C3LobbySetSpectatorCodec
    {
        public static byte[] Packet(in C3LobbySetSpectator message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.SetSpectator, message, Marshal);

        public static void Marshal(in C3LobbySetSpectator message, ref C3WireWriter writer) =>
            writer.WriteBoolean(message.Spectating);

        public static C3LobbySetSpectator Unmarshal(ref C3WireReader reader)
        {
            bool spectating = reader.ReadBoolean();
            reader.EnsureComplete();
            return new C3LobbySetSpectator(spectating);
        }
    }

    internal static class C3LobbySetReadyCodec
    {
        public static byte[] Packet(in C3LobbySetReady message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.SetReady, message, Marshal);

        public static void Marshal(in C3LobbySetReady message, ref C3WireWriter writer)
        {
            writer.WriteBoolean(message.Ready);
            writer.WriteBoolean(message.Fully);
            writer.WriteBoolean(message.SaveDigest != null);
            if (message.SaveDigest is { } digest) writer.WriteBytes(digest);
            writer.WriteBoolean(message.Addons != null);
            if (message.Addons is { } addons) writer.WriteBytes(addons);
        }

        public static C3LobbySetReady Unmarshal(ref C3WireReader reader)
        {
            bool ready = reader.ReadBoolean();
            bool fully = reader.ReadBoolean();
            byte[]? digest = reader.ReadBoolean() ? reader.ReadBytes(C3SavedGame.DigestBytes) : null;
            byte[]? addons = reader.ReadBoolean() ? reader.ReadBytes(C3RoomAddon.HeldBytes) : null;
            reader.EnsureComplete();
            return new C3LobbySetReady(ready, digest, fully, addons);
        }
    }

    internal static class C3LobbySetNationCodec
    {
        public static byte[] Packet(in C3LobbySetNation message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.SetNation, message, Marshal);

        public static void Marshal(in C3LobbySetNation message, ref C3WireWriter writer) =>
            C3LobbyProtocol.WriteNation(ref writer, message.Nation);

        public static C3LobbySetNation Unmarshal(ref C3WireReader reader)
        {
            C3Nation? nation = C3LobbyProtocol.ReadNation(ref reader);
            reader.EnsureComplete();
            return new C3LobbySetNation(nation);
        }
    }

    internal static class C3LobbySetTeamCodec
    {
        public static byte[] Packet(in C3LobbySetTeam message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.SetTeam, message, Marshal);

        public static void Marshal(in C3LobbySetTeam message, ref C3WireWriter writer) =>
            writer.WriteByte((byte)message.Team);

        public static C3LobbySetTeam Unmarshal(ref C3WireReader reader)
        {
            int team = C3LobbyProtocol.ReadIndex(ref reader, C3LobbySeat.MaximumTeam + 1, "team");
            reader.EnsureComplete();
            return new C3LobbySetTeam(team);
        }
    }

    internal static class C3LobbySetColourCodec
    {
        public static byte[] Packet(in C3LobbySetColour message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.SetColour, message, Marshal);

        public static void Marshal(in C3LobbySetColour message, ref C3WireWriter writer) =>
            writer.WriteByte((byte)message.Colour);

        public static C3LobbySetColour Unmarshal(ref C3WireReader reader)
        {
            int colour = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.Colours, "colour");
            reader.EnsureComplete();
            return new C3LobbySetColour(colour);
        }
    }

    internal static class C3LobbyProposalCodec
    {
        public static byte[] Packet(in C3LobbyProposal message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Propose, message, Marshal);

        public static void Marshal(in C3LobbyProposal message, ref C3WireWriter writer)
        {
            writer.WriteByte((byte)message.Sender);
            writer.WriteByte((byte)message.Setting);
            if (message.Setting == C3LobbySetting.Content)
            {
                // Clipped, it would ask for other restrictions than drafted.
                if (Encoding.UTF8.GetByteCount(message.Choice) > C3LobbyRulesCodec.MaximumContentBytes)
                    throw new C3WireFormatException("The proposed restrictions are too long.");
                writer.WriteString(message.Choice);
                return;
            }
            if (message.Setting == C3LobbySetting.NationPool)
            {
                if (!C3LobbySettingsCodec.FitsText(message.Choice)) throw new C3WireFormatException("The proposed pool is too long.");
                writer.WriteString(message.Option);
                writer.WriteString(message.Choice);
                return;
            }
            if (C3LobbyProposal.Named(message.Setting))
            {
                writer.WriteClippedString(message.Option, C3LobbySettingsCodec.MaximumTextBytes);
                writer.WriteClippedString(message.Choice, C3LobbySettingsCodec.MaximumTextBytes);
                return;
            }

            writer.WriteByte((byte)message.Argument);
            writer.WriteVarUInt32((uint)message.Value);
        }

        public static C3LobbyProposal Unmarshal(ref C3WireReader reader)
        {
            int sender = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "proposer");
            C3LobbySetting setting = reader.ReadEnum<C3LobbySetting>("setting");
            if (setting == C3LobbySetting.Content)
            {
                string text = reader.ReadString(C3LobbyRulesCodec.MaximumContentBytes);
                reader.EnsureComplete();
                // Written again as the room writes rules, a text can outgrow
                // the limit (escapes, case): refused here, before it is relayed.
                C3MatchContentRules content = C3LobbyRulesCodec.Content(text);
                if (!C3LobbyProposal.FitsContent(content)) throw new C3WireFormatException("The proposed restrictions are too long.");
                return C3LobbyProposal.ForContent(sender, content);
            }
            if (setting == C3LobbySetting.NationPool)
            {
                string mode = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                string nations = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                reader.EnsureComplete();
                try
                {
                    return C3LobbyProposal.ForNationPool(sender, C3NationPool.Parse(mode, nations));
                }
                catch (Exception exception) when (exception is FormatException or ArgumentException)
                {
                    throw new C3WireFormatException("The proposed pool is invalid: " + exception.Message);
                }
            }
            if (C3LobbyProposal.Named(setting))
            {
                string option = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                string choice = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                reader.EnsureComplete();
                return setting switch
                {
                    C3LobbySetting.Addon => C3LobbyProposal.ForAddon(sender, option, choice),
                    C3LobbySetting.Point => C3LobbyProposal.Pointing(sender, option, choice),
                    _ => new C3LobbyProposal(sender, option, choice)
                };
            }

            int argument = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyProposal.MaximumArgument + 1, "argument");
            uint value = reader.ReadVarUInt32();
            reader.EnsureComplete();
            if (value > C3LobbyProposal.MaximumValue) throw new C3WireFormatException("The proposed value is out of range.");
            return new C3LobbyProposal(sender, setting, argument, (int)value);
        }
    }

    internal static class C3LobbyNudgeCodec
    {
        public static byte[] Packet(in C3LobbyNudge message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Nudge, message, Marshal);

        public static void Marshal(in C3LobbyNudge message, ref C3WireWriter writer)
        {
            writer.WriteByte((byte)message.Sender);
            writer.WriteBoolean(message.Start);
            writer.WriteByte((byte)message.Players.Count);
            foreach (int player in message.Players) writer.WriteByte((byte)player);
        }

        public static C3LobbyNudge Unmarshal(ref C3WireReader reader)
        {
            int sender = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "nudger");
            bool start = reader.ReadBoolean();
            int count = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers + 1, "nudged count");
            if (count == 0) throw new C3WireFormatException("A nudge names nobody.");
            var players = new int[count];
            for (int index = 0; index < count; index++)
                players[index] = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "nudged player");
            reader.EnsureComplete();
            return new C3LobbyNudge(sender, start, players);
        }
    }

    internal static class C3LobbyRequestRejectedCodec
    {
        public static byte[] Packet(in C3LobbyRequestRejected message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.RequestRejected, message, Marshal);

        public static void Marshal(in C3LobbyRequestRejected message, ref C3WireWriter writer)
        {
            writer.WriteByte((byte)message.Request);
            writer.WriteByte((byte)message.Reason);
        }

        public static C3LobbyRequestRejected Unmarshal(ref C3WireReader reader)
        {
            C3LobbyPacketKind request = reader.ReadEnum<C3LobbyPacketKind>("request");
            C3LobbyRequestRejectReason reason = reader.ReadEnum<C3LobbyRequestRejectReason>("reason");
            reader.EnsureComplete();
            return new C3LobbyRequestRejected(request, reason);
        }
    }

    internal static class C3LobbyChatCodec
    {
        public static byte[] Packet(in C3LobbyChat message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Chat, message, Marshal);

        public static void Marshal(in C3LobbyChat message, ref C3WireWriter writer)
        {
            writer.WriteByte(checked((byte)message.Sender));
            writer.WriteClippedString(message.Text, C3LobbyProtocol.MaximumChatBytes);
            writer.WriteClippedString(message.Name, C3LobbyProtocol.MaximumNameBytes);
            writer.WriteVarInt64(message.At);
        }

        public static C3LobbyChat Unmarshal(ref C3WireReader reader) => reader.ReadComplete(Read);

        internal static C3LobbyChat Read(ref C3WireReader reader)
        {
            int sender = reader.ReadByte();
            if (sender >= C3LobbyState.MaximumPlayers && sender != C3LobbyChat.ServerSender)
                throw new C3WireFormatException("The chat sender is out of range.");
            string text = reader.ReadString(C3LobbyProtocol.MaximumChatBytes);
            string name = reader.ReadString(C3LobbyProtocol.MaximumNameBytes);
            long at = reader.ReadVarInt64();
            return new C3LobbyChat(sender, text, name, at);
        }
    }

    internal static class C3LobbyMotdCodec
    {
        public static byte[] Packet(string motd) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Motd, motd, Marshal);

        private static void Marshal(in string motd, ref C3WireWriter writer) =>
            writer.WriteClippedString(motd, C3LobbyProtocol.MaximumMotdBytes);

        public static string Unmarshal(ref C3WireReader reader) =>
            reader.ReadComplete(static (ref C3WireReader body) => body.ReadString(C3LobbyProtocol.MaximumMotdBytes));
    }

    internal static class C3LobbyChatHistoryCodec
    {
        public static byte[] Packet(IReadOnlyList<C3LobbyChat> messages) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.ChatHistory, messages, Marshal);

        private static void Marshal(in IReadOnlyList<C3LobbyChat> messages, ref C3WireWriter writer)
        {
            writer.WriteByte(checked((byte)messages.Count));
            foreach (C3LobbyChat message in messages)
                C3LobbyChatCodec.Marshal(message, ref writer);
        }

        public static C3LobbyChat[] Unmarshal(ref C3WireReader reader)
        {
            int count = reader.ReadByte();
            if (count > C3ChatHistory<C3LobbyChat>.Limit) throw new C3WireFormatException("Too many chat messages.");
            var messages = new C3LobbyChat[count];
            for (int index = 0; index < count; index++)
                messages[index] = C3LobbyChatCodec.Read(ref reader);
            reader.EnsureComplete();
            return messages;
        }
    }

    internal static class C3LobbyKickCodec
    {
        public static byte[] Packet(in C3LobbyKick message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Kick, message, Marshal);

        public static void Marshal(in C3LobbyKick message, ref C3WireWriter writer) =>
            writer.WriteByte((byte)message.Reason);

        public static C3LobbyKick Unmarshal(ref C3WireReader reader)
        {
            C3LobbyKickReason reason = reader.ReadEnum<C3LobbyKickReason>("kick reason");
            reader.EnsureComplete();
            return new C3LobbyKick(reason);
        }
    }

    internal static class C3LobbyStartCodec
    {
        // A query expands each UTF-8 byte to at most three ASCII characters.
        // This covers all bot fields plus slot/nation/team/color and the
        // map/rules items; the count includes each public flag and its value.
        private const int MaximumSetupBytes = 4096;
        private const int MaximumSetupItems = 4 + 2 * C3LobbyState.MaximumPlaying;

        public static byte[] Packet(in C3LobbyStartMessage message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Start, message, Marshal);

        public static void Marshal(in C3LobbyStartMessage message, ref C3WireWriter writer)
        {
            writer.WriteBoolean(message.SaveDigest != null);
            if (message.SaveDigest is { } digest)
            {
                writer.WriteBytes(digest);
                C3LobbyRulesCodec.Marshal(message.Rules, ref writer);
                writer.WriteBytes(message.Credential.ToBytes());
                return;
            }

            string[] items = message.Setup!.ToArguments();
            if (items.Length > MaximumSetupItems) throw new ArgumentException("The setup is too large.");
            writer.WriteVarUInt32((uint)items.Length);
            foreach (string item in items)
            {
                if (System.Text.Encoding.UTF8.GetByteCount(item) > MaximumSetupBytes) throw new ArgumentException("The setup item is too large.");
                writer.WriteString(item);
            }
            writer.WriteBytes(message.Credential.ToBytes());
        }

        public static C3LobbyStartMessage Unmarshal(ref C3WireReader reader)
        {
            if (reader.ReadBoolean())
            {
                byte[] digest = reader.ReadBytes(C3SavedGame.DigestBytes);
                C3MatchRules rules = C3LobbyRulesCodec.Unmarshal(ref reader);
                C3JoinCredential saveCredential = C3JoinCredential.FromBytes(reader.ReadBytes(C3JoinCredential.ByteCount));
                reader.EnsureComplete();
                if (!saveCredential.IsValid) throw new C3WireFormatException("The start credential is invalid.");
                return new C3LobbyStartMessage(digest, rules, saveCredential);
            }

            uint count = reader.ReadVarUInt32();
            if (count > MaximumSetupItems) throw new C3WireFormatException("Too many setup items.");
            var items = new string[count];
            for (int index = 0; index < items.Length; index++) items[index] = reader.ReadString(MaximumSetupBytes);
            C3MatchSetup setup;
            try
            {
                setup = C3MatchSetup.FromArguments(items);
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException or OverflowException)
            {
                throw new C3WireFormatException($"The start setup is invalid: {exception.Message}");
            }

            C3JoinCredential credential = C3JoinCredential.FromBytes(reader.ReadBytes(C3JoinCredential.ByteCount));
            reader.EnsureComplete();
            if (!credential.IsValid) throw new C3WireFormatException("The start credential is invalid.");
            return new C3LobbyStartMessage(setup, credential);
        }
    }

    // A save a room continues, as the room state carries it.
    internal static class C3LobbySaveCodec
    {
        private const int MaximumNationBytes = 16;

        // The save's name stays with the host.
        public static void Marshal(C3SavedGame save, ref C3WireWriter writer)
        {
            writer.WriteBytes(save.Digest);

            writer.WriteBoolean(save.Tick.HasValue);
            if (save.Tick is { } tick) writer.WriteVarUInt64(tick);
            writer.WriteBoolean(save.Unplayed);
            writer.WriteBoolean(save.Played);
            C3LobbyRulesCodec.Marshal(save.Rules, ref writer);
            writer.WriteByte(checked((byte)save.Countries.Count));
            foreach (C3SavedCountry country in save.Countries)
            {
                writer.WriteVarUInt32(country.Slot.Value);
                writer.WriteClippedString(country.Name, C3LobbyProtocol.MaximumNameBytes);
                writer.WriteClippedString(country.Nation, MaximumNationBytes);
                writer.WriteVarInt32(country.Team);
                writer.WriteVarInt32(country.Color);
                C3BotTypeCodec.Marshal(country.Bot, ref writer);
                if (country.Bot != null) writer.WriteString(country.NameKey ?? string.Empty);
            }
        }

        public static C3SavedGame Unmarshal(ref C3WireReader reader)
        {
            byte[] digest = reader.ReadBytes(C3SavedGame.DigestBytes);

            ulong? tick = reader.ReadBoolean() ? reader.ReadVarUInt64() : null;
            bool unplayed = reader.ReadBoolean();
            bool played = reader.ReadBoolean();
            C3MatchRules rules = C3LobbyRulesCodec.Unmarshal(ref reader);
            int count = reader.ReadByte();
            if (count is 0 or > C3LobbyState.MaximumPlaying) throw new C3WireFormatException("The save's country count is invalid.");
            var countries = new C3SavedCountry[count];
            for (int index = 0; index < count; index++)
            {
                uint slot = reader.ReadVarUInt32();
                string country = reader.ReadString(C3LobbyProtocol.MaximumNameBytes);
                string nation = reader.ReadString(MaximumNationBytes);
                int team = reader.ReadVarInt32();
                int color = reader.ReadVarInt32();
                C3BotType? bot = C3BotTypeCodec.Unmarshal(ref reader);
                string nameKey = bot != null ? reader.ReadString(C3RosterCountry.MaximumNameKeyBytes) : string.Empty;
                countries[index] = C3LobbyStateCodec.Valid(
                    () => new C3SavedCountry(new PlayerSlotId(slot), country, nation, team, color, bot,
                        nameKey.Length == 0 ? null : nameKey), "saved country");
            }

            return new C3SavedGame(string.Empty, digest, countries, tick, rules, unplayed, played: played);
        }
    }

    // NoRoomPreview: why the room has no map, where its generator said
    // (GeneratorRefusal); an empty key for any other failure.
    internal static class C3LobbyNoPreviewCodec
    {
        private const int MaximumArguments = 16;

        public static byte[] Packet(GeneratorRefusal? refusal) => C3LobbyProtocol.Packet(C3LobbyPacketKind.NoRoomPreview, refusal,
            (in GeneratorRefusal? value, ref C3WireWriter writer) =>
            {
                writer.WriteString(value?.Key ?? string.Empty);
                int count = Math.Min(value?.Arguments.Count ?? 0, MaximumArguments);
                writer.WriteByte((byte)count);
                foreach ((string name, string text) in value?.Arguments ?? new Dictionary<string, string>())
                {
                    if (count-- == 0) break;
                    writer.WriteString(name);
                    writer.WriteString(text);
                }
            });

        public static GeneratorRefusal? Unmarshal(ref C3WireReader reader)
        {
            string key = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
            var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
            int count = reader.ReadByte();
            if (count > MaximumArguments) throw new C3WireFormatException("A refusal names too many values.");
            for (int index = 0; index < count; index++)
            {
                string name = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
                arguments[name] = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
            }
            reader.EnsureComplete();
            return key.Length == 0 ? null : new GeneratorRefusal(key, arguments);
        }
    }

    // SaveTerrain: the save's digest, the map's size and the image.
    internal static class C3LobbySaveTerrainCodec
    {
        public static byte[] Packet(byte[] digest, C3SaveTerrain terrain) => C3LobbyProtocol.Packet(
            C3LobbyPacketKind.SaveTerrain, (digest, terrain), (in (byte[] Digest, C3SaveTerrain Terrain) value, ref C3WireWriter writer) =>
            {
                writer.WriteBytes(value.Digest);
                writer.WriteVarUInt32((uint)value.Terrain.MapWidth);
                writer.WriteVarUInt32((uint)value.Terrain.MapHeight);
                writer.WriteBytes(value.Terrain.Image);
            });

        public static (byte[] Digest, C3SaveTerrain Terrain) Unmarshal(ref C3WireReader reader)
        {
            byte[] digest = reader.ReadBytes(C3SavedGame.DigestBytes);
            uint width = reader.ReadVarUInt32();
            uint height = reader.ReadVarUInt32();
            if (width is 0 or > ushort.MaxValue || height is 0 or > ushort.MaxValue)
                throw new C3WireFormatException("The save's map size is invalid.");
            return (digest, new C3SaveTerrain(reader.ReadBytes(reader.RemainingBytes), (int)width, (int)height));
        }
    }

    // SavePreview: the save's digest, the seat's country (0: spectator), its
    // sight sources when fogged, and the markers it sees.
    internal static class C3LobbySavePreviewCodec
    {
        public static byte[] Packet(byte[] digest, C3SavePreview preview) => C3LobbyProtocol.Packet(
            C3LobbyPacketKind.SavePreview, (digest, preview),
            (in (byte[] Digest, C3SavePreview Preview) value, ref C3WireWriter writer) =>
                Marshal(value.Digest, value.Preview, ref writer));

        public static void Marshal(byte[] digest, C3SavePreview preview, ref C3WireWriter writer)
        {
            writer.WriteBytes(digest);
            writer.WriteVarUInt32(preview.Slot);
            writer.WriteBoolean(preview.Fog != null);
            if (preview.Fog is { } fog)
            {
                writer.WriteVarUInt32((uint)fog.Columns);
                writer.WriteVarUInt32((uint)fog.Rows);
                writer.WriteFloat2(fog.Origin);
                writer.WriteVarUInt32((uint)fog.Sources.Length);
                foreach (C3MatchMinimap.Source source in fog.Sources)
                {
                    writer.WriteVarUInt32((uint)source.Cell);
                    writer.WriteFixedUInt16(source.Radius);
                }
            }

            writer.WriteVarUInt32((uint)preview.Markers.Count);
            foreach (C3MatchMinimap.Marker marker in preview.Markers)
            {
                writer.WriteVarInt32((int)Unity.Mathematics.math.round(marker.X));
                writer.WriteVarInt32((int)Unity.Mathematics.math.round(marker.Z));
                writer.WriteByte(checked((byte)marker.Owner));
                writer.WriteBoolean(marker.Building);
            }
        }

        public static (byte[] Digest, C3SavePreview Preview) Unmarshal(ref C3WireReader reader)
        {
            byte[] digest = reader.ReadBytes(C3SavedGame.DigestBytes);
            uint slot = reader.ReadVarUInt32();
            if (slot > C3ControlSet.MaximumSlot) throw new C3WireFormatException("The preview's country is invalid.");
            C3MatchMinimap.Fog? fog = null;
            if (reader.ReadBoolean())
            {
                uint columns = reader.ReadVarUInt32();
                uint rows = reader.ReadVarUInt32();
                Unity.Mathematics.float2 origin = reader.ReadFloat2();
                uint count = reader.ReadVarUInt32();
                if (slot == 0 || columns == 0 || rows == 0 || ((long)columns + 1) * rows > C3MatchMinimap.MaximumCells ||
                    !Unity.Mathematics.math.all(Unity.Mathematics.math.isfinite(origin)) || count > C3SavePreview.MaximumSources)
                    throw new C3WireFormatException("The preview's sight is invalid.");
                var sources = new C3MatchMinimap.Source[count];
                for (int index = 0; index < sources.Length; index++)
                {
                    uint cell = reader.ReadVarUInt32();
                    ushort radius = reader.ReadFixedUInt16();
                    if (cell >= columns * rows || radius == 0) throw new C3WireFormatException("The preview's sight is invalid.");
                    sources[index] = new C3MatchMinimap.Source((int)cell, radius, 0);
                }

                fog = C3SavePreview.View(slot, (int)columns, (int)rows, origin, sources);
            }

            uint markers = reader.ReadVarUInt32();
            if (markers > C3SavePreview.MaximumMarkers) throw new C3WireFormatException("The preview has too many markers.");
            var seen = new C3MatchMinimap.Marker[markers];
            for (int index = 0; index < seen.Length; index++)
            {
                int x = reader.ReadVarInt32();
                int z = reader.ReadVarInt32();
                uint owner = reader.ReadByte();
                seen[index] = new C3MatchMinimap.Marker(new Unity.Mathematics.float2(x, z), owner, reader.ReadBoolean());
            }

            reader.EnsureComplete();
            return (digest, new C3SavePreview(slot, seen, fog));
        }
    }

    // SaveOffer: the save's digest and size; SaveReceived: the digest alone.
    internal static class C3LobbySaveOfferCodec
    {
        public static byte[] Packet(byte[] digest, long size) => C3LobbyProtocol.Packet(C3LobbyPacketKind.SaveOffer,
            (digest, size), (in (byte[] Digest, long Size) value, ref C3WireWriter writer) =>
            {
                writer.WriteBytes(value.Digest);
                writer.WriteVarUInt64((ulong)value.Size);
            });

        public static (byte[] Digest, long Size) Unmarshal(ref C3WireReader reader)
        {
            byte[] digest = reader.ReadBytes(C3SavedGame.DigestBytes);
            ulong size = reader.ReadVarUInt64();
            reader.EnsureComplete();
            if (size is 0 or > long.MaxValue) throw new C3WireFormatException("The save's size is invalid.");
            return (digest, (long)size);
        }

        public static byte[] Received(byte[] digest) => C3LobbyProtocol.Packet(C3LobbyPacketKind.SaveReceived, digest,
            (in byte[] value, ref C3WireWriter writer) => writer.WriteBytes(value));

        public static byte[] UnmarshalReceived(ref C3WireReader reader)
        {
            byte[] digest = reader.ReadBytes(C3SavedGame.DigestBytes);
            reader.EnsureComplete();
            return digest;
        }
    }

    internal static class C3LobbyControlAssignCodec
    {
        public static byte[] Packet(int seat, int player) => C3LobbyProtocol.Packet(C3LobbyPacketKind.ControlAssign,
            (seat, player), (in (int Seat, int Player) value, ref C3WireWriter writer) =>
            {
                writer.WriteByte(checked((byte)value.Seat));
                writer.WriteByte(checked((byte)value.Player));
            });

        public static (int Seat, int Player) Unmarshal(ref C3WireReader reader)
        {
            int seat = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "seat");
            int player = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "player");
            reader.EnsureComplete();
            return (seat, player);
        }
    }

    internal static class C3LobbySetDownloadCodec
    {
        public static byte[] Packet(C3LobbyDownload kind, int percent) => C3LobbyProtocol.Packet(C3LobbyPacketKind.SetDownload,
            (kind, percent), (in (C3LobbyDownload Kind, int Percent) value, ref C3WireWriter writer) =>
            {
                writer.WriteByte((byte)value.Kind);
                writer.WriteByte(checked((byte)value.Percent));
            });

        public static (C3LobbyDownload Kind, int Percent) Unmarshal(ref C3WireReader reader) => reader.ReadComplete(Read);

        public static (C3LobbyDownload Kind, int Percent) Read(ref C3WireReader reader)
        {
            byte kind = reader.ReadByte();
            byte percent = reader.ReadByte();
            if (kind > (byte)C3LobbyDownload.Addon || percent > 100)
                throw new C3WireFormatException("A room download is out of range.");
            return ((C3LobbyDownload)kind, percent);
        }
    }

    internal static class C3LobbyTakeSeatCodec
    {
        public static byte[] Packet(int seat) => C3LobbyProtocol.Packet(C3LobbyPacketKind.TakeSeat, seat,
            (in int value, ref C3WireWriter writer) => writer.WriteByte(checked((byte)value)));

        public static int Unmarshal(ref C3WireReader reader)
        {
            int seat = C3LobbyProtocol.ReadIndex(ref reader, C3LobbyState.MaximumPlayers, "seat");
            reader.EnsureComplete();
            return seat;
        }
    }

    // SaveWanted: the save's digest and the transfer id its messages carry
    // (C3SaveLane).
    // A joiner asks the room's server for one of the room's addons by id
    // and version, carried by a transfer id of its own.
    internal static class C3LobbyAddonWantedCodec
    {
        public static byte[] Packet(string id, string version, uint transfer) => C3LobbyProtocol.Packet(
            C3LobbyPacketKind.AddonWanted, (id, version, transfer),
            (in (string Id, string Version, uint Transfer) value, ref C3WireWriter writer) =>
            {
                writer.WriteString(value.Id);
                writer.WriteString(value.Version);
                writer.WriteVarUInt32(value.Transfer);
            });

        public static (string Id, string Version, uint Transfer) Unmarshal(ref C3WireReader reader)
        {
            string id = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
            string version = reader.ReadString(C3LobbySettingsCodec.MaximumTextBytes);
            uint transfer = reader.ReadVarUInt32();
            reader.EnsureComplete();
            return (id, version, transfer);
        }
    }

    internal static class C3LobbySaveWantedCodec
    {
        public static byte[] Packet(byte[] digest, uint transfer) => C3LobbyProtocol.Packet(C3LobbyPacketKind.SaveWanted,
            (digest, transfer), (in (byte[] Digest, uint Transfer) value, ref C3WireWriter writer) =>
            {
                writer.WriteBytes(value.Digest);
                writer.WriteVarUInt32(value.Transfer);
            });

        public static (byte[] Digest, uint Transfer) Unmarshal(ref C3WireReader reader)
        {
            byte[] digest = reader.ReadBytes(C3SavedGame.DigestBytes);
            uint transfer = reader.ReadVarUInt32();
            reader.EnsureComplete();
            return (digest, transfer);
        }
    }

    // What a hosted room's controller has its room continue: nothing (the
    // generated map), a save the controller sends by digest and size, or
    // one of the server's own matches by file name; each from a checkpoint's
    // tick, or the last saved.
    public readonly struct C3LobbyControlSave
    {
        public C3LobbyControlSave(byte[]? digest, long size, string? roomMatch, ulong? tick)
        {
            if (digest != null && (digest.Length != C3SavedGame.DigestBytes || size <= 0))
                throw new ArgumentException("A sent save has a digest and a size.", nameof(digest));
            if (digest != null && roomMatch != null)
                throw new ArgumentException("A pick is a sent save or a room match.", nameof(roomMatch));
            Digest = digest;
            Size = size;
            RoomMatch = roomMatch;
            Tick = tick;
        }

        public static C3LobbyControlSave None => new(null, 0, null, null);

        public byte[]? Digest { get; }
        public long Size { get; }
        public string? RoomMatch { get; }
        public ulong? Tick { get; }
    }

    internal static class C3LobbyControlSaveCodec
    {
        private const byte None = 0;
        private const byte Sent = 1;
        private const byte Room = 2;
        public const int MaximumMatchNameBytes = 128;

        public static byte[] Packet(in C3LobbyControlSave message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.ControlSave, message, Marshal);

        public static void Marshal(in C3LobbyControlSave message, ref C3WireWriter writer)
        {
            if (message.Digest is { } digest)
            {
                writer.WriteByte(Sent);
                writer.WriteBytes(digest);
                writer.WriteVarUInt64((ulong)message.Size);
            }
            else if (message.RoomMatch is { } name)
            {
                writer.WriteByte(Room);
                writer.WriteString(name);
            }
            else
            {
                writer.WriteByte(None);
                return;
            }

            writer.WriteBoolean(message.Tick.HasValue);
            if (message.Tick is { } tick) writer.WriteVarUInt64(tick);
        }

        public static C3LobbyControlSave Unmarshal(ref C3WireReader reader)
        {
            byte source = reader.ReadByte();
            byte[]? digest = null;
            ulong size = 0;
            string? name = null;
            switch (source)
            {
                case None:
                    reader.EnsureComplete();
                    return C3LobbyControlSave.None;
                case Sent:
                    digest = reader.ReadBytes(C3SavedGame.DigestBytes);
                    size = reader.ReadVarUInt64();
                    if (size is 0 or > long.MaxValue) throw new C3WireFormatException("The save's size is invalid.");
                    break;
                case Room:
                    name = reader.ReadString(MaximumMatchNameBytes);
                    if (name.Length == 0) throw new C3WireFormatException("The room match has no name.");
                    break;
                default:
                    throw new C3WireFormatException("The save's source is unknown.");
            }

            ulong? tick = reader.ReadBoolean() ? reader.ReadVarUInt64() : null;
            reader.EnsureComplete();
            return new C3LobbyControlSave(digest, (long)size, name, tick);
        }
    }

    // RoomMatches: the match files a hosted room's server may continue, newest
    // first, as its own listing reads them: each file's name, its metadata
    // as the file stores it, whether it is unfinished, and its checkpoints.
    // As many as one lobby packet holds.
    internal static class C3LobbyRoomMatchesCodec
    {
        private const int MaximumMetaBytes = 32 * 1024;
        private const int MaximumCheckpoints = 64;

        public static byte[] Packet(IReadOnlyList<C3MatchListing> listings)
        {
            // Each entry is encoded once; the packet takes them while their
            // running size fits.
            var entries = new List<byte[]>();
            int size = C3LobbyProtocol.HeaderSize + 1;
            foreach (C3MatchListing listing in listings)
            {
                if (entries.Count == byte.MaxValue) break;
                if (Encoding.UTF8.GetByteCount(System.IO.Path.GetFileName(listing.Path)) >
                    C3LobbyControlSaveCodec.MaximumMatchNameBytes) continue;
                byte[] entry = Entry(listing);
                if (size + entry.Length > C3LobbyProtocol.MaximumPayloadBytes) break;
                entries.Add(entry);
                size += entry.Length;
            }

            return C3LobbyProtocol.Packet(C3LobbyPacketKind.RoomMatches, entries,
                (in List<byte[]> kept, ref C3WireWriter writer) =>
                {
                    writer.WriteByte((byte)kept.Count);
                    foreach (byte[] entry in kept) writer.WriteBytes(entry);
                });
        }

        private static byte[] Entry(C3MatchListing listing)
        {
            C3WireWriter writer = new(1024, Allocator.Temp);
            try
            {
                writer.WriteString(System.IO.Path.GetFileName(listing.Path));
                byte[] meta = listing.Meta.ToJson();
                writer.WriteVarUInt32((uint)meta.Length);
                writer.WriteBytes(meta);
                writer.WriteBoolean(listing.Unfinished);
                int checkpoints = Math.Min(listing.Checkpoints.Count, MaximumCheckpoints);
                writer.WriteByte((byte)checkpoints);
                for (int index = 0; index < checkpoints; index++)
                {
                    C3MatchListingCheckpoint checkpoint = listing.Checkpoints[index];
                    writer.WriteBoolean(checkpoint.Auto);
                    writer.WriteVarUInt64(checkpoint.Tick);
                    writer.WriteVarUInt64((ulong)Math.Max(0, Math.Round(checkpoint.GameSeconds * 1000)));
                    writer.WriteVarUInt64((ulong)Math.Max(0, checkpoint.SavedAt.ToUniversalTime().Ticks));
                    C3LobbyRulesCodec.Marshal(checkpoint.Rules, ref writer);
                }

                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }

        // Each listing's path is the file's name alone: it lives on the server.
        public static List<C3MatchListing> Unmarshal(ref C3WireReader reader)
        {
            int count = reader.ReadByte();
            var listings = new List<C3MatchListing>(count);
            for (int index = 0; index < count; index++)
            {
                string name = reader.ReadString(C3LobbyControlSaveCodec.MaximumMatchNameBytes);
                uint length = reader.ReadVarUInt32();
                if (length > MaximumMetaBytes) throw new C3WireFormatException("The match metadata is too long.");
                C3MatchMeta meta;
                try
                {
                    meta = C3MatchMeta.FromJson(reader.ReadBytes((int)length));
                }
                catch (System.IO.InvalidDataException exception)
                {
                    throw new C3WireFormatException(exception.Message);
                }

                // The server keeps the images; the list shows none.
                meta.screenshot = meta.minimap = string.Empty;
                bool unfinished = reader.ReadBoolean();
                int checkpoints = reader.ReadByte();
                if (checkpoints > MaximumCheckpoints) throw new C3WireFormatException("Too many checkpoints.");
                var read = new C3MatchListingCheckpoint[checkpoints];
                for (int at = 0; at < checkpoints; at++)
                {
                    bool auto = reader.ReadBoolean();
                    ulong tick = reader.ReadVarUInt64();
                    double seconds = reader.ReadVarUInt64() / 1000.0;
                    ulong saved = reader.ReadVarUInt64();
                    if (saved > (ulong)DateTime.MaxValue.Ticks) throw new C3WireFormatException("The checkpoint's time is invalid.");
                    C3MatchRules rules = C3LobbyRulesCodec.Unmarshal(ref reader);
                    read[at] = new C3MatchListingCheckpoint(auto, tick, seconds,
                        new DateTime((long)saved, DateTimeKind.Utc).ToLocalTime(), rules);
                }

                if (name != System.IO.Path.GetFileName(name)) throw new C3WireFormatException("The room match name is a path.");
                listings.Add(new C3MatchListing(name, meta, unfinished, checkpoints: read, remote: true));
            }

            reader.EnsureComplete();
            return listings;
        }
    }

    internal static class C3LobbyLoadProgressCodec
    {
        public static byte[] Packet(in C3LobbyLoadProgress message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.LoadProgress, message, Marshal);

        public static void Marshal(in C3LobbyLoadProgress message, ref C3WireWriter writer) =>
            writer.WriteVarUInt64((ulong)message.Progress);

        public static C3LobbyLoadProgress Unmarshal(ref C3WireReader reader)
        {
            ulong progress = reader.ReadVarUInt64();
            reader.EnsureComplete();
            if (progress > long.MaxValue) throw new C3WireFormatException("The loading progress is out of range.");
            return new C3LobbyLoadProgress((long)progress);
        }
    }

    internal static class C3LobbyMatchServerCodec
    {
        private const int MaximumAddressBytes = 64;

        public static byte[] Packet(in C3LobbyMatchServer message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.MatchServer, message, Marshal);

        public static void Marshal(in C3LobbyMatchServer message, ref C3WireWriter writer)
        {
            writer.WriteString(message.ServerAddress);
            writer.WriteVarUInt32(message.Port);
        }

        public static C3LobbyMatchServer Unmarshal(ref C3WireReader reader)
        {
            string address = reader.ReadString(MaximumAddressBytes);
            uint port = reader.ReadVarUInt32();
            reader.EnsureComplete();
            if (port is 0 or > ushort.MaxValue) throw new C3WireFormatException("The match server port is invalid.");
            return new C3LobbyMatchServer(address, (ushort)port);
        }
    }

    internal static class C3LobbyAnnounceCodec
    {
        public static byte[] Packet(in C3LobbyAnnounce message) =>
            C3LobbyProtocol.Packet(C3LobbyPacketKind.Announce, message, Marshal);

        public static void Marshal(in C3LobbyAnnounce message, ref C3WireWriter writer)
        {
            C3LobbySummary summary = message.Summary;
            C3NetworkProtocol.WriteVersion(ref writer, message.Protocol);
            writer.WriteClippedString(summary.GameName, C3LobbyProtocol.MaximumNameBytes);
            writer.WriteClippedString(summary.HostName, C3LobbyProtocol.MaximumNameBytes);
            writer.WriteByte(checked((byte)summary.HostColor));
            writer.WriteByte(checked((byte)summary.Players));
            writer.WriteByte(checked((byte)summary.Seats));
            writer.WriteBoolean(summary.HasPassword);
            C3LobbySettingsCodec.Marshal(summary.AnnouncementSettings(), ref writer);
            writer.WriteVarUInt32(message.LobbyPort);
            writer.WriteBoolean(message.Started);
            writer.WriteClippedString(message.Version, C3LobbyProtocol.MaximumBuildBytes);
        }

        public static C3LobbyAnnounce Unmarshal(ref C3WireReader reader)
        {
            int protocol = C3NetworkProtocol.ReadVersion(ref reader);
            string gameName = reader.ReadString(C3LobbyProtocol.MaximumNameBytes);
            string hostName = reader.ReadString(C3LobbyProtocol.MaximumNameBytes);
            int hostColor = reader.ReadByte();
            int players = reader.ReadByte();
            int seats = reader.ReadByte();
            bool hasPassword = reader.ReadBoolean();
            C3LobbyMap map;
            C3MatchRules rules;
            try { (map, rules) = C3LobbySummary.ParseSettings(C3LobbySettingsCodec.Unmarshal(ref reader)); }
            catch (FormatException exception) { throw new C3WireFormatException(exception.Message); }
            uint port = reader.ReadVarUInt32();
            bool started = reader.ReadBoolean();
            string version = reader.ReadString(C3LobbyProtocol.MaximumBuildBytes);
            reader.EnsureComplete();
            if (players > seats || seats > C3LobbyState.MaximumPlayers || port is 0 or > ushort.MaxValue ||
                hostColor >= C3LobbyState.Colours)
                throw new C3WireFormatException("The room announcement is invalid.");
            return new C3LobbyAnnounce(protocol, new C3LobbySummary(gameName, hostName, hostColor, players,
                seats, hasPassword, map, rules), (ushort)port, started, version);
        }
    }

    // Ping and Pong carry the same payload.
    internal static class C3LobbyDiscoveryPingCodec
    {
        public static byte[] Packet(C3LobbyPacketKind kind, in C3LobbyDiscoveryPing message) =>
            C3LobbyProtocol.Packet(kind, message, Marshal);

        public static void Marshal(in C3LobbyDiscoveryPing message, ref C3WireWriter writer) =>
            writer.WriteVarUInt64((ulong)message.Sent);

        public static C3LobbyDiscoveryPing Unmarshal(ref C3WireReader reader)
        {
            ulong sent = reader.ReadVarUInt64();
            reader.EnsureComplete();
            if (sent > long.MaxValue) throw new C3WireFormatException("The ping time is out of range.");
            return new C3LobbyDiscoveryPing((long)sent);
        }
    }
}
