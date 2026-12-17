// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Lobby;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3World
{
    // The server end of match control, one per server session. It owns the
    // session's pause state and match speed. Over the network every playing
    // player may pause, as the match's pause rule allows, and resume; the host
    // alone changes the speed (never a spectator), and only when the Host
    // can change speed rule is on or the match has one human.
    public sealed class C3MatchControlServer : IDisposable
    {
        private readonly C3ServerSession session;
        private readonly C3NetworkTransportSystem transport;
        private readonly C3MatchPlayersServer players;
        private readonly C3CommandSet commands;
        // A command may answer from another thread (a save's write); its
        // replies go out on the main thread (SendCommandReplies).
        private readonly System.Collections.Concurrent.ConcurrentQueue<(int Peer, C3MatchCommandReply Reply)> commandReplies = new();
        private readonly Guid matchId;
        private readonly ushort ticksPerSecond;
        private bool holdingStart;
        // Why the match is paused besides the start hold. It runs once no
        // hold is left.
        private int? playerHoldBy;
        private bool playerHold;
        // The playing players whose drop paused the match.
        private readonly HashSet<int> dropHolds = new();
        private sealed class ChatAllowance
        {
            public readonly Queue<double> Accepted = new(ChatSustainedCount);
            public bool Warned;
        }

        private const int ChatBurstCount = 5;
        private const int ChatSustainedCount = 20;
        private static readonly TimeSpan ChatBurstWindow = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan ChatSustainedWindow = TimeSpan.FromSeconds(30);
        private readonly Dictionary<int, ChatAllowance> chatLimits = new();
        internal int ChatPeerCount => chatLimits.Count;
        // Pings have their own allowance, apart from chat's: a quick volley
        // of marks in a fight, and about one a second kept up, which stops a
        // flood.
        // A drawing streams a chunk at a time, so it has its own, far larger
        // allowance: long lines drawn one after another never meet it, a
        // flood does.
        internal const int DrawBurstCount = 80;
        internal const int DrawSustainedCount = 600;
        internal static readonly TimeSpan DrawBurstWindow = TimeSpan.FromSeconds(3);
        internal static readonly TimeSpan DrawSustainedWindow = TimeSpan.FromSeconds(60);
        private readonly Dictionary<int, ChatAllowance> drawLimits = new();
        internal const int PingBurstCount = 6;
        internal const int PingSustainedCount = 20;
        internal static readonly TimeSpan PingBurstWindow = TimeSpan.FromSeconds(3);
        internal static readonly TimeSpan PingSustainedWindow = TimeSpan.FromSeconds(20);
        private readonly Dictionary<int, ChatAllowance> pingLimits = new();
        // Under the Competitive rule the players' and drops' holds end by
        // themselves at this Clock second (C3MatchPlayersServer); null
        // otherwise.
        private double? resumesAt;

        private C3MatchControlServer(
            C3ServerSession session,
            C3NetworkTransportSystem transport,
            C3MatchPlayersServer players,
            MatchId matchId,
            ushort ticksPerSecond,
            C3MatchRules rules,
            float speed,
            C3CommandSet commands)
        {
            this.session = session;
            this.transport = transport;
            this.players = players;
            this.commands = commands;
            this.matchId = matchId.Value;
            this.ticksPerSecond = ticksPerSecond;
            // The original lets an offline or one-client game change its
            // speed at any time, and a multiplayer one only when the lobby
            // chose Adjustable.
            StartsPaused = rules.StartPaused;
            Speed = speed;
        }

        // Sets the match's speed and controls the match from here.
        internal static C3MatchControlServer Start(C3ServerSession session, C3NetworkTransportSystem transport, C3MatchPlayersServer players, MatchId matchId, ushort ticksPerSecond, C3MatchRules rules, float speed, C3CommandSet commands)
        {
            var started = new C3MatchControlServer(session, transport, players, matchId, ticksPerSecond, rules, speed, commands);
            try
            {
                started.Begin();
                return started;
            }
            catch
            {
                started.Dispose();
                throw;
            }
        }

        private void Begin()
        {
            session.SetSpeed(Speed);
            transport.PeerConnected += OnPeerConnected;
            transport.PeerDisconnected += OnChatPeerDisconnected;
            transport.Handle(C3Packets.SetPaused, OnSetPaused);
            transport.Handle(C3Packets.SetSpeed, OnSetSpeed);
            transport.Handle(C3Packets.SetSpectatorPolicy, OnSetSpectatorPolicy);
            transport.Handle(C3Packets.KickSpectator, OnKickSpectator);
            transport.Handle(C3Packets.ChatSend, OnChatSend);
            transport.Handle(C3Packets.PingSend, OnPingSend);
            transport.Handle(C3Packets.Command, OnCommand);
            transport.Handle(C3Packets.Shutdown, OnShutdown);
            transport.Handle(C3Packets.StopServer, OnStopServer);
            players.Settled += OnSettled;
            players.Dropped += OnDropped;
            players.Released += OnReleased;
            players.Joined += OnJoined;
        }

        // A loading player that shows no progress for this long after its
        // first contact, on either connection, is no longer waited for; nor
        // is any player still loading this long after the hold began.
        public static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan LoadingCap = TimeSpan.FromMinutes(5);

        public bool IsPaused { get; private set; }

        // The roster index of the player whose pause holds the match; null
        // when no player's does.
        public int? PausedBy { get; private set; }

        // An offline overlay changes whether the match runs. The client
        // only needs to distinguish the holds it can act on or display.
        public C3PauseHolds Holds =>
            (playerHold ? C3PauseHolds.Player : 0) |
            (dropHolds.Count != 0 ? C3PauseHolds.Drop : 0) |
            (missionDialogHold ? C3PauseHolds.MissionDialog : 0) |
            (editingHold ? C3PauseHolds.Editing : 0);

        private bool missionDialogHold;

        internal void SetMissionDialogHold(bool held)
        {
            if (missionDialogHold == held) return;
            missionDialogHold = held;
            Refresh(null);
        }

        // The editor's Edit mode holds the match as a hold of its own.
        private bool editingHold;

        internal void SetEditingHold(bool held)
        {
            if (editingHold == held) return;
            editingHold = held;
            Refresh(null);
        }

        private bool overlayHold;

        internal void SetOverlayHold(bool held)
        {
            if (overlayHold == held) return;
            overlayHold = held;
            Refresh(null);
        }

        // Simulated seconds per real second; see C3MatchTime.
        public float Speed { get; private set; }

        internal double AbsenceRate =>
            C3AbsenceClock.Rate(holdingStart, overlayHold, Holds, players.AnyonePlayingConnected, Speed);

        public bool SpeedAdjustable => !players.Multiplayer || session.Rules.AdjustableSpeed;

        // The Pause at game start rule: the start hold ends in a pause of
        // nobody's that any playing player resumes.
        public bool StartsPaused { get; }

        // The pause rule the match follows (C3MatchPlayersServer.PauseRule).
        public C3PauseRule PauseRule => players.PauseRule;

        // Seconds until the pause resumes by itself; null when it will not.
        public double? ResumesIn => resumesAt is { } at ? Math.Max(0, at - players.Clock()) : null;

        public event Action<float>? SpeedChanged;

        // Raised after the host's external spectator policy applied: its
        // mode, password (null kept it, empty cleared it) and delay, so a
        // process that holds the coordinator room mirrors them.
        public event Action<C3SpectatorsRule, string?, C3SpectatorDelayRule>? SpectatorPolicyApplied;

        // Raised after the host dropped a watcher of the delayed broadcast.
        public event Action<C3MatchWatcher>? WatcherKicked;

        // Raised after the host released a live in-room spectator's seat
        // (its roster index).
        public event Action<int>? SpectatorKicked;

        // Raised after the match pauses or resumes.
        public event Action<bool>? PausedChanged;

        // A peer asked the server to shut down.
        public event Action<string>? ShutdownRequested;

        // Paused until every player has loaded; see HoldStart.
        public bool HoldingStart => holdingStart;

        // The authority's pause, a player's hold of nobody's; its resume
        // ends the drops' holds too, as a player's does.
        // During the start hold a pause changes nothing, and the host's
        // resume starts the match without the players still loading.
        public void SetPaused(bool paused)
        {
            if (holdingStart)
            {
                if (paused) return;
                Debug.Log("C3 the host starts the match without the players still loading.");
                players.GiveUpOnEveryone();
                return;
            }

            playerHold = paused;
            playerHoldBy = null;
            if (!paused) dropHolds.Clear();
            // The authority's own pause spends nothing and lasts.
            resumesAt = null;
            Refresh(by: null);
        }

        // Every speed change goes through here: the host's SetSpeed, and the
        // dedicated server's -c3-speed, which may set any speed regardless of
        // the rule.
        public void SetSpeed(float speed)
        {
            if (!C3MatchSpeeds.IsValid(speed))
            {
                throw new ArgumentOutOfRangeException(nameof(speed));
            }

            if (Speed == speed)
            {
                return;
            }

            session.SetSpeed(speed);
            Speed = speed;
            transport.BroadcastOutOfBand(C3SpeedChangedCodec.Packet(new C3SpeedChanged(speed)));
            SpeedChanged?.Invoke(speed);
        }

        // A server with seated players holds from before its first tick
        // until every roster player has loaded or was given up.
        public void HoldStart()
        {
            if (holdingStart || players.EveryPlayerLoaded) return;
            holdingStart = true;
            players.StartWaiting();
            if (IsPaused)
            {
                transport.BroadcastOutOfBand(C3SetPausedCodec.Packet(new C3SetPaused(true, true, holds: Holds)));
                return;
            }

            Refresh(by: null);
        }

        // Called every frame of the hold (C3AbsenceTimeoutSystem): gives up on
        // silent players.
        public void GiveUpOnSilentPlayers() => players.GiveUpOnSilent(SilenceTimeout, LoadingCap);

        // The host's process left and the match plays on without it
        // (C3MatchPlayersServer.HostLeft). Its connection dropping paused
        // the match; any playing player resumes it.
        internal void HostLeft() => players.HostLeft();

        // Tells every peer why the match ends and disconnects them.
        // The server itself decided to stop, as the host's shutdown does.
        public void RequestShutdown(string reason) => ShutdownRequested?.Invoke(reason);

        public void EndMatch(string reason)
        {
            session.Reporting?.Stopped();
            transport.DisconnectAll(C3MatchEndedCodec.Packet(new C3MatchEnded(reason)));
        }

        // A hosted room's match plays on this long after its result, then
        // shuts down as a normal end does; null plays on until the host
        // stops it.
        public TimeSpan? EndGrace { get; set; }

        private double? endsAt;
        private uint announcedMark;
        private bool graceEnded;
        // External watchers told the countdown: its stream carries none, and
        // one that joins in the grace is told at once.
        private readonly HashSet<int> toldWatchers = new();

        // Called every frame, paused too, on the players' clock: counts the
        // grace down in the clients' notices and shuts down when it is over.
        // A save continued after its result starts the grace once the start
        // hold ends, so a slow load never spends it.
        private uint SecondsLeft() => (uint)Math.Max(0, Math.Ceiling(endsAt!.Value - players.Clock()));

        // Called every frame, paused too: the coordinator's live score.
        internal void UpdateReports()
        {
            session.Reporting?.Update(Time.realtimeSinceStartupAsDouble);
        }

        internal void UpdateEndGrace()
        {
            if (holdingStart)
            {
                endsAt = null;
                announcedMark = 0;
                return;
            }

            if (EndGrace is not { } grace || graceEnded || !players.MatchDecided) return;
            endsAt ??= players.Clock() + grace.TotalSeconds;
            uint left = SecondsLeft();
            if (left == 0)
            {
                graceEnded = true;
                RequestShutdown("The match is over.");
                return;
            }

            // Announced to everyone when the grace starts, then at its last
            // minute and its last 10 seconds; a player that loads in between
            // is told on its own (OnSettled).
            uint mark = left > 60 ? uint.MaxValue : left > 10 ? 60u : 10u;
            bool announce = mark != announcedMark;
            if (announce) toldWatchers.Clear();
            foreach (int watcher in transport.ExternalSpectators())
                if (toldWatchers.Add(watcher))
                    transport.SendOutOfBand(watcher, C3MatchEndsInCodec.Packet(new C3MatchEndsIn(left)));
            if (!announce) return;
            announcedMark = mark;
            Debug.Log($"C3 server: the match ends in {left} s.");
            transport.BroadcastOutOfBand(C3MatchEndsInCodec.Packet(new C3MatchEndsIn(left)));
        }

        // Called every frame, paused too.
        internal void SendCommandReplies()
        {
            while (commandReplies.TryDequeue(out (int Peer, C3MatchCommandReply Reply) item))
                transport.SendOutOfBand(item.Peer, C3MatchCommandCodec.Packet(item.Reply));
        }

        // Called every frame, paused too: a Competitive pause resumes by
        // itself once its time is up, ending the players' and drops' holds.
        internal void UpdateAutoResume()
        {
            if (resumesAt is not { } at || holdingStart || players.Clock() < at) return;
            Debug.Log("C3 match resumes by itself: the pause's time is up.");
            playerHold = false;
            dropHolds.Clear();
            Refresh(by: null, automatic: true);
        }

        public void Dispose()
        {
            transport.PeerConnected -= OnPeerConnected;
            transport.PeerDisconnected -= OnChatPeerDisconnected;
            transport.Unhandle(C3Packets.SetPaused, OnSetPaused);
            transport.Unhandle(C3Packets.SetSpeed, OnSetSpeed);
            transport.Unhandle(C3Packets.SetSpectatorPolicy, OnSetSpectatorPolicy);
            transport.Unhandle(C3Packets.KickSpectator, OnKickSpectator);
            transport.Unhandle(C3Packets.ChatSend, OnChatSend);
            transport.Unhandle(C3Packets.Command, OnCommand);
            transport.Unhandle(C3Packets.Shutdown, OnShutdown);
            transport.Unhandle(C3Packets.StopServer, OnStopServer);
            players.Settled -= OnSettled;
            players.Dropped -= OnDropped;
            players.Released -= OnReleased;
            players.Joined -= OnJoined;
        }

        // Applies the holds and tells every client when the pause, its
        // holder, its holds or its timed resume changed; by: the player who
        // acted, if one did; automatic: the pause's time ran out.
        private void Refresh(int? by, ulong startTick = 0, bool automatic = false)
        {
            if (!playerHold && dropHolds.Count == 0) resumesAt = null;
            bool paused = holdingStart || overlayHold || Holds != C3PauseHolds.None;
            int? holder = playerHold ? playerHoldBy : null;
            bool changed = IsPaused != paused;
            if (!changed && PausedBy == holder && Holds == sentHolds && resumesAt == sentResumesAt && startTick == 0)
                return;
            if (changed) session.SetPaused(paused);
            IsPaused = paused;
            PausedBy = holder;
            sentHolds = Holds;
            sentResumesAt = resumesAt;
            transport.BroadcastOutOfBand(C3SetPausedCodec.Packet(new C3SetPaused(paused, holdingStart,
                paused ? 0 : startTick, by, Holds, paused ? ResumesInMilliseconds() : 0, !paused && automatic)));
            if (changed) PausedChanged?.Invoke(paused);
        }

        private C3PauseHolds sentHolds;
        private double? sentResumesAt;

        // A spent Competitive pause, a player's or a drop's, resumes by
        // itself; each one spent restarts the time.
        private void StartAutoResume()
        {
            if (players.PauseRule == C3PauseRule.Competitive)
                resumesAt = players.Clock() + C3PauseAllowance.AutoResume.TotalSeconds;
        }

        internal void PauseRuleChanged(C3PauseRule previous)
        {
            bool pausedByPlayer = playerHold && playerHoldBy.HasValue;
            if (!players.Multiplayer || previous == PauseRule ||
                !pausedByPlayer && dropHolds.Count == 0) return;
            resumesAt = null;
            StartAutoResume();
            Refresh(by: PausedBy);
        }

        private uint ResumesInMilliseconds() => ResumesIn is { } seconds
            ? (uint)Math.Clamp(Math.Ceiling(seconds * 1000), 1, C3PauseAllowance.AutoResume.TotalMilliseconds)
            : 0;

        private void OnPeerConnected(int peerId) =>
            transport.SendOutOfBand(peerId, C3ServerHelloCodec.Packet(new C3ServerHello(
                C3NetworkProtocol.Version, C3Build.Version, matchId, ticksPerSecond, IsPaused,
                Speed, SpeedAdjustable, holdingStart, PausedBy, Holds, PauseRule,
                IsPaused ? ResumesInMilliseconds() : 0)));

        // A playing player dropped: the match waits for it until a playing
        // player resumes it, as a pause of the dropped player's under the
        // pause rule. Under Competitive it is spent from its allowance, so a
        // connection that keeps dropping stops pausing the match once it is
        // used up, and it resumes by itself; under Off a drop does not
        // pause. A drop while paused holds it too, so the hold outlives the
        // pause it came in.
        private void OnDropped(int player)
        {
            if (holdingStart) return;
            if (!players.TryPause(player, out uint wait))
            {
                Debug.Log(players.PauseRule == C3PauseRule.Off
                    ? $"C3 player {player} dropped; pauses are off, so the match plays on."
                    : $"C3 player {player} dropped with no pause left; the match plays on for {wait} s more at least.");
                return;
            }

            Debug.Log($"C3 match paused: player {player} dropped.");
            dropHolds.Add(player);
            StartAutoResume();
            Refresh(by: null);
        }

        // A player gone for good. With nobody connected left who could
        // resume, the players' holds end, so the match runs on to its
        // surrenders and its result.
        private void OnReleased(int player)
        {
            if (holdingStart || players.AnyonePlayingConnected) return;
            Debug.Log($"C3 match resumes: player {player} is gone and nobody connected may resume.");
            playerHold = false;
            dropHolds.Clear();
            Refresh(by: null);
        }

        // The one release of the hold. The first tick after it is the
        // shared start every client's opening transition waits for.
        private void OnSettled(int player)
        {
            if (endsAt != null && !graceEnded && players.PeerFor(player) is int peerId)
                transport.SendOutOfBand(peerId, C3MatchEndsInCodec.Packet(new C3MatchEndsIn(SecondsLeft())));
            if (!holdingStart || !players.EveryPlayerLoaded) return;
            holdingStart = false;
            playerHold = StartsPaused;
            players.StopWaiting();
            using EntityQuery clock = session.World.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3SimulationClock>());
            ulong startTick = clock.GetSingleton<C3SimulationClock>().Tick + 1;
            Debug.Log($"C3 match starts at tick {startTick}: every player has loaded or was given up.");
            Refresh(by: null, startTick);
        }

        // During the start hold the host alone may resume, which starts
        // the match without the players still loading (SetPaused).
        private void OnSetPaused(int peerId, in C3SetPaused message)
        {
            if (holdingStart)
            {
                if (players.MayControlMatch(peerId)) SetPaused(message.Paused);
                return;
            }

            if (!players.MayPause(peerId, out int player))
            {
                Debug.Log($"C3 ignored a pause request from peer {peerId}: it plays no country.");
                return;
            }

            if (message.Paused)
            {
                // Paused by a player already: nothing to spend.
                if (playerHold) return;
                if (!players.TryPause(player, out uint wait))
                {
                    Debug.Log(players.PauseRule == C3PauseRule.Off
                        ? $"C3 refused player {player} a pause: pauses are off."
                        : $"C3 refused player {player} a pause: its next one is in {wait} s.");
                    transport.SendOutOfBand(peerId, C3SetPausedRejectedCodec.Packet(new C3SetPausedRejected(wait)));
                    return;
                }

                playerHold = true;
                playerHoldBy = player;
                StartAutoResume();
            }
            else if (playerHold)
            {
                playerHold = false;
            }
            else if (dropHolds.Count != 0)
            {
                dropHolds.Clear();
            }
            else
            {
                // Nothing holds it.
                return;
            }

            Debug.Log($"C3 match {(message.Paused ? "paused" : "resumed")} by player {player} (peer {peerId}).");
            Refresh(by: player);
        }

        private void OnSetSpeed(int peerId, in C3SetSpeed message)
        {
            C3SetSpeedRejectReason? rejection = !players.MayControlMatch(peerId) ? C3SetSpeedRejectReason.NotHost
                : !SpeedAdjustable ? C3SetSpeedRejectReason.NotAdjustable
                : !C3MatchSpeeds.IsValid(message.Speed) ? C3SetSpeedRejectReason.OutOfRange
                : null;
            if (rejection is { } reason)
            {
                Debug.Log($"C3 rejected a speed request from peer {peerId}: {reason}.");
                transport.SendOutOfBand(peerId, C3SetSpeedRejectedCodec.Packet(new C3SetSpeedRejected(reason)));
                return;
            }

            Debug.Log(FormattableString.Invariant(
                $"C3 match speed {message.Speed:0.##}x set by the host (peer {peerId})."));
            SetSpeed(message.Speed);
        }

        // Every player learns the external spectator policy in force.
        private void OnJoined(int player)
        {
            if (session.SpectatorStream is { } stream && players.PeerFor(player) is int peerId)
                transport.SendOutOfBand(peerId, C3SpectatorAdminCodec.Packet(stream.Policy));
        }

        // The host's, as its speed is; refused for a match that started with
        // external spectators off. Watchers already in stay, whatever the mode.
        private void OnSetSpectatorPolicy(int peerId, in C3SetSpectatorPolicy message)
        {
            C3SpectatorStreamServerSystem? stream = session.SpectatorStream;
            if (Refused(peerId, "spectator policy", !players.MayControlMatch(peerId)
                    ? C3SpectatorAdminRejectReason.NotHost
                    : stream is not { Streams: true } ? C3SpectatorAdminRejectReason.NoStream : null))
                return;
            stream!.UpdateSpectatorPolicy(message.Mode, message.Password, message.Delay);
            Debug.Log($"C3 the host (peer {peerId}) set external spectators to {message.Mode}, delay {message.Delay}" +
                (message.Password == null ? "." : message.Password.Length == 0 ? ", no password." : ", a new password."));
            players.SendToPlayers(C3SpectatorAdminCodec.Packet(stream.Policy));
            SpectatorPolicyApplied?.Invoke(message.Mode, message.Password, message.Delay);
        }

        private void OnKickSpectator(int peerId, in C3KickSpectator message)
        {
            if (Refused(peerId, "spectator kick",
                    !players.MayControlMatch(peerId) ? C3SpectatorAdminRejectReason.NotHost : null))
                return;
            if (message.Player >= 0)
            {
                if (Refused(peerId, "spectator kick", players.KickSpectator(message.Player))) return;
                SpectatorKicked?.Invoke(message.Player);
                return;
            }

            C3MatchWatcher watcher = default;
            if (session.SpectatorStream is not { } stream || !stream.Kick(message.WatcherId, out watcher))
            {
                Refused(peerId, "spectator kick", C3SpectatorAdminRejectReason.NotFound);
                return;
            }

            WatcherKicked?.Invoke(watcher);
        }

        private bool Refused(int peerId, string what, C3SpectatorAdminRejectReason? rejection)
        {
            if (rejection is not { } reason) return false;
            Debug.Log($"C3 rejected a {what} from peer {peerId}: {reason}.");
            transport.SendOutOfBand(peerId, C3SpectatorAdminCodec.Packet(new C3SpectatorAdminRejected(reason)));
            return true;
        }

        // Any joined player can chat; the server routes and echoes the line
        // using the original team rule.
        private void OnChatSend(int peerId, in C3ChatSend message)
        {
            string text = message.Text.Trim();
            if (text.Length == 0 || !players.TryGetPlayer(peerId, out int player)) return;
            if (!AdmitChat(peerId, player))
            {
                players.ChatRefused(player, text, message.AlliesOnly);
                return;
            }

            if (players.Spectates(player))
            {
                // Spectator chat: every spectator, in the room or watching; never players, never the recorder.
                byte[] packet = C3SpectatorChatCodec.ChatPacket(new C3SpectatorChat(players.NameOf(player), text));
                players.SendToSpectators(packet);
                session.SpectatorStream?.SendToSpectators(packet);
                return;
            }
            players.SendChat(player, text, message.AlliesOnly);
        }

        // A typed server command (C3CommandSet), checked against the
        // command's permission, shares the chat's admission; its replies go
        // back to the sender alone.
        private void OnCommand(int peerId, in C3MatchCommand message)
        {
            if (!players.TryGetPlayer(peerId, out int player) || !AdmitChat(peerId, player)) return;
            int peer = peerId;
            commands.Run(message.Name, message.Arguments,
                text => commandReplies.Enqueue((peer, new C3MatchCommandReply(text, false))),
                text => commandReplies.Enqueue((peer, new C3MatchCommandReply(text, true))),
                permission => permission switch
                {
                    C3CommandPermission.Controller => players.MayControlMatch(peer),
                    C3CommandPermission.SeesAll => players.MaySeeAll(peer),
                    _ => true
                });
        }

        // A playing player pings its team; a spectator has none to ping. A
        // point off the map's edges is kept to them, one that is no number
        // goes nowhere, and so does a drawing of fewer than two points or
        // more than its limit.
        private void OnPingSend(int peerId, in C3PingSend message)
        {
            if (!players.TryGetPlayer(peerId, out int player) || players.Spectates(player)) return;
            // Every ping counts against the allowance before the world is
            // looked at: refused ones too, so a flood of forged pings cannot
            // keep the server busy.
            bool drawing = message.Kind == C3PingKind.Drawing;
            if (!(drawing
                    ? Admit(drawLimits, peerId, DrawBurstCount, DrawBurstWindow, DrawSustainedCount, DrawSustainedWindow,
                        () => C3PingCodec.Packet(new C3Ping(player, default, rateLimited: true)))
                    : Admit(pingLimits, peerId, PingBurstCount, PingBurstWindow, PingSustainedCount, PingSustainedWindow,
                        () => C3PingCodec.Packet(new C3Ping(player, default, rateLimited: true))))) return;
            C3PingSend ping = message;
            float2 half = new float2(session.Bootstrap.Blueprint.Terrain.Width,
                session.Bootstrap.Blueprint.Terrain.Height) * 0.5f;
            if (!math.all(math.isfinite(ping.Point))) return;
            if (ping.Kind == C3PingKind.Point) ping = players.Named(player, ping, half);
            else if (ping.Kind == C3PingKind.Drawing)
            {
                float2[] stroke = ping.Stroke;
                if (stroke.Length == 0 || stroke.Length > C3PingSend.MaximumChunkPoints ||
                    ping.Offset > C3PingSend.MaximumStrokePoints - stroke.Length) return;
                var kept = new float2[stroke.Length];
                for (int index = 0; index < stroke.Length; index++)
                {
                    if (!math.all(math.isfinite(stroke[index]))) return;
                    kept[index] = math.clamp(stroke[index], -half, half);
                }
                ping = C3PingSend.Draw(ping.StrokeId, ping.Sequence, ping.Offset, kept);
            }
            else if (ping.Kind == C3PingKind.Info)
            {
                if (!C3PingTopics.Known(ping.Item)) return;
                ping = players.Informed(player, ping, half);
            }
            else
            {
                if (!players.NamesOwnItem(player, ping)) return;
                // A plan names a thing to make, at no place; a plan queue
                // holds no more of one than its limit.
                if (ping.Plan && ping.Action == C3PingAction.Command) return;
                ping = ping.Plan
                    ? C3PingSend.Planned(ping.Action, ping.Nation, ping.Item, ping.Label,
                        Math.Min(ping.Count, (uint)C3PlayerViewSample.MaximumPlanCount))
                    : players.Hosted(player, ping, half);
            }
            players.SendPing(player, ping);
        }

        // The chat's burst and sustained windows; the first line over them
        // warns the sender once.
        private bool AdmitChat(int peerId, int player) =>
            Admit(chatLimits, peerId, ChatBurstCount, ChatBurstWindow, ChatSustainedCount, ChatSustainedWindow,
                () => C3ChatCodec.Packet(new C3Chat(player, string.Empty, rateLimited: true)));

        private bool Admit(Dictionary<int, ChatAllowance> limits, int peerId, int burstCount, TimeSpan burstWindow,
            int sustainedCount, TimeSpan sustainedWindow, Func<byte[]> warning)
        {
            double now = players.Clock();
            if (!limits.TryGetValue(peerId, out ChatAllowance limit))
            {
                limit = new ChatAllowance();
                limits.Add(peerId, limit);
            }
            while (limit.Accepted.TryPeek(out double oldest) && now - oldest >= sustainedWindow.TotalSeconds)
                limit.Accepted.Dequeue();
            int burst = 0;
            foreach (double accepted in limit.Accepted)
                if (now - accepted < burstWindow.TotalSeconds) burst++;
            if (burst >= burstCount || limit.Accepted.Count >= sustainedCount)
            {
                if (!limit.Warned)
                {
                    limit.Warned = true;
                    transport.SendOutOfBand(peerId, warning());
                }
                return false;
            }
            limit.Accepted.Enqueue(now);
            limit.Warned = false;
            return true;
        }

        private void OnChatPeerDisconnected(int peerId)
        {
            chatLimits.Remove(peerId);
            pingLimits.Remove(peerId);
            drawLimits.Remove(peerId);
        }

        private void OnShutdown(int peerId, in C3Shutdown message)
        {
            if (players.MayControlMatch(peerId))
            {
                ShutdownRequested?.Invoke(message.Reason);
            }
        }

        // The departed host stops its server, from the rejoin paper or its
        // seat: the match ends for everyone, as its stdin stop would.
        private void OnStopServer(int peerId, in C3MatchStopServer message)
        {
            if (!players.MayStopServer(message.Credential))
            {
                Debug.Log($"C3 refused a server stop from peer {peerId}: not the departed host's credential.");
                return;
            }

            Debug.Log($"C3 the departed host stops the server (peer {peerId}).");
            ShutdownRequested?.Invoke("The host stopped the match.");
        }
    }

    // The client end of match control, one per client session.
    public sealed class C3MatchControlClient : IDisposable
    {
        private readonly C3ClientSession session;
        private readonly C3NetworkTransportSystem transport;
        private bool reportedLoaded;
        private C3LoadProgressReport progress;

        private C3MatchControlClient(C3ClientSession session, C3NetworkTransportSystem transport)
        {
            this.session = session;
            this.transport = transport;
        }

        // Follows the server's match control from here.
        internal static C3MatchControlClient Start(C3ClientSession session, C3NetworkTransportSystem transport)
        {
            var started = new C3MatchControlClient(session, transport);
            try
            {
                started.Begin();
                return started;
            }
            catch
            {
                started.Dispose();
                throw;
            }
        }

        private void Begin()
        {
            transport.Handle(C3Packets.ServerHello, OnServerHello);
            transport.Handle(C3Packets.SetPaused, OnSetPaused);
            transport.Handle(C3Packets.SetPausedRejected, OnSetPausedRejected);
            transport.Handle(C3Packets.SpeedChanged, OnSpeedChanged);
            transport.Handle(C3Packets.SetSpeedRejected, OnSetSpeedRejected);
            transport.Handle(C3Packets.SpectatorPolicy, OnSpectatorPolicy);
            transport.Handle(C3Packets.SpectatorAdminRejected, OnSpectatorAdminRejected);
            transport.Handle(C3Packets.Chat, OnChat);
            transport.Handle(C3Packets.Ping, OnPing);
            transport.Handle(C3Packets.SpectatorChat, OnSpectatorChat);
            transport.Handle(C3Packets.MatchEnded, OnMatchEnded);
            transport.Handle(C3Packets.MatchEndsIn, OnMatchEndsIn);
            transport.Handle(C3Packets.RecordingFlushed, OnRecordingFlushed);
            transport.Handle(C3Packets.CommandReply, OnCommandReply);
            transport.Handle(C3Packets.RecordingTrouble, OnRecordingTrouble);
        }

        private (TaskCompletionSource<C3RecordingFlushed> Flushed, C3FlushRecording Request)? recordingFlushed;

        public C3ServerHello? Hello { get; private set; }

        // The server's build when its protocol differs and this lenient client
        // plays on with it (C3JoinCheck), null when the protocol matches.
        public string? ServerBuild { get; private set; }
        public event Action<string>? ServerBuildDiffers;
        public event Action<C3RecordingTrouble>? RecordingTrouble;

        // The server's pause state; the client world follows it.
        public bool IsPaused { get; private set; }

        // The roster index of the player who last paused or resumed; null
        // when the server did.
        public int? PausedBy { get; private set; }

        // What holds the server's pause (C3MatchControlServer.Holds).
        public C3PauseHolds Holds { get; private set; }

        // A player's pause or a drop holds the match: a player's resume
        // ends it. Otherwise the Pause key asks for a pause.
        public bool ResumeEndsPause => (Holds & (C3PauseHolds.Player | C3PauseHolds.Drop)) != 0;

        // The server's rule applies when several humans play.
        public C3PauseRule PauseRule => session.LiveRules is { } rules && IsMultiplayer(out bool multiplayer)
            ? multiplayer ? rules.Pauses : C3PauseRule.Unlimited
            : Hello?.PauseRule ?? C3PauseRule.Unlimited;

        // When the pause resumes by itself, on Time.realtimeSinceStartupAsDouble;
        // null when it will not.
        public double? ResumesAt { get; private set; }

        // The last resume was the pause's time running out.
        public bool ResumedAutomatically { get; private set; }

        // The holds or their holder changed while the match stayed paused.
        public event Action? PauseHoldsChanged;

        // The server's match speed; the client world follows it.
        public float Speed { get; private set; } = C3MatchSpeeds.RealTime;

        public bool SpeedAdjustable => session.LiveRules is { } rules && IsMultiplayer(out bool multiplayer)
            ? !multiplayer || rules.AdjustableSpeed
            : Hello?.SpeedAdjustable == true;

        private bool IsMultiplayer(out bool multiplayer)
        {
            int humans = 0;
            foreach (C3RosterPlayer player in session.Roster.Players)
                if (player.Kind == C3PlayerKind.Human) humans++;
            multiplayer = humans > 1;
            return session.Roster.Players.Count != 0;
        }

        // The server holds the start until every player has loaded
        // (ServerHello and SetPaused carry it). Nobody commands before the
        // hold ends.
        public bool WaitingForPlayers { get; private set; }

        // Raised when the start hold ends: the match starts for everyone.
        public event Action? Started;

        // The match's first tick, from the release of the start hold; null
        // for a match that held nothing.
        public ulong? StartTick { get; private set; }

        // This client's presentation has reached the shared start tick:
        // every client starts its opening transition then.
        public bool StartPresented
        {
            get
            {
                if (StartTick is not { } tick || session.State == WorldSessionState.Disposed) return true;
                using EntityQuery clocks = session.World.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<C3ReplicaClock>());
                return clocks.IsEmptyIgnoreFilter || clocks.GetSingleton<C3ReplicaClock>().PresentedTick >= tick;
            }
        }

        // Original Ctrl+Enter is ally chat only online, after match start.
        // Human roster seats define online play; AI and spectators do not.
        public bool CanChatToAllies
        {
            get
            {
                if (!session.Players.IsJoined || Hello == null || WaitingForPlayers) return false;
                int humans = 0;
                foreach (C3RosterPlayer player in session.Roster.Players)
                    if (player.Kind == C3PlayerKind.Human) humans++;
                return humans > 1;
            }
        }

        // Team chat reaches the sender's nonzero map teams (C3MatchPlayers
        // routes it); offered only when another human plays on one of them.
        public bool HasTeammates
        {
            get
            {
                if (!CanChatToAllies || session.Players.Player is not int self || session.Bootstrap is not { } bootstrap)
                    return false;
                IReadOnlyList<C3RosterPlayer> players = session.Roster.Players;
                foreach (WorldParticipant own in bootstrap.Blueprint.Participants)
                {
                    if (own.Team == 0 || !players[self].Controls.Contains(own.SlotId)) continue;
                    for (int index = 0; index < players.Count; index++)
                    {
                        if (index == self || players[index].Kind != C3PlayerKind.Human) continue;
                        foreach (WorldParticipant other in bootstrap.Blueprint.Participants)
                            if (other.Team == own.Team && players[index].Controls.Contains(other.SlotId))
                                return true;
                    }
                }
                return false;
            }
        }

        public event Action<string>? MatchEnded;

        // The server's remaining-time corrections anchor a local real-time deadline.
        internal Func<double> Clock { get; set; } = () => Time.realtimeSinceStartupAsDouble;
        public double? EndsAt { get; private set; }
        public uint? SecondsUntilEnd => EndsAt is { } at
            ? (uint)Math.Max(0, Math.Ceiling(at - Clock())) : null;

        public event Action<uint>? EndsIn;

        // After the server changed its pause state or speed (not on
        // ServerHello).
        public event Action<bool>? PausedChanged;
        public event Action<float>? SpeedChanged;
        public event Action<C3SetSpeedRejectReason>? SpeedRejected;

        // The external spectators' admission in force, as the server tells
        // every player on its join and on every change; unavailable before.
        public C3SpectatorPolicy SpectatorPolicy { get; private set; }
        public event Action? SpectatorPolicyChanged;

        // This player may change the policy: it controls the match, and the
        // match broadcasts to external spectators.
        public bool SpectatorPolicyEditable => session.Players.MayControlMatch && SpectatorPolicy.Available;

        // The server refused this player's policy or kick.
        public event Action<C3SpectatorAdminRejectReason>? SpectatorAdminRejected;

        // This player's pause was refused: the seconds until its next one.
        public event Action<uint>? PauseRejected;

        // A chat line: the writer's roster index, text and ally mode.
        public event Action<int, string, bool>? ChatReceived;
        public event Action? ChatRateLimited;
        // A reply to a server command this client sent, or its failure.
        public event Action<string, bool>? CommandReplied;
        // The lines received so far, for a chat shown after they came.
        private readonly List<C3Chat> chat = new();
        public IReadOnlyList<C3Chat> Chat => chat;

        public void RequestPaused(bool paused) =>
            transport.SendOutOfBandToServer(C3SetPausedCodec.Packet(new C3SetPaused(paused)));

        // While loading: tells the server, at most once a second, that the
        // load made progress (C3LoadProgress).
        public void ReportProgress(C3LoadProgress load)
        {
            if (reportedLoaded || session.State == WorldSessionState.Disposed ||
                !progress.Due(load, Time.realtimeSinceStartupAsDouble)) return;
            transport.SendOutOfBandToServer(C3MatchLoadingCodec.Packet(new C3MatchLoading(progress.Reported)));
        }

        // Once per client, after its loading screen is hidden: the start
        // hold waits for it.
        public void ReportLoaded()
        {
            if (reportedLoaded || session.State == WorldSessionState.Disposed) return;
            reportedLoaded = true;
            transport.SendOutOfBandToServer(C3MatchLoadedCodec.Packet(new C3MatchLoaded()));
            session.Reporting?.Loaded();
        }

        // A loaded client that switched back to its server in process (a
        // failed editor swap) is loaded there again.
        internal void ReportLoadedAgain()
        {
            if (!reportedLoaded || session.State == WorldSessionState.Disposed) return;
            transport.SendOutOfBandToServer(C3MatchLoadedCodec.Packet(new C3MatchLoaded()));
        }

        // Only the host's request in a match whose speed it may change is
        // honoured; any other is answered with SpeedRejected.
        public void RequestSpeed(float speed) =>
            transport.SendOutOfBandToServer(C3SetSpeedCodec.Packet(new C3SetSpeed(speed)));

        // The speed keys' step: the next preset up or down from the nearest
        // one, clamped to the presets.
        public void StepSpeed(int direction)
        {
            if (!C3WorldCatalogAccess.TryGet(session.World.EntityManager, out C3WorldCatalogs? catalogs)) return;
            C3MatchPresets presets = catalogs.Presets;
            int current = presets.NearestSpeed(Speed);
            if (current < 0) return;
            int next = Math.Clamp(current + direction, 0, presets.Speeds.Count - 1);
            if (next != current) RequestSpeed(presets.Speeds.Rows[next].Speed);
        }

        // For watchers that join from now on; those watching stay. password:
        // null keeps it, empty clears it. Answered with SpectatorPolicyChanged
        // or SpectatorAdminRejected.
        public void RequestSpectatorPolicy(C3SpectatorsRule mode, string? password, C3SpectatorDelayRule delay) =>
            transport.SendOutOfBandToServer(C3SpectatorAdminCodec.Packet(new C3SetSpectatorPolicy(mode, password, delay)));

        // A watcher of the delayed broadcast, by C3MatchWatcher.Id.
        public void RequestKickWatcher(uint id) =>
            transport.SendOutOfBandToServer(C3SpectatorAdminCodec.Packet(C3KickSpectator.Watcher(id)));

        // A live in-room spectator's seat, by roster index; never a playing seat.
        public void RequestKickSpectator(int player) =>
            transport.SendOutOfBandToServer(C3SpectatorAdminCodec.Packet(C3KickSpectator.Seat(player)));

        // The server routes the line to eligible joined players, including its sender.
        public void SendChat(string text, bool alliesOnly = false) =>
            transport.SendOutOfBandToServer(C3ChatSendCodec.Packet(new C3ChatSend(text, alliesOnly)));

        // The server routes the ping to the sender's team, this client too.
        public void SendPing(in C3PingSend ping) =>
            transport.SendOutOfBandToServer(C3PingSendCodec.Packet(ping));

        // A ping from this client's team, or its own.
        public event Action<C3Ping>? PingReceived;
        // The server refused this client's pings for now.
        public event Action? PingRateLimited;

        // A replaced server: its successor resends the lines this client may
        // read, so a chat showing the dropped ones starts over.
        public event Action? ChatCleared;

        internal void ClearChat()
        {
            chat.Clear();
            RestoringChat = true;
            ChatCleared?.Invoke();
        }

        // Until the results that follow a join's backlog on the same lane,
        // a line this client gets is that backlog: read back with the rest,
        // not news, so it sounds nothing. A replaced server's join starts it
        // over.
        public bool RestoringChat { get; private set; } = true;

        internal void ChatRestored() => RestoringChat = false;

        // A server command (C3CommandSet) by name with its words; the server
        // checks its permission and answers with CommandReplied.
        public void SendCommand(string name, IReadOnlyList<string> arguments) =>
            transport.SendOutOfBandToServer(C3MatchCommandCodec.Packet(new C3MatchCommand(name, arguments)));

        // The server answers with MatchResults once this player is out.
        public void RequestSurrender() =>
            transport.SendOutOfBandToServer(C3SurrenderCodec.Packet(new C3Surrender()));

        // Completes once the server has written its replay recording up to
        // now, with the tick of the world snapshot it wrote too, if any, as
        // a checkpoint of this kind; only the host's request is answered,
        // including a spectator host. A request while another is pending
        // goes once that one is answered.
        // Completes off the main thread, so a caller ticking the match back
        // to back sees it complete without yielding a frame.
        public Task<ulong?> FlushRecordingAsync(C3SaveKind kind = C3SaveKind.Save, string name = "") =>
            FlushAsync(new C3FlushRecording(kind, name)).ContinueWith(flushed => flushed.Result.SnapshotTick,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        // The whole answer, with the snapshot's tick.
        public Task<C3RecordingFlushed> FlushAsync(C3FlushRecording request)
        {
            if (recordingFlushed is { } pending)
            {
                if (pending.Request.Kind == request.Kind && pending.Request.Name == request.Name) return pending.Flushed.Task;
                return AfterAsync(pending.Flushed.Task);
            }

            // An in-process server answers before the send returns.
            TaskCompletionSource<C3RecordingFlushed> flushed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            recordingFlushed = (flushed, request);
            transport.SendOutOfBandToServer(C3FlushRecordingCodec.Packet(request));
            return flushed.Task;

            Task<C3RecordingFlushed> AfterAsync(Task<C3RecordingFlushed> previous) =>
                previous.ContinueWith(_ => FlushAsync(request), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
        }

        // The departed host, back in its seat, stops its server
        // (C3MatchStopServer) and leaves: sent with the disconnect, as
        // RequestShutdown is.
        public void RequestStopServer(C3JoinCredential credential)
        {
            session.Reporting?.Left(C3MatchLeft.Left);
            transport.DisconnectFromServer(C3MatchStopServerCodec.Packet(new C3MatchStopServer(credential)));
        }

        // Sends Shutdown with the disconnect, so it arrives even when the
        // client world is disposed in the same frame.
        public void RequestShutdown(string reason)
        {
            session.Reporting?.Left(C3MatchLeft.Left);
            transport.DisconnectFromServer(C3ShutdownCodec.Packet(new C3Shutdown(reason)));
        }

        public void Dispose()
        {
            transport.Unhandle(C3Packets.ServerHello, OnServerHello);
            transport.Unhandle(C3Packets.SetPaused, OnSetPaused);
            transport.Unhandle(C3Packets.SetPausedRejected, OnSetPausedRejected);
            transport.Unhandle(C3Packets.SpeedChanged, OnSpeedChanged);
            transport.Unhandle(C3Packets.SetSpeedRejected, OnSetSpeedRejected);
            transport.Unhandle(C3Packets.SpectatorPolicy, OnSpectatorPolicy);
            transport.Unhandle(C3Packets.SpectatorAdminRejected, OnSpectatorAdminRejected);
            transport.Unhandle(C3Packets.Chat, OnChat);
            transport.Unhandle(C3Packets.SpectatorChat, OnSpectatorChat);
            transport.Unhandle(C3Packets.MatchEnded, OnMatchEnded);
            transport.Unhandle(C3Packets.MatchEndsIn, OnMatchEndsIn);
            transport.Unhandle(C3Packets.RecordingFlushed, OnRecordingFlushed);
            transport.Unhandle(C3Packets.CommandReply, OnCommandReply);
            transport.Unhandle(C3Packets.RecordingTrouble, OnRecordingTrouble);
        }

        private void OnCommandReply(int peerId, in C3MatchCommandReply message) =>
            CommandReplied?.Invoke(message.Text, message.Failed);

        private void OnRecordingTrouble(int peerId, in C3RecordingTrouble trouble) => RecordingTrouble?.Invoke(trouble);

        private void OnRecordingFlushed(int peerId, in C3RecordingFlushed message)
        {
            TaskCompletionSource<C3RecordingFlushed>? flushed = recordingFlushed?.Flushed;
            recordingFlushed = null;
            flushed?.SetResult(message);
        }

        private void OnServerHello(int peerId, in C3ServerHello message)
        {
            Hello = message;
            WaitingForPlayers = message.WaitingForPlayers;
            PausedBy = message.PausedBy;
            Holds = message.PauseHolds;
            ResumesAt = ResumeTime(message.ResumesIn);
            ApplyPaused(message.Paused);
            ApplySpeed(message.Speed);
            ServerBuild = message.Protocol != C3NetworkProtocol.Version
                ? (message.Build.Length != 0 ? message.Build : $"protocol {message.Protocol}")
                : null;
            if (ServerBuild != null) ServerBuildDiffers?.Invoke(ServerBuild);
        }

        private void OnSetPaused(int peerId, in C3SetPaused message)
        {
            bool started = WaitingForPlayers && !message.WaitingForPlayers;
            WaitingForPlayers = message.WaitingForPlayers;
            if (started && message.StartTick != 0) StartTick = message.StartTick;
            PausedBy = message.By;
            Holds = message.Holds;
            ResumesAt = ResumeTime(message.ResumesIn);
            ResumedAutomatically = message.ResumedAutomatically;
            if (ApplyPaused(message.Paused))
            {
                PausedChanged?.Invoke(message.Paused);
            }
            else if (session.State != WorldSessionState.Disposed)
            {
                PauseHoldsChanged?.Invoke();
            }

            if (started && session.State != WorldSessionState.Disposed)
            {
                Started?.Invoke();
            }
        }

        private static double? ResumeTime(uint milliseconds) => milliseconds == 0
            ? null
            : Time.realtimeSinceStartupAsDouble + milliseconds / 1000.0;

        private void OnSpeedChanged(int peerId, in C3SpeedChanged message)
        {
            if (ApplySpeed(message.Speed))
            {
                SpeedChanged?.Invoke(message.Speed);
            }
        }

        private void OnSetSpeedRejected(int peerId, in C3SetSpeedRejected message) =>
            SpeedRejected?.Invoke(message.Reason);

        private void OnSpectatorPolicy(int peerId, in C3SpectatorPolicy message)
        {
            SpectatorPolicy = message;
            SpectatorPolicyChanged?.Invoke();
        }

        private void OnSpectatorAdminRejected(int peerId, in C3SpectatorAdminRejected message) =>
            SpectatorAdminRejected?.Invoke(message.Reason);

        private void OnSetPausedRejected(int peerId, in C3SetPausedRejected message) =>
            PauseRejected?.Invoke(message.Wait);

        // An in-room spectator's spectator chat, which a watcher's stream brings its own way.
        private void OnSpectatorChat(int peerId, in C3SpectatorChat message) => session.RaiseSpectatorChat(message);

        private void OnChat(int peerId, in C3Chat message)
        {
            if (message.RateLimited) ChatRateLimited?.Invoke();
            else
            {
                chat.Add(message);
                if (chat.Count > C3ServerPlayerViewSystem.ChatBacklogLines) chat.RemoveAt(0);
                ChatReceived?.Invoke(message.Player, message.Text, message.AlliesOnly);
            }
        }

        private void OnPing(int peerId, in C3Ping message)
        {
            if (message.RateLimited) PingRateLimited?.Invoke();
            else PingReceived?.Invoke(message);
        }

        private void OnMatchEnded(int peerId, in C3MatchEnded message)
        {
            EndsAt = null;
            MatchEnded?.Invoke(message.Reason);
        }

        private void OnMatchEndsIn(int peerId, in C3MatchEndsIn message)
        {
            EndsAt = Clock() + message.Seconds;
            EndsIn?.Invoke(message.Seconds);
        }

        private bool ApplyPaused(bool paused)
        {
            if (IsPaused == paused || session.State == WorldSessionState.Disposed)
            {
                return false;
            }

            // A paused client keeps simulating on the frozen time, so what
            // the paused server sends, a site laid meanwhile, shows.
            session.SetPaused(paused, simulate: true);
            IsPaused = paused;
            return true;
        }

        private bool ApplySpeed(float speed)
        {
            if (Speed == speed || session.State == WorldSessionState.Disposed)
            {
                return false;
            }

            session.SetSpeed(speed);
            Speed = speed;
            return true;
        }
    }
}
