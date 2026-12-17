// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;
using C3Proc = C3Runtime.C3ChildProcess.C3Proc;

namespace C3Runtime
{
    // Typed messages between a player and its child server: stdin to the
    // child, a separate inherited pipe back. Each base64 field stays on one
    // line, including text containing line breaks.
    [NoAutoStaticsCleanup]
    internal abstract class C3ServerControl
    {
        [C3ProcessShared("the inherited output handle of this OS child process")]
        private static long output = -1;
        [C3ProcessShared("serializes messages and close on the OS child process output")]
        private static readonly object outputLock = new();

        internal const string Marker = "C3 control ";

        private protected C3ServerControl()
        {
        }

        protected abstract string Kind { get; }
        protected abstract IEnumerable<byte[]> Fields { get; }

        public string Write() => Marker + Kind + string.Concat(Fields.Select(field => " " + Convert.ToBase64String(field)));

        // The first stdin line is read without a buffered reader: a standby
        // command or stop message already queued behind it must stay on stdin.
        public static void OpenChildOutput()
        {
            long handle = ReadChildOutputHandle(Console.OpenStandardInput(1));
            lock (outputLock)
            {
                // A zero-byte write validates the inherited handle without
                // sending a message before the child's build report.
                byte[] empty = new byte[1];
                int result = C3Proc.c3proc_write_fd(handle, empty, 0);
                if (result < 0) throw new IOException($"The child server control pipe is invalid ({result}).");
                output = handle;
            }
        }

        internal static long ReadChildOutputHandle(Stream input)
        {
            var line = new StringBuilder();
            for (int next = input.ReadByte(); next != '\n'; next = input.ReadByte())
            {
                if (next < 0 || line.Length >= 20)
                    throw new InvalidDataException("The child server did not receive a control pipe handle.");
                line.Append((char)next);
            }
            if (!long.TryParse(line.ToString().TrimEnd('\r'), NumberStyles.None, CultureInfo.InvariantCulture, out long handle) || handle <= 0)
                throw new InvalidDataException("The child server received an invalid control pipe handle.");
            return handle;
        }

        public static void CloseChildOutput()
        {
            lock (outputLock)
            {
                if (output == -1) return;
                C3Proc.c3proc_close_fd(output);
                output = -1;
            }
        }

        public void Send()
        {
            lock (outputLock)
            {
                if (output == -1)
                {
                    Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", Write());
                    return;
                }
                byte[] bytes = Encoding.UTF8.GetBytes(Write() + "\n");
                // The host may have left a match that plays on without it.
                // Keep the output selected so later messages never become logs.
                C3Proc.c3proc_write_fd(output, bytes, bytes.Length);
            }
        }

        // The message a line holds; null for a line that is not one. A line
        // that starts with Marker and does not read throws FormatException.
        public static C3ServerControl? Read(string line)
        {
            if (!line.StartsWith(Marker, StringComparison.Ordinal)) return null;
            string[] parts = line[Marker.Length..].TrimEnd('\r').Split(' ');
            string kind = parts[0];
            try
            {
                return Read(kind, parts.Skip(1).Select(Convert.FromBase64String).ToArray());
            }
            catch (OverflowException exception)
            {
                throw new FormatException($"A {kind} control message holds a number out of range.", exception);
            }
        }

        private static C3ServerControl Read(string kind, byte[][] fields)
        {
            if (kind == Standby.Name) return new Standby(fields.Select(Text).ToArray());
            if (!Counts.TryGetValue(kind, out int count)) throw new FormatException($"A control message of an unknown kind: {kind}.");
            if (fields.Length != count) throw new FormatException($"A {kind} control message needs {count} fields, not {fields.Length}.");
            string[] text = fields.Select(Text).ToArray();
            return kind switch
            {
                Build.Name => new Build(text[0]),
                Failure.Name => new Failure(text[0]),
                Listening.Name => new Listening(ushort.Parse(text[0], NumberStyles.None, CultureInfo.InvariantCulture) is var port and > 0
                    ? port
                    : throw new FormatException("A server listens on a port other than 0.")),
                PeerIdentity.Name => new PeerIdentity(text[0]),
                PeerSignal.Name => new PeerSignal(text[0], fields[1]),
                Players.Name => new Players(Int(text[0]), Int(text[1])),
                IceServers.Name => new IceServers(text[0], text[1], text[2], text[3]),
                Signal.Name => new Signal(fields[0]),
                PlayerProgress.Name => new PlayerProgress(Int(text[0]), long.Parse(text[1], NumberStyles.None, CultureInfo.InvariantCulture)),
                PlayerLeft.Name => new PlayerLeft(Int(text[0])),
                OverlayHold.Name => new OverlayHold(text[0] switch
                {
                    "1" => true,
                    "0" => false,
                    _ => throw new FormatException("An overlay hold must be 0 or 1.")
                }),
                Room.Name => new Room(text[0], text[1], text[2], text[3], text[4], text[5],
                    text[6].Length == 0 ? Array.Empty<string>() : text[6].Split(','), text[7]),
                Stop.Name => new Stop(),
                _ => throw new FormatException($"A control message of an unknown kind: {kind}.")
            };

            static int Int(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        private static string Text(byte[] field) => Encoding.UTF8.GetString(field);
        private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
        private static byte[] Number(long value) => Bytes(value.ToString(CultureInfo.InvariantCulture));

        // Each kind's field count; a standby message has any.
        [C3ProcessShared("constant table")]
        private static readonly Dictionary<string, int> Counts = new()
        {
            [Build.Name] = 1, [Failure.Name] = 1, [Listening.Name] = 1, [PeerIdentity.Name] = 1, [PeerSignal.Name] = 2,
            [Players.Name] = 2, [IceServers.Name] = 4, [Signal.Name] = 1, [PlayerProgress.Name] = 2, [PlayerLeft.Name] = 1,
            [OverlayHold.Name] = 1, [Room.Name] = 8, [Stop.Name] = 0
        };

        // Child to parent, first thing at its start: the build it runs
        // (C3Build.Identity). The parent names a mismatch when the child fails.
        internal sealed class Build : C3ServerControl
        {
            internal const string Name = "build";
            public Build(string identity) => Identity = identity;
            public string Identity { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Bytes(Identity) };
        }

        // Child to parent: why it cannot start, one line the parent shows
        // instead of the whole output (C3ServerFailure).
        internal sealed class Failure : C3ServerControl
        {
            internal const string Name = "failure";
            public Failure(string reason) => Reason = reason;
            public string Reason { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Bytes(Reason) };
        }

        // Child to parent: the port the match listens on, which makes the
        // child ready.
        internal sealed class Listening : C3ServerControl
        {
            internal const string Name = "listening";
            public Listening(ushort port) => Port = port;
            public ushort Port { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Number(Port) };
        }

        // Child to parent, before Listening: a child with peers' identity.
        internal sealed class PeerIdentity : C3ServerControl
        {
            internal const string Name = "identity";
            public PeerIdentity(string identity) => Identity = identity;
            public string Identity { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Bytes(Identity) };
        }

        // Child to parent: an ICE signal for the peer of this identity.
        internal sealed class PeerSignal : C3ServerControl
        {
            internal const string Name = "peer-signal";
            public PeerSignal(string peer, byte[] signal)
            {
                Peer = peer;
                Signal = signal;
            }
            public string Peer { get; }
            public byte[] Signal { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Bytes(Peer), Signal };
        }

        // Child to parent, on each change: how many roster players are
        // connected and how many disconnected ones may still rejoin, in one
        // message, so the parent never sees a drop before its rejoin.
        internal sealed class Players : C3ServerControl
        {
            internal const string Name = "players";
            public Players(int connected, int mayRejoin)
            {
                Connected = connected;
                MayRejoin = mayRejoin;
            }
            public int Connected { get; }
            public int MayRejoin { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Number(Connected), Number(MayRejoin) };
        }

        // Parent to child, before the first Signal: the arguments of
        // C3GnsLink.SetIceServers. Never on the command line, which other
        // local users can read.
        internal sealed class IceServers : C3ServerControl
        {
            internal const string Name = "ice-servers";
            public IceServers(string stun, string turn, string users, string passwords)
            {
                Stun = stun;
                Turn = turn;
                Users = users;
                Passwords = passwords;
            }
            public string Stun { get; }
            public string Turn { get; }
            public string Users { get; }
            public string Passwords { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Bytes(Stun), Bytes(Turn), Bytes(Users), Bytes(Passwords) };
        }

        // Parent to child: an ICE signal from a peer.
        internal sealed class Signal : C3ServerControl
        {
            internal const string Name = "signal";
            public Signal(byte[] bytes) => Bytes = bytes;
            public byte[] Bytes { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Bytes };
        }

        // Parent to child, for the start hold: a roster player's loading
        // progress before it connects.
        internal sealed class PlayerProgress : C3ServerControl
        {
            internal const string Name = "player-progress";
            public PlayerProgress(int player, long progress)
            {
                Player = player;
                Progress = progress;
            }
            public int Player { get; }
            public long Progress { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Number(Player), Number(Progress) };
        }

        // Parent to child, for the start hold: a roster player left the room.
        internal sealed class PlayerLeft : C3ServerControl
        {
            internal const string Name = "player-left";
            public PlayerLeft(int player) => Player = player;
            public int Player { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Number(Player) };
        }

        // Parent to child: whether an overlay holds the local match.
        internal sealed class OverlayHold : C3ServerControl
        {
            internal const string Name = "overlay-hold";
            public OverlayHold(bool held) => Held = held;
            public bool Held { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[] { Number(Held ? 1 : 0) };
        }

        // Parent to child: an online host's coordinator room, which the child
        // takes over once its host left. Summary as C3CentralRoom.SummaryRequest.
        internal sealed class Room : C3ServerControl
        {
            internal const string Name = "room";
            public Room(string coordinator, string id, string summary, string credential, string secret,
                string coordinatorToken, string[] members, string passwordHash)
            {
                Coordinator = coordinator;
                Id = id;
                Summary = summary;
                Credential = credential;
                Secret = secret;
                CoordinatorToken = coordinatorToken;
                Members = members;
                PasswordHash = passwordHash;
            }
            public string Coordinator { get; }
            public string Id { get; }
            public string Summary { get; }
            public string Credential { get; }
            public string Secret { get; }
            public string CoordinatorToken { get; }
            public string[] Members { get; }
            public string PasswordHash { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => new[]
            {
                Bytes(Coordinator), Bytes(Id), Bytes(Summary), Bytes(Credential), Bytes(Secret), Bytes(CoordinatorToken),
                Bytes(string.Join(",", Members)), Bytes(PasswordHash)
            };
        }

        // Parent to child: the parent stops the match, so the end of stdin
        // that follows is no host leaving it to the others.
        internal sealed class Stop : C3ServerControl
        {
            internal const string Name = "stop";
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => Array.Empty<byte[]>();
        }

        // Parent to a standby child, after the control handle on stdin: the
        // arguments a fresh child would have.
        internal sealed class Standby : C3ServerControl
        {
            internal const string Name = "standby";
            public Standby(IReadOnlyList<string> arguments) => Arguments = arguments;
            public IReadOnlyList<string> Arguments { get; }
            protected override string Kind => Name;
            protected override IEnumerable<byte[]> Fields => Arguments.Select(Bytes);
        }
    }
}
