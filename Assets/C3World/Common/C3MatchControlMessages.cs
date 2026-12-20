// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;

namespace C3World
{
    // Match control: the lifecycle messages of a match, one packet kind each.

    // Server to client on every new connection.
    public readonly struct C3ServerHello
    {
        public C3ServerHello(
            int protocol,
            string build,
            Guid matchId,
            ushort ticksPerSecond,
            bool paused,
            float speed,
            bool speedAdjustable,
            bool waitingForPlayers,
            int? pausedBy = null,
            C3PauseHolds pauseHolds = C3PauseHolds.None,
            C3PauseRule pauseRule = C3PauseRule.Competitive,
            uint resumesIn = 0)
        {
            Protocol = protocol;
            Build = build ?? string.Empty;
            MatchId = matchId;
            TicksPerSecond = ticksPerSecond;
            Paused = paused;
            Speed = speed;
            SpeedAdjustable = speedAdjustable;
            WaitingForPlayers = waitingForPlayers;
            PausedBy = pausedBy;
            PauseHolds = pauseHolds;
            PauseRule = pauseRule;
            ResumesIn = resumesIn;
        }

        // The server's C3NetworkProtocol.Version.
        public int Protocol { get; }
        // The server's human-readable version (C3Build.Version) for logs and warnings.
        public string Build { get; }
        public Guid MatchId { get; }
        public ushort TicksPerSecond { get; }
        public bool Paused { get; }
        public float Speed { get; }

        // The host may change the speed: the Host can change speed rule is
        // on, or the match has one human.
        public bool SpeedAdjustable { get; }

        // The server is paused until every roster player has joined; the
        // SetPaused that resumes it ends the wait.
        public bool WaitingForPlayers { get; }

        // As in SetPaused.
        public int? PausedBy { get; }
        public C3PauseHolds PauseHolds { get; }
        public uint ResumesIn { get; }

        // The pause rule the server follows: Unlimited for a single human
        // whatever the match rule (C3MatchPlayersServer.PauseRule).
        public C3PauseRule PauseRule { get; }
    }

    // What holds a paused match besides the start hold; it runs once none
    // is left.
    [Flags]
    public enum C3PauseHolds : byte
    {
        None = 0,
        // A player's pause, or the authority's.
        Player = 1,
        // A playing player's drop.
        Drop = 2,
        // A single-player mission dialog is open.
        MissionDialog = 4,
        // The editor's Edit mode stops the match.
        Editing = 8
    }

    // How fast a dropped player's countdown to its surrender runs, the
    // server's and every client's alike.
    public static class C3AbsenceClock
    {
        // Match seconds per real second: the match clock's, none during the
        // start hold, and real time while only drops that no connected
        // playing player can lift hold the match, so it cannot stay paused
        // for good.
        public static double Rate(bool holdingStart, bool paused, C3PauseHolds holds, bool anyonePlayingConnected,
            float speed) =>
            holdingStart ? 0
            : holds == C3PauseHolds.Drop && !anyonePlayingConnected ? 1
            : paused || holds != C3PauseHolds.None ? 0
            : speed;
    }

    // Client to server: a request. Server to clients: the new state. One
    // message covers pause and resume because both carry the same state.
    public readonly struct C3SetPaused
    {
        public C3SetPaused(bool paused, bool waitingForPlayers = false, ulong startTick = 0, int? by = null,
            C3PauseHolds holds = C3PauseHolds.None, uint resumesIn = 0, bool resumedAutomatically = false)
        {
            Paused = paused;
            WaitingForPlayers = waitingForPlayers;
            StartTick = startTick;
            By = by;
            Holds = holds;
            ResumesIn = resumesIn;
            ResumedAutomatically = resumedAutomatically;
        }

        public bool Paused { get; }

        // Server to clients: the pause is the start hold, as in
        // ServerHello. A request leaves it false.
        public bool WaitingForPlayers { get; }

        // Server to clients, when the start hold ends: the match's first
        // tick. Every client starts its opening transition when its
        // presentation reaches it. Zero otherwise.
        public ulong StartTick { get; }

        // Server to clients: the roster index of the player who paused or
        // resumed; null when the server did, as when a player dropped. A
        // request leaves it null.
        public int? By { get; }

        // Server to clients: what holds the pause. A request leaves it None.
        public C3PauseHolds Holds { get; }

        // Server to clients: milliseconds until a paused match resumes by
        // itself (C3PauseAllowance.AutoResume); zero when it will not.
        public uint ResumesIn { get; }

        // Server to clients: a resume because the pause's time ran out.
        public bool ResumedAutomatically { get; }
    }

    // Server to the requesting client: its pause was refused, as it used
    // up its pauses (C3PauseAllowance) or the pause rule is Off.
    public readonly struct C3SetPausedRejected
    {
        public C3SetPausedRejected(uint wait)
        {
            Wait = wait;
        }

        // Seconds until the player may pause again; zero under Off.
        public uint Wait { get; }
    }

    // Server to clients: a hosted room's decided match ends in this many
    // seconds.
    public readonly struct C3MatchEndsIn
    {
        public C3MatchEndsIn(uint seconds)
        {
            Seconds = seconds;
        }

        public uint Seconds { get; }
    }

    // Client to server: this client has loaded and hidden its loading
    // screen.
    public readonly struct C3MatchLoaded
    {
    }

    // Client to server, while it loads: its loading progress
    // (C3LoadProgress). The start hold counts only a value higher than the
    // last, and gives up on a silent player.
    public readonly struct C3MatchLoading
    {
        public C3MatchLoading(long progress)
        {
            Progress = progress;
        }

        public long Progress { get; }
    }

    // Client to server: the host asks for a match speed.
    public readonly struct C3SetSpeed
    {
        public C3SetSpeed(float speed)
        {
            Speed = speed;
        }

        public float Speed { get; }
    }

    // Server to clients: the match speed changed.
    public readonly struct C3SpeedChanged
    {
        public C3SpeedChanged(float speed)
        {
            Speed = speed;
        }

        public float Speed { get; }
    }

    public enum C3SetSpeedRejectReason : byte
    {
        // Only the host player, and never a spectator, changes the speed.
        NotHost = 1,
        // The match rule fixes the speed.
        NotAdjustable = 2,
        // Outside C3MatchSpeeds.Minimum..Maximum.
        OutOfRange = 3
    }

    // Server to the requesting client: its SetSpeed changed nothing.
    public readonly struct C3SetSpeedRejected
    {
        public C3SetSpeedRejected(C3SetSpeedRejectReason reason)
        {
            Reason = reason;
        }

        public C3SetSpeedRejectReason Reason { get; }
    }

    // Client to server: the host sets the external spectators' admission
    // and delay for watchers that join from now on; those watching stay.
    public readonly struct C3SetSpectatorPolicy
    {
        public C3SetSpectatorPolicy(C3SpectatorsRule mode, string? password, C3SpectatorDelayRule delay)
        {
            Mode = mode;
            Password = password;
            Delay = delay;
        }

        public C3SpectatorsRule Mode { get; }

        // Null keeps the password, empty clears it.
        public string? Password { get; }
        public C3SpectatorDelayRule Delay { get; }
    }

    // Server to every player: the external spectators' admission in force,
    // on join and when the host changes it. Never the password.
    public readonly struct C3SpectatorPolicy
    {
        public C3SpectatorPolicy(C3SpectatorsRule mode, C3SpectatorDelayRule delay, bool hasPassword, bool available)
        {
            Mode = mode;
            Delay = delay;
            HasPassword = hasPassword;
            Available = available;
        }

        public C3SpectatorsRule Mode { get; }
        public C3SpectatorDelayRule Delay { get; }
        public bool HasPassword { get; }

        // The match broadcasts to external spectators: it did not start
        // with them off, so the host may change the policy.
        public bool Available { get; }
    }

    // Client to server: the host drops a watcher of the delayed broadcast
    // (WatcherId, C3MatchWatcher.Id) or releases a live in-room
    // spectator's seat (Player, its roster index); the other is unset.
    public readonly struct C3KickSpectator
    {
        public C3KickSpectator(uint watcherId, int player)
        {
            WatcherId = watcherId;
            Player = player;
        }

        public static C3KickSpectator Watcher(uint id) => new(id, -1);
        public static C3KickSpectator Seat(int player) => new(0, player);

        // Zero for a seat.
        public uint WatcherId { get; }

        // -1 for a watcher.
        public int Player { get; }
    }

    public enum C3SpectatorAdminRejectReason : byte
    {
        // Only a player that may control the match administers spectators.
        NotHost = 1,
        // The match started with external spectators off.
        NoStream = 2,
        // No such watcher or seat, or the seat is gone already.
        NotFound = 3,
        // The seat plays a country, or is the host's.
        PlayingSeat = 4
    }

    // Server to the requesting client: its spectator policy or kick changed
    // nothing.
    public readonly struct C3SpectatorAdminRejected
    {
        public C3SpectatorAdminRejected(C3SpectatorAdminRejectReason reason)
        {
            Reason = reason;
        }

        public C3SpectatorAdminRejectReason Reason { get; }
    }

    // Client to server: a chat line from the sender's player.
    public readonly struct C3ChatSend
    {
        public C3ChatSend(string text, bool alliesOnly = false)
        {
            Text = text;
            AlliesOnly = alliesOnly;
        }

        public string Text { get; }
        public bool AlliesOnly { get; }
    }

    // Server to eligible joined clients: a chat line and the roster index of
    // the player who wrote it.
    public readonly struct C3Chat
    {
        public const int ServerSender = byte.MaxValue;

        public C3Chat(int player, string text, bool alliesOnly = false, bool rateLimited = false)
        {
            Player = player;
            Text = text;
            AlliesOnly = alliesOnly;
            RateLimited = rateLimited;
        }

        public int Player { get; }
        public string Text { get; }
        public bool AlliesOnly { get; }
        public bool RateLimited { get; }
    }

    // What a ping marks: a map point, or an action of the sender's unit
    // control.
    public enum C3PingKind : byte
    {
        Point = 1,
        Action = 2,
        // A freehand line drawn on the minimap.
        Drawing = 3,
        // A part of the HUD that shows a fact (a resource, the population, a
        // unit's stat), by its topic; see C3PingTopics.
        Info = 4
    }

    // The kind of unit control cell an action ping names; its item is named
    // in each reader's own language where the reader can.
    public enum C3PingAction : byte
    {
        None = 0,
        Build = 1,
        Produce = 2,
        Research = 3,
        // Any other cell, named by its label alone.
        Command = 4
    }

    // Client to server: a ping from the sender's player. A point ping holds a
    // world X/Z point; an action ping that point (the building or selection
    // whose cell it names), its action, the item's nation and id, and the
    // sender's label for a reader that cannot name the item; a drawing its
    // line's world X/Z points, the first one its point. An action ping of a
    // plan says what the sender means to make, and how many.
    public readonly struct C3PingSend
    {
        public C3PingSend(C3PingKind kind, float2 point, C3PingAction action = C3PingAction.None,
            string nation = "", string item = "", string label = "", ulong subject = 0, uint subjectSlot = 0,
            bool plan = false, uint count = 0, uint[]? values = null, bool locked = false, string[]? needs = null,
            bool theirs = false, float2[]? stroke = null, uint strokeId = 0, uint sequence = 0, uint offset = 0)
        {
            Plan = plan;
            Count = count;
            this.values = values;
            Locked = locked;
            this.needs = needs;
            Theirs = theirs;
            Kind = kind;
            Point = point;
            Action = action;
            Nation = nation;
            Item = item;
            Label = label;
            Subject = subject;
            SubjectSlot = subjectSlot;
            this.stroke = stroke;
            StrokeId = strokeId;
            Sequence = sequence;
            Offset = offset;
        }

        private readonly float2[]? stroke;

        // A drawing streams while it is drawn, a chunk of new points at a
        // time: the server keeps a line of at most MaximumStrokePoints, sent
        // MaximumChunkPoints at most to a chunk.
        public const int MaximumStrokePoints = 512;
        public const int MaximumChunkPoints = 64;

        // A chunk of a drawing: the sender's stroke it adds to, its place in
        // that stroke's chunks, and where its points start in the line, so
        // a chunk that comes late lands where it belongs.
        public static C3PingSend Draw(uint strokeId, uint sequence, uint offset, float2[] points) =>
            new(C3PingKind.Drawing, points.Length > 0 ? points[0] : default, stroke: points, strokeId: strokeId,
                sequence: sequence, offset: offset);

        public float2[] Stroke => stroke ?? Array.Empty<float2>();
        public uint StrokeId { get; }
        public uint Sequence { get; }
        public uint Offset { get; }

        // subject: the object pinged, by its world id, with the nation, id
        // and slot of what the server saw of it; none for the ground.
        public static C3PingSend At(float2 point, ulong subject = 0, string nation = "", string item = "",
            uint subjectSlot = 0) => new(C3PingKind.Point, point, C3PingAction.None, nation, item, "", subject, subjectSlot);

        // host: the object whose unit control holds the cell; for a command,
        // item is the cell's id.
        // missing: what the sender lacked of each resource (C3ResourceKind
        // order) to make the item at the ping; empty when the cell costs
        // nothing or the sender did not tell.
        // locked: the sender may not make it yet for want of a building or
        // research, needs those it knows of ("unit:aus/ausbar",
        // "research:aus/x"); theirs: the host is a teammate's, the server's
        // to tell, hostSlot its owner.
        public static C3PingSend For(C3PingAction action, string nation, string item, string label,
            float2 point = default, ulong host = 0, uint[]? missing = null, bool locked = false, string[]? needs = null,
            bool theirs = false, uint hostSlot = 0) =>
            new(C3PingKind.Action, point, action, nation, item, label, host, hostSlot, values: missing, locked: locked,
                needs: needs, theirs: theirs);

        public bool Locked { get; }
        private readonly string[]? needs;
        public string[] Needs => needs ?? Array.Empty<string>();
        public const int MaximumNeeds = 4;
        public bool Theirs { get; }

        // A HUD fact: its topic, the text the sender's HUD shows for it and
        // its numbers; host the object it is about, if any.
        public static C3PingSend Info(string topic, string label, uint[] values, float2 point = default, ulong host = 0) =>
            new(C3PingKind.Info, point, C3PingAction.None, "", topic, label, host, values: values);

        private readonly uint[]? values;
        public uint[] Values => values ?? Array.Empty<uint>();
        // As many numbers as a ping carries.
        public const int MaximumValues = 8;

        // A plan of the sender's plan queue: no place, and a count of 0 for
        // an item made once.
        public static C3PingSend Planned(C3PingAction action, string nation, string item, string label, uint count) =>
            new(C3PingKind.Action, default, action, nation, item, label, plan: true, count: count);

        public C3PingKind Kind { get; }
        public float2 Point { get; }
        public C3PingAction Action { get; }
        public string Nation { get; }
        public string Item { get; }
        public string Label { get; }
        // A point ping's object or an action ping's host; 0 for none.
        public ulong Subject { get; }
        // The slot that owns a point ping's object or an action's host.
        public uint SubjectSlot { get; }
        public bool Plan { get; }
        // How many a plan wants; 0 for none told.
        public uint Count { get; }
    }

    // Server to the sender's team: a ping and the roster index of its
    // sender; or, to the sender alone, the warning that its pings are
    // refused for now.
    public readonly struct C3Ping
    {
        public C3Ping(int player, in C3PingSend ping, bool rateLimited = false)
        {
            Player = player;
            Ping = ping;
            RateLimited = rateLimited;
        }

        public int Player { get; }
        public C3PingSend Ping { get; }
        public bool RateLimited { get; }
    }

    // Client to server, with the client's disconnect.
    public readonly struct C3Shutdown
    {
        public C3Shutdown(string reason)
        {
            Reason = reason;
        }

        public string Reason { get; }
    }

    // Server to clients, with the server's disconnect.
    public readonly struct C3MatchEnded
    {
        public C3MatchEnded(string reason)
        {
            Reason = reason;
        }

        public string Reason { get; }
    }

    // Client to server: the sender's player surrenders its own country (its
    // primary slot). It names no slot, so no one surrenders for another.
    public readonly struct C3Surrender
    {
    }

    // What a save does with the match file's checkpoints.
    public enum C3SaveKind : byte
    {
        // The autosave: moves the auto checkpoint.
        Auto = 0,
        // Save Game or F5: moves the save checkpoint and names the match.
        Save = 1,
        // Save as another name: a snapshot for the copy alone.
        Copy = 2,
        // Save Game under another name: the match goes on in a new file of
        // that name beside its own, whose save it is; its own file keeps
        // its saves, not the autosaves after them, and the temporary
        // recording goes.
        SaveAs = 3
    }

    // Host to server: write the replay recording up to now with a world
    // snapshot, as a checkpoint of this kind. The server answers
    // RecordingFlushed.
    public readonly struct C3FlushRecording
    {
        public C3FlushRecording(C3SaveKind kind, string name = "")
        {
            Kind = kind;
            Name = name ?? string.Empty;
        }

        public C3SaveKind Kind { get; }
        // The match's name for a Save; empty keeps it. A SaveAs names the
        // file the match goes on in.
        public string Name { get; }
    }

    public readonly struct C3RecordingFlushed
    {
        public C3RecordingFlushed(ulong? snapshotTick, string recordsInto = "")
        {
            SnapshotTick = snapshotTick;
            RecordsInto = recordsInto ?? string.Empty;
        }

        // The tick of the world snapshot this flush wrote: a copy continues
        // from it, and from no other. Without one a copy only replays.
        public ulong? SnapshotTick { get; }

        // A SaveAs's answer: the file the server records the match into
        // now, the one it moved to even when its snapshot failed; empty for
        // every other flush and a SaveAs that moved nowhere.
        public string RecordsInto { get; }
    }

    // Server to the clients that may save, when it happens: what the
    // match's recording lost (C3ReplayRecorder).
    public enum C3RecordingTrouble : byte
    {
        // The replay ended behind the match; saves go on.
        ReplayEnded = 1,
        // Nothing more is recorded, saves included.
        Stopped = 2
    }

    // Server to every joined client: every player's result, whenever one
    // changes and on join.
    public readonly struct C3MatchResultsMessage
    {
        public C3MatchResultsMessage(IReadOnlyList<C3PlayerResultEntry> players)
        {
            Players = players;
        }

        public IReadOnlyList<C3PlayerResultEntry> Players { get; }
    }

    internal static class C3ServerHelloCodec
    {
        private const int MaximumBuildBytes = 128;
        private const int MatchIdBytes = 16;

        public static byte[] Packet(in C3ServerHello message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchServerHello, message, Marshal, 64);

        public static void Marshal(in C3ServerHello message, ref C3WireWriter writer)
        {
            C3NetworkProtocol.WriteVersion(ref writer, message.Protocol);
            writer.WriteClippedString(message.Build, MaximumBuildBytes);
            writer.WriteBytes(message.MatchId.ToByteArray());
            writer.WriteVarUInt32(message.TicksPerSecond);
            writer.WriteBoolean(message.Paused);
            writer.WriteFloat(message.Speed);
            writer.WriteBoolean(message.SpeedAdjustable);
            writer.WriteBoolean(message.WaitingForPlayers);
            C3SetPausedCodec.WritePlayer(message.PausedBy, ref writer);
            writer.WriteByte((byte)message.PauseHolds);
            writer.WriteByte((byte)message.PauseRule);
            writer.WriteVarUInt32(message.ResumesIn);
        }

        // The protocol goes first: a client reads it from any build's hello.
        public static int ReadProtocol(byte[] payload)
        {
            C3WireReader reader = new(payload);
            return C3NetworkProtocol.ReadVersion(ref reader);
        }

        public static C3ServerHello Unmarshal(ref C3WireReader reader)
        {
            int protocol = C3NetworkProtocol.ReadVersion(ref reader);
            string build = reader.ReadString(MaximumBuildBytes);
            Guid matchId = new(reader.ReadBytes(MatchIdBytes));
            uint ticksPerSecond = reader.ReadVarUInt32();
            if (ticksPerSecond == 0 || ticksPerSecond > ushort.MaxValue)
            {
                throw new C3WireFormatException("The server tick rate is invalid.");
            }

            bool paused = reader.ReadBoolean();
            float speed = C3SpeedChangedCodec.ReadSpeed(ref reader);
            bool speedAdjustable = reader.ReadBoolean();
            bool waitingForPlayers = reader.ReadBoolean();
            int? pausedBy = C3SetPausedCodec.ReadPlayer(ref reader);
            C3PauseHolds holds = C3SetPausedCodec.ReadHolds(ref reader, paused);
            C3PauseRule pauseRule = reader.ReadEnum<C3PauseRule>("pause rule");

            uint resumesIn = C3SetPausedCodec.ReadResumesIn(ref reader, paused);
            reader.EnsureComplete();
            return new C3ServerHello(protocol, build, matchId, (ushort)ticksPerSecond, paused, speed,
                speedAdjustable, waitingForPlayers, pausedBy, holds, pauseRule, resumesIn);
        }
    }

    internal static class C3SetSpeedCodec
    {
        public static byte[] Packet(in C3SetSpeed message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchSetSpeed, message, Marshal, 8);

        public static void Marshal(in C3SetSpeed message, ref C3WireWriter writer) =>
            writer.WriteFloat(message.Speed);

        // Any finite value decodes: the server answers one out of range with
        // SetSpeedRejected(OutOfRange).
        public static C3SetSpeed Unmarshal(ref C3WireReader reader)
        {
            float speed = reader.ReadFloat();
            reader.EnsureComplete();
            if (!float.IsFinite(speed))
            {
                throw new C3WireFormatException("The requested match speed is not finite.");
            }

            return new C3SetSpeed(speed);
        }
    }

    internal static class C3SpeedChangedCodec
    {
        public static byte[] Packet(in C3SpeedChanged message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchSpeedChanged, message, Marshal, 8);

        public static void Marshal(in C3SpeedChanged message, ref C3WireWriter writer) =>
            writer.WriteFloat(message.Speed);

        public static C3SpeedChanged Unmarshal(ref C3WireReader reader) =>
            new(reader.ReadComplete(ReadSpeed));

        // A speed the server applied is always in range.
        internal static float ReadSpeed(ref C3WireReader reader)
        {
            float speed = reader.ReadFloat();
            if (!C3MatchSpeeds.IsValid(speed))
            {
                throw new C3WireFormatException("The match speed is out of range.");
            }

            return speed;
        }
    }

    internal static class C3SetSpeedRejectedCodec
    {
        public static byte[] Packet(in C3SetSpeedRejected message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchSetSpeedRejected, message, Marshal, 8);

        public static void Marshal(in C3SetSpeedRejected message, ref C3WireWriter writer) =>
            writer.WriteByte((byte)message.Reason);

        public static C3SetSpeedRejected Unmarshal(ref C3WireReader reader)
        {
            C3SetSpeedRejectReason reason = reader.ReadEnum<C3SetSpeedRejectReason>("speed rejection reason");
            reader.EnsureComplete();
            return new C3SetSpeedRejected(reason);
        }
    }

    internal static class C3SpectatorAdminCodec
    {
        // C3SpectatorStreamProtocol.MaximumPasswordBytes.
        private const int MaximumPasswordBytes = 64;

        public static byte[] Packet(in C3SetSpectatorPolicy message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchSetSpectatorPolicy, message,
            static (in C3SetSpectatorPolicy m, ref C3WireWriter writer) =>
            {
                writer.WriteByte((byte)m.Mode);
                writer.WriteByte((byte)m.Delay);
                writer.WriteBoolean(m.Password != null);
                if (m.Password != null) writer.WriteClippedString(m.Password, MaximumPasswordBytes);
            });

        public static C3SetSpectatorPolicy UnmarshalSetPolicy(ref C3WireReader reader)
        {
            C3SpectatorsRule mode = reader.ReadEnum<C3SpectatorsRule>("spectators rule");
            C3SpectatorDelayRule delay = reader.ReadEnum<C3SpectatorDelayRule>("spectator delay rule");
            string? password = reader.ReadBoolean()
                ? reader.ReadString(MaximumPasswordBytes)
                : null;
            reader.EnsureComplete();
            return new C3SetSpectatorPolicy(mode, password, delay);
        }

        public static byte[] Packet(in C3SpectatorPolicy message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchSpectatorPolicyChanged, message,
            static (in C3SpectatorPolicy m, ref C3WireWriter writer) =>
            {
                writer.WriteByte((byte)m.Mode);
                writer.WriteByte((byte)m.Delay);
                writer.WriteBoolean(m.HasPassword);
                writer.WriteBoolean(m.Available);
            }, 8);

        public static C3SpectatorPolicy UnmarshalPolicy(ref C3WireReader reader)
        {
            C3SpectatorsRule mode = reader.ReadEnum<C3SpectatorsRule>("spectators rule");
            C3SpectatorDelayRule delay = reader.ReadEnum<C3SpectatorDelayRule>("spectator delay rule");
            bool hasPassword = reader.ReadBoolean();
            bool available = reader.ReadBoolean();
            reader.EnsureComplete();
            return new C3SpectatorPolicy(mode, delay, hasPassword, available);
        }

        public static byte[] Packet(in C3KickSpectator message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchKickSpectator, message,
            static (in C3KickSpectator m, ref C3WireWriter writer) =>
            {
                writer.WriteVarUInt32(m.WatcherId);
                C3SetPausedCodec.WritePlayer(m.Player < 0 ? null : m.Player, ref writer);
            }, 8);

        public static C3KickSpectator UnmarshalKick(ref C3WireReader reader)
        {
            uint watcher = reader.ReadVarUInt32();
            int? player = C3SetPausedCodec.ReadPlayer(ref reader);
            reader.EnsureComplete();
            if ((watcher != 0) == player.HasValue)
                throw new C3WireFormatException("A spectator kick names one watcher or one seat.");
            return new C3KickSpectator(watcher, player ?? -1);
        }

        public static byte[] Packet(in C3SpectatorAdminRejected message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchSpectatorAdminRejected, message,
            static (in C3SpectatorAdminRejected m, ref C3WireWriter writer) => writer.WriteByte((byte)m.Reason), 8);

        public static C3SpectatorAdminRejected UnmarshalRejected(ref C3WireReader reader)
        {
            C3SpectatorAdminRejectReason reason =
                reader.ReadEnum<C3SpectatorAdminRejectReason>("spectator administration rejection reason");
            reader.EnsureComplete();
            return new C3SpectatorAdminRejected(reason);
        }
    }

    internal static class C3SetPausedCodec
    {
        public static byte[] Packet(in C3SetPaused message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchSetPaused, message, Marshal, 8);

        public static void Marshal(in C3SetPaused message, ref C3WireWriter writer)
        {
            writer.WriteBoolean(message.Paused);
            writer.WriteBoolean(message.WaitingForPlayers);
            writer.WriteVarUInt64(message.StartTick);
            WritePlayer(message.By, ref writer);
            writer.WriteByte((byte)message.Holds);
            writer.WriteVarUInt32(message.ResumesIn);
            writer.WriteBoolean(message.ResumedAutomatically);
        }

        // A timed resume only of a paused match, within AutoResume.
        internal static uint ReadResumesIn(ref C3WireReader reader, bool paused)
        {
            uint resumesIn = reader.ReadVarUInt32();
            if (resumesIn > C3PauseAllowance.AutoResume.TotalMilliseconds || resumesIn != 0 && !paused)
            {
                throw new C3WireFormatException("The timed resume is invalid.");
            }

            return resumesIn;
        }

        // Holds only a paused match.
        internal static C3PauseHolds ReadHolds(ref C3WireReader reader, bool paused)
        {
            byte holds = reader.ReadByte();
            if (holds > (byte)(C3PauseHolds.Player | C3PauseHolds.Drop | C3PauseHolds.MissionDialog | C3PauseHolds.Editing) || holds != 0 && !paused)
            {
                throw new C3WireFormatException("The pause holds are invalid.");
            }

            return (C3PauseHolds)holds;
        }

        // A roster index, or none.
        internal static void WritePlayer(int? player, ref C3WireWriter writer) =>
            writer.WriteVarUInt32(player is { } index ? checked((uint)index + 1) : 0);

        internal static int? ReadPlayer(ref C3WireReader reader)
        {
            uint value = reader.ReadVarUInt32();
            if (value > C3RosterCodec.MaximumPlayers)
            {
                throw new C3WireFormatException("The pausing player is out of range.");
            }

            return value == 0 ? null : (int)value - 1;
        }

        public static C3SetPaused Unmarshal(ref C3WireReader reader)
        {
            bool paused = reader.ReadBoolean();
            bool waitingForPlayers = reader.ReadBoolean();
            ulong startTick = reader.ReadVarUInt64();
            int? by = ReadPlayer(ref reader);
            C3PauseHolds holds = ReadHolds(ref reader, paused);
            uint resumesIn = ReadResumesIn(ref reader, paused);
            bool resumedAutomatically = reader.ReadBoolean();
            reader.EnsureComplete();
            if (waitingForPlayers && !paused)
            {
                throw new C3WireFormatException("A running match does not wait for players.");
            }

            if (startTick != 0 && paused)
            {
                throw new C3WireFormatException("A paused match has no start tick.");
            }

            if (resumedAutomatically && paused)
            {
                throw new C3WireFormatException("A paused match did not resume.");
            }

            return new C3SetPaused(paused, waitingForPlayers, startTick, by, holds, resumesIn, resumedAutomatically);
        }
    }

    internal static class C3SetPausedRejectedCodec
    {
        public static byte[] Packet(in C3SetPausedRejected message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchSetPausedRejected, message,
            static (in C3SetPausedRejected m, ref C3WireWriter writer) => writer.WriteVarUInt32(m.Wait), 8);

        public static C3SetPausedRejected Unmarshal(ref C3WireReader reader)
        {
            uint wait = reader.ReadVarUInt32();
            reader.EnsureComplete();
            if (wait > C3PauseAllowance.Window.TotalSeconds)
            {
                throw new C3WireFormatException("The pause wait is out of range.");
            }

            return new C3SetPausedRejected(wait);
        }
    }

    internal static class C3MatchEndsInCodec
    {
        public static byte[] Packet(in C3MatchEndsIn message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchEndsIn, message,
            static (in C3MatchEndsIn m, ref C3WireWriter writer) => writer.WriteVarUInt32(m.Seconds), 8);

        public static C3MatchEndsIn Unmarshal(ref C3WireReader reader)
        {
            uint seconds = reader.ReadVarUInt32();
            reader.EnsureComplete();
            return new C3MatchEndsIn(seconds);
        }
    }

    internal static class C3MatchLoadingCodec
    {
        public static byte[] Packet(in C3MatchLoading message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchLoading, message,
            static (in C3MatchLoading m, ref C3WireWriter writer) => writer.WriteVarUInt64((ulong)m.Progress), 16);

        public static C3MatchLoading Unmarshal(ref C3WireReader reader)
        {
            ulong progress = reader.ReadVarUInt64();
            reader.EnsureComplete();
            if (progress > long.MaxValue) throw new C3WireFormatException("The loading progress is out of range.");
            return new C3MatchLoading((long)progress);
        }
    }

    internal static class C3MatchLoadedCodec
    {
        public static byte[] Packet(in C3MatchLoaded message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchLoaded);

        public static C3MatchLoaded Unmarshal(ref C3WireReader reader)
        {
            reader.EnsureComplete();
            return default;
        }
    }

    internal static class C3ShutdownCodec
    {
        // A reason for people, not a document.
        public const int MaximumReasonBytes = 256;

        public static byte[] Packet(in C3Shutdown message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchShutdown, message, Marshal, 64);

        public static void Marshal(in C3Shutdown message, ref C3WireWriter writer) =>
            writer.WriteClippedString(message.Reason, MaximumReasonBytes);

        public static C3Shutdown Unmarshal(ref C3WireReader reader)
        {
            string reason = reader.ReadString(MaximumReasonBytes);
            reader.EnsureComplete();
            return new C3Shutdown(reason);
        }
    }

    internal static class C3MatchEndedCodec
    {
        // Rides on the server's disconnect packet, like Shutdown.
        public const int MaximumReasonBytes = 256;

        public static byte[] Packet(in C3MatchEnded message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchEnded, message, Marshal, 64);

        public static void Marshal(in C3MatchEnded message, ref C3WireWriter writer) =>
            writer.WriteClippedString(message.Reason, MaximumReasonBytes);

        public static C3MatchEnded Unmarshal(ref C3WireReader reader)
        {
            string reason = reader.ReadString(MaximumReasonBytes);
            reader.EnsureComplete();
            return new C3MatchEnded(reason);
        }
    }

    internal static class C3ChatSendCodec
    {
        // A wire safety bound, not a line length: the original's 256-character
        // input cap is not kept, so a normal message is never cut. Longer
        // text is clipped on a character boundary.
        public const int MaximumTextBytes = 4096;

        public static byte[] Packet(in C3ChatSend message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchChatSend, message, Marshal, 64);

        public static void Marshal(in C3ChatSend message, ref C3WireWriter writer)
        {
            writer.WriteBoolean(message.AlliesOnly);
            writer.WriteClippedString(message.Text, MaximumTextBytes);
        }

        public static C3ChatSend Unmarshal(ref C3WireReader reader)
        {
            bool alliesOnly = reader.ReadBoolean();
            string text = reader.ReadString(MaximumTextBytes);
            reader.EnsureComplete();
            return new C3ChatSend(text, alliesOnly);
        }
    }

    internal static class C3ChatCodec
    {
        public static byte[] Packet(in C3Chat message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchChat, message, Marshal, 64);

        public static void Marshal(in C3Chat message, ref C3WireWriter writer)
        {
            writer.WriteVarUInt32(checked((uint)message.Player));
            writer.WriteBoolean(message.AlliesOnly);
            writer.WriteBoolean(message.RateLimited);
            writer.WriteClippedString(message.Text, C3ChatSendCodec.MaximumTextBytes);
        }

        public static C3Chat Unmarshal(ref C3WireReader reader)
        {
            uint player = reader.ReadVarUInt32();
            bool alliesOnly = reader.ReadBoolean();
            bool rateLimited = reader.ReadBoolean();
            string text = reader.ReadString(C3ChatSendCodec.MaximumTextBytes);
            reader.EnsureComplete();
            if (player >= C3RosterCodec.MaximumPlayers && player != C3Chat.ServerSender)
            {
                throw new C3WireFormatException("The chat sender is out of range.");
            }
            if (player == C3Chat.ServerSender && (alliesOnly || rateLimited))
                throw new C3WireFormatException("A server chat line must be public.");

            return new C3Chat((int)player, text, alliesOnly, rateLimited);
        }
    }

    internal static class C3PingSendCodec
    {
        public const int MaximumNationBytes = 64;
        public const int MaximumItemBytes = 128;
        public const int MaximumLabelBytes = 256;
        // The wire carries a few times a drawing's limit, so a longer line
        // is refused, not malformed.

        public static byte[] Packet(in C3PingSend message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchPingSend, message, Marshal, 32);

        public static void Marshal(in C3PingSend message, ref C3WireWriter writer)
        {
            writer.WriteByte((byte)message.Kind);
            writer.WriteFloat2(message.Point);
            writer.WriteVarUInt64(message.Subject);
            if (message.Kind == C3PingKind.Point)
            {
                if (message.Subject == 0) return;
                writer.WriteVarUInt32(message.SubjectSlot);
                writer.WriteClippedString(message.Nation, MaximumNationBytes);
                writer.WriteClippedString(message.Item, MaximumItemBytes);
                return;
            }
            if (message.Kind == C3PingKind.Drawing)
            {
                float2[] stroke = message.Stroke;
                int count = Math.Min(stroke.Length, C3PingSend.MaximumChunkPoints);
                writer.WriteVarUInt32(message.StrokeId);
                writer.WriteVarUInt32(message.Sequence);
                writer.WriteVarUInt32(message.Offset);
                writer.WriteVarUInt32((uint)count);
                for (int index = 0; index < count; index++) writer.WriteFloat2(stroke[index]);
                return;
            }
            if (message.Kind == C3PingKind.Info)
            {
                writer.WriteClippedString(message.Item, MaximumItemBytes);
                writer.WriteClippedString(message.Label, MaximumLabelBytes);
                WriteValues(message.Values, ref writer);
                return;
            }
            writer.WriteByte((byte)message.Action);
            writer.WriteClippedString(message.Nation, MaximumNationBytes);
            writer.WriteClippedString(message.Item, MaximumItemBytes);
            writer.WriteClippedString(message.Label, MaximumLabelBytes);
            writer.WriteByte(message.Plan ? (byte)1 : (byte)0);
            if (message.Plan) writer.WriteVarUInt32(message.Count);
            WriteValues(message.Values, ref writer);
            writer.WriteByte((byte)((message.Locked ? 1 : 0) | (message.Theirs ? 2 : 0)));
            writer.WriteVarUInt32(message.SubjectSlot);
            string[] needs = message.Needs;
            int needed = Math.Min(needs.Length, C3PingSend.MaximumNeeds);
            writer.WriteVarUInt32((uint)needed);
            for (int index = 0; index < needed; index++) writer.WriteClippedString(needs[index], MaximumItemBytes);
        }

        private static void WriteValues(uint[] values, ref C3WireWriter writer)
        {
            int count = Math.Min(values.Length, C3PingSend.MaximumValues);
            writer.WriteVarUInt32((uint)count);
            for (int index = 0; index < count; index++) writer.WriteVarUInt32(values[index]);
        }

        private static uint[] ReadValues(ref C3WireReader reader)
        {
            uint count = reader.ReadVarUInt32();
            if (count > C3PingSend.MaximumValues) throw new C3WireFormatException("The ping has too many numbers.");
            var values = new uint[count];
            for (int index = 0; index < values.Length; index++) values[index] = reader.ReadVarUInt32();
            return values;
        }

        public static C3PingSend Unmarshal(ref C3WireReader reader)
        {
            C3PingSend ping = Read(ref reader);
            reader.EnsureComplete();
            return ping;
        }

        internal static C3PingSend Read(ref C3WireReader reader)
        {
            C3PingKind kind = reader.ReadEnum<C3PingKind>("ping kind");
            float2 point = reader.ReadFloat2();
            ulong subject = reader.ReadVarUInt64();
            if (kind == C3PingKind.Point)
            {
                if (subject == 0) return C3PingSend.At(point);
                uint slot = reader.ReadVarUInt32();
                string objectNation = reader.ReadString(MaximumNationBytes);
                string objectItem = reader.ReadString(MaximumItemBytes);
                return C3PingSend.At(point, subject, objectNation, objectItem, slot);
            }
            if (kind == C3PingKind.Drawing)
            {
                uint strokeId = reader.ReadVarUInt32();
                uint sequence = reader.ReadVarUInt32();
                uint offset = reader.ReadVarUInt32();
                uint points = reader.ReadVarUInt32();
                if (points > C3PingSend.MaximumChunkPoints) throw new C3WireFormatException("The drawing has too many points.");
                var stroke = new float2[points];
                for (int index = 0; index < stroke.Length; index++) stroke[index] = reader.ReadFloat2();
                return C3PingSend.Draw(strokeId, sequence, offset, stroke);
            }
            if (kind == C3PingKind.Info)
            {
                string topic = reader.ReadString(MaximumItemBytes);
                string shown = reader.ReadString(MaximumLabelBytes);
                return C3PingSend.Info(topic, shown, ReadValues(ref reader), point, subject);
            }
            C3PingAction action = reader.ReadEnum<C3PingAction>("ping action");
            if (action == C3PingAction.None) throw new C3WireFormatException("An action ping names no action.");
            string nation = reader.ReadString(MaximumNationBytes);
            string item = reader.ReadString(MaximumItemBytes);
            string label = reader.ReadString(MaximumLabelBytes);
            bool plan = reader.ReadByte() != 0;
            uint count = plan ? reader.ReadVarUInt32() : 0;
            uint[] values = ReadValues(ref reader);
            byte flags = reader.ReadByte();
            uint hostSlot = reader.ReadVarUInt32();
            uint needed = reader.ReadVarUInt32();
            if (needed > C3PingSend.MaximumNeeds) throw new C3WireFormatException("The ping names too many needs.");
            var needs = new string[needed];
            for (int index = 0; index < needs.Length; index++) needs[index] = reader.ReadString(MaximumItemBytes);
            return plan
                ? new C3PingSend(C3PingKind.Action, default, action, nation, item, label, plan: true, count: count, values: values)
                : C3PingSend.For(action, nation, item, label, point, subject, values, (flags & 1) != 0, needs, (flags & 2) != 0,
                    hostSlot);
        }
    }

    internal static class C3PingCodec
    {
        public static byte[] Packet(in C3Ping message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchPing, message, Marshal, 32);

        public static void Marshal(in C3Ping message, ref C3WireWriter writer)
        {
            writer.WriteVarUInt32(checked((uint)message.Player));
            writer.WriteBoolean(message.RateLimited);
            if (!message.RateLimited) C3PingSendCodec.Marshal(message.Ping, ref writer);
        }

        public static C3Ping Unmarshal(ref C3WireReader reader)
        {
            uint player = reader.ReadVarUInt32();
            if (player >= C3RosterCodec.MaximumPlayers) throw new C3WireFormatException("The ping sender is out of range.");
            bool rateLimited = reader.ReadBoolean();
            C3PingSend ping = rateLimited ? default : C3PingSendCodec.Read(ref reader);
            reader.EnsureComplete();
            return new C3Ping((int)player, ping, rateLimited);
        }
    }

    internal static class C3FlushRecordingCodec
    {
        public const int MaximumNameBytes = 1024;

        public static byte[] Packet(in C3FlushRecording message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchFlushRecording, message,
            static (in C3FlushRecording m, ref C3WireWriter writer) =>
            {
                writer.WriteByte((byte)m.Kind);
                writer.WriteClippedString(m.Name, MaximumNameBytes);
            });

        public static C3FlushRecording UnmarshalRequest(ref C3WireReader reader)
        {
            C3SaveKind kind = reader.ReadEnum<C3SaveKind>("save kind");
            string name = reader.ReadString(MaximumNameBytes);
            reader.EnsureComplete();
            return new C3FlushRecording(kind, name);
        }

        public static byte[] Reply(in C3RecordingFlushed message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchRecordingFlushed, message,
            static (in C3RecordingFlushed m, ref C3WireWriter writer) =>
            {
                writer.WriteBoolean(m.SnapshotTick.HasValue);
                if (m.SnapshotTick is { } tick) writer.WriteVarUInt64(tick);
                writer.WriteClippedString(m.RecordsInto, MaximumPathBytes);
            }, 64);

        public static C3RecordingFlushed UnmarshalReply(ref C3WireReader reader)
        {
            ulong? tick = reader.ReadBoolean() ? reader.ReadVarUInt64() : null;
            string recordsInto = reader.ReadString(MaximumPathBytes);
            reader.EnsureComplete();
            return new C3RecordingFlushed(tick, recordsInto);
        }

        public const int MaximumPathBytes = 4096;
    }

    internal static class C3RecordingTroubleCodec
    {
        public static byte[] Packet(C3RecordingTrouble trouble) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchRecordingTrouble, trouble,
            static (in C3RecordingTrouble t, ref C3WireWriter writer) => writer.WriteByte((byte)t), 8);

        public static C3RecordingTrouble Unmarshal(ref C3WireReader reader)
        {
            C3RecordingTrouble trouble = reader.ReadEnum<C3RecordingTrouble>("recording trouble");
            reader.EnsureComplete();
            return trouble;
        }
    }

    internal static class C3SurrenderCodec
    {
        public static byte[] Packet(in C3Surrender message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchSurrender);

        public static C3Surrender Unmarshal(ref C3WireReader reader)
        {
            reader.EnsureComplete();
            return default;
        }
    }

    internal static class C3MatchResultsCodec
    {
        public static byte[] Packet(in C3MatchResultsMessage message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchResults, message, Marshal, 64);

        public static void Marshal(in C3MatchResultsMessage message, ref C3WireWriter writer)
        {
            if (message.Players.Count > C3RosterCodec.MaximumCountries)
            {
                throw new ArgumentException("There are too many results.", nameof(message));
            }

            writer.WriteVarUInt32((uint)message.Players.Count);
            foreach (C3PlayerResultEntry entry in message.Players)
            {
                writer.WriteVarUInt32(entry.Slot.Value);
                writer.WriteByte((byte)entry.Result);
            }
        }

        public static C3MatchResultsMessage Unmarshal(ref C3WireReader reader)
        {
            uint count = reader.ReadVarUInt32();
            if (count > C3RosterCodec.MaximumCountries)
            {
                throw new C3WireFormatException("There are too many results.");
            }

            C3PlayerResultEntry[] players = new C3PlayerResultEntry[count];
            for (int index = 0; index < players.Length; index++)
            {
                uint slot = reader.ReadVarUInt32();
                C3PlayerResult result = reader.ReadEnum<C3PlayerResult>("player result");
                if (slot == 0 || slot > C3ControlSet.MaximumSlot)
                {
                    throw new C3WireFormatException("The result's slot is out of range.");
                }

                players[index] = new C3PlayerResultEntry(new PlayerSlotId(slot), result);
            }

            reader.EnsureComplete();
            return new C3MatchResultsMessage(players);
        }
    }

    internal static class C3WireText
    {
        // Cuts UTF-8 text to a byte budget on a character boundary.
        public static string Clip(string text, int maximumBytes)
        {
            if (System.Text.Encoding.UTF8.GetByteCount(text) <= maximumBytes)
            {
                return text;
            }

            int length = text.Length;
            while (length > 0 && System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(0, length)) > maximumBytes)
            {
                length--;
            }

            if (length > 0 && char.IsHighSurrogate(text[length - 1]))
            {
                length--;
            }

            return text[..length];
        }
    }

    // Client to server: a typed command the match server runs (C3CommandSet),
    // by name with its words.
    public readonly struct C3MatchCommand
    {
        public C3MatchCommand(string name, IReadOnlyList<string> arguments)
        {
            Name = name;
            Arguments = arguments;
        }

        public string Name { get; }
        public IReadOnlyList<string> Arguments { get; }
    }

    // Server to the client that typed it: one reply of a command, or its
    // failure.
    public readonly struct C3MatchCommandReply
    {
        public C3MatchCommandReply(string text, bool failed)
        {
            Text = text;
            Failed = failed;
        }

        public string Text { get; }
        public bool Failed { get; }
    }

    internal static class C3MatchCommandCodec
    {
        private const int MaximumNameBytes = 64;
        private const int MaximumArguments = 32;

        public static byte[] Packet(in C3MatchCommand message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchCommand, message, static (in C3MatchCommand m, ref C3WireWriter writer) =>
            {
                writer.WriteClippedString(m.Name, MaximumNameBytes);
                int count = Math.Min(m.Arguments.Count, MaximumArguments);
                writer.WriteVarUInt32((uint)count);
                for (int index = 0; index < count; index++)
                    writer.WriteClippedString(m.Arguments[index], C3ChatSendCodec.MaximumTextBytes);
            }, 64);

        public static C3MatchCommand Unmarshal(ref C3WireReader reader)
        {
            string name = reader.ReadString(MaximumNameBytes);
            uint count = reader.ReadVarUInt32();
            if (count > MaximumArguments) throw new C3WireFormatException("A command has too many words.");
            string[] arguments = new string[count];
            for (int index = 0; index < arguments.Length; index++)
                arguments[index] = reader.ReadString(C3ChatSendCodec.MaximumTextBytes);
            reader.EnsureComplete();
            return new C3MatchCommand(name, arguments);
        }

        public static byte[] Packet(in C3MatchCommandReply message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchCommandReply, message,
            static (in C3MatchCommandReply m, ref C3WireWriter writer) =>
            {
                writer.WriteBoolean(m.Failed);
                writer.WriteClippedString(m.Text, C3ChatSendCodec.MaximumTextBytes);
            }, 64);

        public static C3MatchCommandReply UnmarshalReply(ref C3WireReader reader)
        {
            bool failed = reader.ReadBoolean();
            string text = reader.ReadString(C3ChatSendCodec.MaximumTextBytes);
            reader.EnsureComplete();
            return new C3MatchCommandReply(text, failed);
        }
    }
}
