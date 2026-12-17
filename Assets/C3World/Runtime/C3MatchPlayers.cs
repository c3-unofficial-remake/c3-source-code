// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Lobby;
using C3Runtime;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using C3Replication;

namespace C3World
{
    // The server end of the join handshake, one per server session. It binds
    // connections to roster players and is the only writer of
    // C3ConnectionPlayer. A player whose countries all have a match result
    // commands nothing from then on, retaining its allied view until no
    // ally is playing.
    // It also takes surrenders and tells every player the results. A player
    // who leaves for good, or stays disconnected for the absence timeout,
    // surrenders.
    public sealed class C3MatchPlayersServer : IDisposable
    {
        // Not configurable; seconds on the absence clock (C3AbsenceClock).
        public static readonly TimeSpan AbsenceTimeout = TimeSpan.FromMinutes(5);
        // How often the roster may bring every client the players' round
        // trips, and how far one must move from what was sent to send again.
        public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(2);
        public const uint PingResendStep = 10;

        private const string ReplacedReason = "Another connection joined as this player.";
        private const string LeftReason = "The player gave the seat up.";
        private const string KickedReason = "The host removed you from the match.";

        private readonly C3ServerSession session;
        private readonly C3NetworkTransportSystem transport;
        // A hosted room moves the host (SetHost).
        private C3MatchRoster roster;
        private readonly C3MatchResultSystem results;
        // The connection of each roster player, by player index.
        private readonly int?[] peers;
        private readonly bool[] joinedOnce;
        // The player's current connection reported MatchLoaded.
        private readonly bool[] loaded;
        // The start no longer waits for the player: it left the room or
        // went silent while loading. Cleared when it joins.
        private readonly bool[] givenUp;
        // When the player last showed loading progress, in Clock seconds;
        // NaN until its first contact (a join or a relayed report).
        private readonly double[] lastProgress;
        // The highest loading progress the player's current client reported.
        private readonly long[] progress;
        // The player left the match for good (MatchLeave): its credential
        // seats nobody from then on.
        private readonly bool[] released;
        // The host of a player-hosted match whose process left without
        // stopping the match (HostLeft).
        private int? departedHost;
        // Seconds of match time the player has been away.
        private readonly double[] absent;
        // The player reconnected and has yet to load: still away.
        private readonly bool[] rejoining;
        private double lastAbsenceUpdate = double.NaN;
        private double absenceRate;
        // The start hold is on, since this Clock second.
        private bool waiting;
        private double waitingSince;
        private readonly Dictionary<int, int> playersByPeer = new();
        private uint rosterBroadcast;
        private double lastPingBroadcast = double.NaN;
        private uint[] sentPings = Array.Empty<uint>();
        private readonly Dictionary<int, PlayerSlotId> controlledSides = new();
        // Connections that watch as a spectator without a roster seat: the
        // replay recorder. They get what every player gets, except ally chat.
        // Sends iterate a copy: a recorder that fell behind stops, and leaves
        // this set, inside the send.
        private readonly HashSet<int> observers = new();
        // Only a match of several humans limits pauses, as the original's
        // offline game does not.
        private readonly bool multiplayer;
        private readonly C3PauseAllowance pauses;

        private C3MatchPlayersServer(
            C3ServerSession session,
            C3NetworkTransportSystem transport,
            C3MatchRoster roster,
            IReadOnlyList<WorldParticipant> participants)
        {
            this.session = session;
            this.transport = transport;
            this.roster = roster;
            foreach (C3RosterCountry country in roster.Countries)
            {
                if (!Contains(participants, country.Slot))
                    throw new ArgumentException($"Roster slot {country.Slot} is not a world participant.",
                        nameof(participants));
            }

            peers = new int?[roster.Players.Count];
            joinedOnce = new bool[roster.Players.Count];
            loaded = new bool[roster.Players.Count];
            givenUp = new bool[roster.Players.Count];
            lastProgress = new double[roster.Players.Count];
            progress = new long[roster.Players.Count];
            released = new bool[roster.Players.Count];
            absent = new double[roster.Players.Count];
            rejoining = new bool[roster.Players.Count];
            pauses = new C3PauseAllowance(roster.Players.Count);
            results = session.World.GetExistingSystemManaged<C3MatchResultSystem>();
            int humans = 0;
            foreach (C3MatchPlayer player in roster.Players) humans += player.Kind == C3PlayerKind.Human ? 1 : 0;
            multiplayer = humans > 1;
        }

        // Seats the roster's players as they join from here.
        internal static C3MatchPlayersServer Start(C3ServerSession session, C3NetworkTransportSystem transport, C3MatchRoster roster, IReadOnlyList<WorldParticipant> participants)
        {
            var started = new C3MatchPlayersServer(session, transport, roster, participants);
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
            if (multiplayer) session.World.EntityManager.CreateSingleton<C3MultiplayerMatch>();
            transport.Handle(C3Packets.Join, OnJoin);
            transport.PeerDisconnected += OnPeerDisconnected;
            transport.Handle(C3Packets.Surrender, OnSurrender);
            transport.Handle(C3Packets.MatchLoaded, OnMatchLoaded);
            transport.Handle(C3Packets.MatchLoading, OnMatchLoading);
            results.ResultsChanged += OnResultsChanged;
            facts = session.World.GetExistingSystemManaged<C3AchievementFactSystem>();
            if (facts != null) facts.Reported += SendFact;
        }

        private C3AchievementFactSystem? facts;

        // A fact toward a slot's achievements goes to the humans who play
        // the slot, as the mission's presentation does.
        private void SendFact(PlayerSlotId slot, C3AchievementFact fact)
        {
            byte[]? packet = null;
            for (int player = 0; player < roster.Players.Count; player++)
            {
                C3MatchPlayer seat = roster.Players[player];
                if (seat.Kind != C3PlayerKind.Human || seat.Controls.IsEmpty || seat.Controls.Primary != slot ||
                    peers[player] is not int peer) continue;
                packet ??= C3AchievementFactCodec.Packet(fact);
                transport.SendOutOfBand(peer, packet);
            }
        }

        // A connection joined as a player (its roster index); raised after
        // JoinAccepted is sent.
        public event Action<int>? Joined;

        // A playing player's connection dropped in a match of several
        // humans (its roster index): the match pauses for it.
        public event Action<int>? Dropped;

        // A player left for good and surrendered (its roster index).
        public event Action<int>? Released;

        // The start stopped waiting for a player (its roster index): its
        // client reported MatchLoaded, or it was given up.
        public event Action<int>? Settled;

        public C3RosterView Roster =>
            roster.View(index => peers[index].HasValue, index => loaded[index], SurrendersIn, idleBots, PingOf);

        // The roster a player sees. Under Hide opponent
        // names, a player it shares no team with goes by a stand-in until the
        // match is decided.
        internal C3RosterView RosterFor(int viewer)
        {
            C3RosterView view = Roster;
            // A player that surrendered or lost watches as a spectator.
            bool spectator = ConnectionPlayer(viewer).Controls.IsEmpty;
            if (MatchDecided || !session.Rules.HidesNamesFrom(spectator)) return view;
            var players = new C3RosterPlayer[view.Players.Count];
            for (int index = 0; index < players.Length; index++)
            {
                C3RosterPlayer player = view.Players[index];
                players[index] = index == viewer || SharesTeam(viewer, index)
                    ? player
                    : new C3RosterPlayer("#" + (index + 1), player.Kind, player.IsHost, player.Controls,
                        player.Connected, player.Loaded, player.SurrendersIn, player.PingMilliseconds);
            }

            return new C3RosterView(view.Countries, players, view.Hosted, view.IdleBots);
        }

        private C3ControlSet idleBots;

        // The external spectators (C3SpectatorStreamServerSystem).
        private IReadOnlyList<C3MatchWatcher> watchers = Array.Empty<C3MatchWatcher>();

        internal void SetWatchers(IReadOnlyList<C3MatchWatcher> current)
        {
            watchers = current;
            foreach ((int peerId, int player) in new List<KeyValuePair<int, int>>(playersByPeer))
                transport.SendOutOfBand(peerId, WatchersPacket(player));
        }

        // Under Hide names the watchers go by stand-ins, as opponents do in
        // RosterFor, numbered on from the roster. Only a player that may
        // control the match, which kicks them, learns their identities.
        private byte[] WatchersPacket(int viewer)
        {
            bool spectator = ConnectionPlayer(viewer).Controls.IsEmpty;
            bool named = MatchDecided || !session.Rules.HidesNamesFrom(spectator);
            bool controls = roster.MayControlMatch(viewer);
            var seen = new C3MatchWatcher[watchers.Count];
            for (int index = 0; index < seen.Length; index++)
            {
                C3MatchWatcher watcher = watchers[index];
                seen[index] = new C3MatchWatcher(watcher.Id,
                    named ? watcher.Name : "#" + (roster.Players.Count + index + 1),
                    controls ? watcher.Identity : string.Empty);
            }

            return C3MatchWatchersCodec.Packet(new C3MatchWatchers(seen));
        }

        // To the players alone: the recording keeps no spectator
        // administration.
        internal void SendToPlayers(byte[] packet)
        {
            foreach (int peerId in new List<int>(playersByPeer.Keys)) transport.SendOutOfBand(peerId, packet);
        }

        // A seat that joined to watch, not a country's player that lost: it
        // chats with the external spectators, apart from the players.
        internal bool Spectates(int player) => roster.Players[player].Kind == C3PlayerKind.Spectator;

        // A player's chat line or surrender, for the match file's actions.
        internal event Action<C3MatchAction>? Acted;

        private void Act(int player, C3ActionKind kind, C3ActionReason reason, byte[] body)
        {
            PlayerSlotId primary = roster.Players[player].Controls.Primary;
            Acted?.Invoke(new C3MatchAction(primary.IsValid ? primary.Value : 0, false, kind,
                reason == C3ActionReason.None ? C3ActionOutcome.Accepted : C3ActionOutcome.Rejected, reason, body));
        }

        // A player's line the chat's rate limit dropped.
        internal void ChatRefused(int player, string text, bool alliesOnly)
        {
            if (!Spectates(player))
                Act(player, C3ActionKind.Chat, C3ActionReason.RateLimited, C3MatchActions.ChatBody(text, alliesOnly));
        }

        internal string NameOf(int player) => roster.Players[player].Name;

        // The host releases a live in-room spectator's seat, as its leave
        // would: its credential seats nobody from then on. Never a seat that
        // plays a country, nor the host's.
        internal C3SpectatorAdminRejectReason? KickSpectator(int player)
        {
            if (player < 0 || player >= roster.Players.Count || released[player])
                return C3SpectatorAdminRejectReason.NotFound;
            if (!roster.Players[player].Controls.IsEmpty || roster.Players[player].IsHost)
                return C3SpectatorAdminRejectReason.PlayingSeat;
            Release(player, "was removed by the host", KickedReason);
            return null;
        }

        // An AI country's bot does not run: everyone sees its country idle.
        internal void SetBotIdle(PlayerSlotId slot)
        {
            if (idleBots.Contains(slot) ||
                !System.Linq.Enumerable.Any(roster.Countries, country => country.Slot == slot && country.Bot != null))
                return;
            idleBots = idleBots.With(slot);
            BroadcastRoster(except: null);
        }

        public int PlayerCount => roster.Players.Count;
        // More than one human plays: the match rules on pauses and speed apply.
        internal bool Multiplayer => multiplayer;
        // Roster players with a live match connection.
        public int ConnectedPlayers => playersByPeer.Count;

        // Seconds for the start hold's silence rule; tests replace it.
        internal Func<double> Clock { get; set; } = () =>
            System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

        // The start waits for no one: each player has loaded or was given up.
        public bool EveryPlayerLoaded
        {
            get
            {
                for (int player = 0; player < loaded.Length; player++)
                {
                    if (!loaded[player] && !givenUp[player]) return false;
                }

                return true;
            }
        }

        // The start hold begins. A player's silence clock starts at its
        // first contact; the cap counts from now for everyone.
        internal void StartWaiting()
        {
            waiting = true;
            waitingSince = Clock();
            for (int player = 0; player < lastProgress.Length; player++)
            {
                if (!peers[player].HasValue) lastProgress[player] = double.NaN;
            }
        }

        internal void StopWaiting() => waiting = false;

        // The player's client reports its loading progress (C3LoadProgress),
        // over the match connection or, before it connects, through its room
        // (C3ServerControl.PlayerProgress). Only a strictly higher value
        // than its last counts: a repeated report shows no progress.
        public void NoteProgress(int player, long value)
        {
            if (player < 0 || player >= lastProgress.Length) return;
            if (!double.IsNaN(lastProgress[player]) && value <= progress[player]) return;
            progress[player] = value;
            lastProgress[player] = Clock();
        }

        // The roster player that holds the host role, if any.
        public int? Host
        {
            get
            {
                for (int index = 0; index < roster.Players.Count; index++)
                    if (roster.Players[index].IsHost) return index;
                return null;
            }
        }

        // The player has a match connection.
        public bool SeatConnected(int player) => peers[player].HasValue;

        // The player left for good: it left the match or gave its seat up.
        public bool SeatReleased(int player) => released[player];

        // A hosted room's controller changed (C3HostedRoomServer):
        // the player that controls the match from now on, or none.
        public void SetHost(int? player)
        {
            if (player is { } requested && (requested < 0 || requested >= roster.Players.Count)) player = null;
            bool unchanged = true;
            for (int index = 0; index < roster.Players.Count; index++)
                unchanged &= roster.Players[index].IsHost == (index == player);
            if (unchanged) return;
            roster = roster.WithHost(player);
            Debug.Log($"C3 match host is now player {(player is { } host ? host.ToString() : "none")}.");
            BroadcastRoster(except: null);
            // The new host learns the watchers' identities it kicks by.
            if (watchers.Count > 0) SetWatchers(watchers);
        }

        // The host's process left a player-hosted match and its server plays
        // on for the others: the host keeps its seat
        // and counts down to surrender as any absent player, and nobody
        // controls the match from then on. The host may rejoin with its
        // credential, still controlling nothing.
        internal void HostLeft()
        {
            for (int index = 0; index < roster.Players.Count; index++)
            {
                if (roster.Players[index].IsHost) departedHost = index;
            }

            SetHost(null);
        }

        // A roster player is connected, a departed host back in its seat too.
        internal bool AnyoneConnected => playersByPeer.Count > 0;

        // A connected player may pause and resume (MayPause).
        internal bool AnyonePlayingConnected
        {
            get
            {
                foreach (int player in playersByPeer.Values)
                {
                    if (IsPlaying(player)) return true;
                }

                return false;
            }
        }

        internal bool AnyoneMayRejoin => RejoinablePlayers > 0;

        // A dropped playing player's seat still counts down to its surrender.
        internal bool AnySeatCountingDown
        {
            get
            {
                for (int player = 0; player < absent.Length; player++)
                    if (IsAbsent(player)) return true;
                return false;
            }
        }

        // Disconnected players that may still rejoin: each before it
        // surrenders or its countries are lost, a departed host or a
        // spectator that watched until it gives its seat up.
        internal int RejoinablePlayers
        {
            get
            {
                int rejoinable = 0;
                for (int player = 0; player < absent.Length; player++)
                {
                    bool waits = player == departedHost ||
                        roster.Players[player].Kind == C3PlayerKind.Spectator && joinedOnce[player];
                    if (IsAbsent(player) || waits && !released[player] && !peers[player].HasValue)
                        rejoinable++;
                }

                return rejoinable;
            }
        }

        internal bool MatchDecided => results.IsFinished;

        // The player left the room while loading. A player playing on the
        // match connection keeps playing: only its lobby link went away.
        public void LeftRoom(int player)
        {
            if (player < 0 || player >= peers.Length || peers[player].HasValue) return;
            GiveUp(player, "left the room while loading");
        }

        // Gives up on every player that, since its first contact, has shown
        // no loading progress for the silence period, and on every player
        // still loading at the cap after the hold began.
        internal void GiveUpOnSilent(TimeSpan silence, TimeSpan cap)
        {
            double now = Clock();
            for (int player = 0; player < lastProgress.Length; player++)
            {
                if (now - waitingSince >= cap.TotalSeconds)
                    GiveUp(player, FormattableString.Invariant($"was still loading after {cap.TotalMinutes:0} min"));
                else if (now - lastProgress[player] >= silence.TotalSeconds)
                    GiveUp(player, FormattableString.Invariant($"was silent for {silence.TotalSeconds:0} s while loading"));
            }
        }

        // The host started without the players still loading.
        internal void GiveUpOnEveryone()
        {
            for (int player = 0; player < loaded.Length; player++) GiveUp(player, "was still loading when the host started");
        }

        private void GiveUp(int player, string why)
        {
            if (loaded[player] || givenUp[player]) return;
            givenUp[player] = true;
            if (!waiting) return;
            Debug.Log($"C3 player {player} {why}; the start no longer waits for it.");
            Settled?.Invoke(player);
        }

        // What a pre-join connection learns about the credential's seat.
        internal C3MatchSeat SeatOf(C3JoinCredential credential)
        {
            if (!credential.IsValid) return C3MatchSeat.Unknown;
            int player = FindPlayer(credential);
            return player < 0 ? C3MatchSeat.Gone : peers[player].HasValue ? C3MatchSeat.Taken : C3MatchSeat.Free;
        }

        // The credential is the departed host's, still seated: it may stop
        // the server its process left playing on (C3MatchStopServer). A
        // hosted room's server has no departed host.
        internal bool MayStopServer(C3JoinCredential credential) =>
            credential.IsValid && departedHost is { } host && FindPlayer(credential) == host;

        // The credential's player leaves the match for good (Abandon): it
        // surrenders, as the original's leaver does.
        internal bool Release(C3JoinCredential credential)
        {
            int player = FindPlayer(credential);
            if (player < 0) return false;
            Release(player, "left the match");
            return true;
        }

        // Each frame: a disconnected player's absence grows by the real
        // seconds since the last frame times rate, match seconds per real
        // second, and one absent for the timeout surrenders. Every player
        // hears the time left again when the rate changes.
        internal void UpdateAbsence(double rate)
        {
            double now = Clock();
            double elapsed = !double.IsNaN(lastAbsenceUpdate) ? Math.Max(0, now - lastAbsenceUpdate) * rate : 0;
            bool resync = rate != absenceRate;
            lastAbsenceUpdate = now;
            absenceRate = rate;
            bool anyAbsent = false;
            for (int player = 0; player < absent.Length; player++)
            {
                if (!IsAbsent(player)) continue;
                absent[player] += elapsed;
                if (absent[player] < AbsenceTimeout.TotalSeconds)
                {
                    anyAbsent = true;
                    continue;
                }

                Release(player, FormattableString.Invariant(
                    $"was disconnected for {AbsenceTimeout.TotalMinutes:0} min"));
            }

            if (resync && anyAbsent) BroadcastRoster(except: null);
        }

        // Each frame: once per PingInterval, the roster goes out again when a
        // player's round trip moved by PingResendStep since it was sent, or
        // the player connected or dropped.
        internal void UpdatePings()
        {
            double now = Clock();
            if (now - lastPingBroadcast < PingInterval.TotalSeconds) return;
            lastPingBroadcast = now;
            var pings = new uint[peers.Length];
            bool moved = sentPings.Length != pings.Length;
            for (int player = 0; player < pings.Length; player++)
            {
                pings[player] = PingOf(player);
                if (!moved && pings[player] != sentPings[player] &&
                    (pings[player] == 0 || sentPings[player] == 0 ||
                     Math.Abs((long)pings[player] - sentPings[player]) >= PingResendStep))
                    moved = true;
            }

            if (!moved) return;
            sentPings = pings;
            BroadcastRoster(except: null);
        }

        private uint PingOf(int player) =>
            peers[player] is int peerId ? (uint)Math.Max(0, transport.PingMilliseconds(peerId)) : 0;

        // A player gone for good: its seat is released, the start no longer
        // waits for it and it surrenders its countries. A connection still
        // playing it is dropped.
        private void Release(int player, string why, string reason = LeftReason)
        {
            released[player] = true;
            Debug.Log($"C3 player {player} {why}; its seat is released and it surrenders.");
            if (peers[player] is int peerId)
            {
                playersByPeer.Remove(peerId);
                peers[player] = null;
                givenUp[player] |= loaded[player];
                loaded[player] = false;
                if (transport.TryGetConnection(peerId, out Entity connection))
                {
                    session.World.EntityManager.RemoveComponent<C3ConnectionPlayer>(connection);
                }

                transport.Disconnect(peerId, C3MatchEndedCodec.Packet(new C3MatchEnded(reason)));
            }

            Surrender(player);
            BroadcastRoster(except: null);
            GiveUp(player, why);
            Released?.Invoke(player);
        }

        // The match's pause rule; a single human pauses without limit
        // whatever the rule.
        internal C3PauseRule PauseRule => multiplayer ? session.Rules.Pauses : C3PauseRule.Unlimited;

        // A playing player pauses, as the pause rule allows: under
        // Competitive if it has a pause left (C3PauseAllowance), with wait
        // the seconds until it has one again; never under Off.
        internal bool TryPause(int player, out uint wait)
        {
            wait = 0;
            return PauseRule switch
            {
                C3PauseRule.Unlimited => true,
                C3PauseRule.Competitive => pauses.TryUse(player, Clock(), out wait),
                _ => false
            };
        }

        // Competitive pauses the player may still take; zero for one who
        // plays no country.
        internal byte PausesLeft(int player) => PauseRule == C3PauseRule.Competitive && IsPlaying(player)
            ? (byte)pauses.Left(player, Clock())
            : (byte)0;

        // A playing human with no connection, or back on one but not loaded
        // yet: it is not in the game until it has loaded.
        private bool IsAbsent(int player) =>
            (!peers[player].HasValue || rejoining[player]) && IsPlaying(player);

        // A human with a seat and countries still in the match, connected or
        // not: a winner that plays on (Continue) is one too.
        private bool IsPlaying(int player)
        {
            C3ControlSet controls = roster.Players[player].Controls;
            return !released[player] && roster.Players[player].Kind == C3PlayerKind.Human &&
                !controls.IsEmpty && !C3PlayerResults.AllLost(results.Results, controls);
        }

        private uint SurrendersIn(int player) => IsAbsent(player)
            ? (uint)Math.Max(1, Math.Ceiling(AbsenceTimeout.TotalSeconds - absent[player]))
            : 0;

        internal int? PeerFor(int player) => peers[player];

        public bool IsJoined(int peerId) => playersByPeer.ContainsKey(peerId);

        public bool TryGetPlayer(int peerId, out int player) => playersByPeer.TryGetValue(peerId, out player);

        internal bool Plays(int peerId, C3JoinCredential credential) =>
            playersByPeer.TryGetValue(peerId, out int player) && FindPlayer(credential) == player;

        // Sends a match control packet to every joined connection.
        internal void SendToJoined(byte[] packet)
        {
            foreach (int peerId in new List<int>(playersByPeer.Keys))
            {
                if (!playersByPeer.ContainsKey(peerId)) continue;
                transport.SendOutOfBand(peerId, packet);
            }

            foreach (int peerId in new List<int>(observers))
            {
                transport.SendOutOfBand(peerId, packet);
            }
        }

        // Binds a connection with no link as a spectator, which streams from
        // the snapshot on: it needs no replica bootstrap.
        internal void AddObserver(int peerId)
        {
            if (!transport.TryGetConnection(peerId, out Entity connection))
            {
                throw new ArgumentException($"Peer {peerId} has no connection.", nameof(peerId));
            }

            observers.Add(peerId);
            EntityManager entities = session.World.EntityManager;
            entities.AddComponentData(connection, new C3ConnectionPlayer());
            entities.AddComponent<C3NetworkNeedsEntitySnapshot>(connection);
            transport.SendOutOfBand(peerId, C3RosterChangedCodec.Packet(new C3RosterChanged(Roster)));
            // The results close the backlog, as a joining player's do.
            SendChatBacklog(peerId, null);
            transport.SendOutOfBand(peerId, ResultsPacket());
        }

        internal void RemoveObserver(int peerId) => observers.Remove(peerId);

        internal void SendChat(int sender, string text, bool alliesOnly)
        {
            C3Chat line = new(sender, text, alliesOnly);
            if (sender != C3Chat.ServerSender)
                Act(sender, C3ActionKind.Chat, C3ActionReason.None, C3MatchActions.ChatBody(text, alliesOnly));
            session.World.GetExistingSystemManaged<C3ServerPlayerViewSystem>()?.RecordChat(line,
                roster.Players.Count + 1, (reader, kept) => Reads(reader, kept));
            byte[] packet = C3ChatCodec.Packet(line);
            foreach (int peerId in new List<int>(playersByPeer.Keys))
            {
                if (playersByPeer.TryGetValue(peerId, out int player) && Hears(player, line))
                    transport.SendOutOfBand(peerId, packet);
            }

            if (!alliesOnly)
            {
                foreach (int peerId in new List<int>(observers))
                {
                    transport.SendOutOfBand(peerId, packet);
                }
            }
        }

        // A ping reaches its sender and the players of the sender's nonzero
        // teams, as team chat does; a sender with no team sees its own alone.
        // The recording keeps every team's pings.
        internal void SendPing(int sender, in C3PingSend ping)
        {
            byte[] packet = C3PingCodec.Packet(new C3Ping(sender, ping));
            foreach (int peerId in new List<int>(playersByPeer.Keys))
            {
                if (playersByPeer.TryGetValue(peerId, out int player) &&
                    (player == sender || !Spectates(player) && SharesTeam(sender, player)))
                    transport.SendOutOfBand(peerId, packet);
            }

            foreach (int peerId in new List<int>(observers))
                transport.SendOutOfBand(peerId, packet);
        }

        // An action ping names an item the catalogs hold of a nation whose
        // cells the sender's unit control shows: one of its countries' or
        // that of an object it commands, a captured one of another nation
        // included, or that of the ally's object whose panel it pings. A
        // building or unit, or a research; any other cell names none, only
        // its label.
        internal bool NamesOwnItem(int sender, in C3PingSend ping)
        {
            if (ping.Kind != C3PingKind.Action) return true;
            if (ping.Action == C3PingAction.Command)
                return ping.Nation.Length == 0 && ping.Label.Trim().Length > 0;
            if (string.IsNullOrWhiteSpace(ping.Nation) || string.IsNullOrWhiteSpace(ping.Item) || ping.Item == "null")
                return false;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(session.World.EntityManager);
            if (!HostShowsNation(sender, ping.Subject, ping.Nation) && !ShowsNation(sender, ping.Nation, catalogs))
                return false;
            return ping.Action == C3PingAction.Research
                ? catalogs.Research.TryGet(new C3ResearchId(ping.Nation, ping.Item), out _)
                : catalogs.NationUnits.TryGet(new C3NationUnitId(ping.Nation, ping.Item), out _);
        }

        // The panel of a host on the sender's side shows its own nation's
        // cells, and those of its owner's country.
        private bool HostShowsNation(int sender, ulong host, string nation)
        {
            if (host == 0 || !TryObject(host, out Entity entity)) return false;
            EntityManager entities = session.World.EntityManager;
            PlayerSlotId owner = entities.GetComponentData<WorldEntityOwner>(entity).SlotId;
            if (!OnSide(sender, owner)) return false;
            if (string.Equals(C3WorldCatalogAccess.IdOf(entities, entity).NationSid.ToString(), nation,
                    StringComparison.OrdinalIgnoreCase)) return true;
            foreach (WorldParticipant participant in session.Bootstrap.Blueprint.Participants)
                if (participant.SlotId == owner &&
                    string.Equals(participant.CountrySid, nation, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // A slot the sender commands, or one on a nonzero team with one it
        // commands.
        private bool OnSide(int sender, PlayerSlotId slot)
        {
            C3ControlSet controls = roster.Players[sender].Controls;
            if (controls.Contains(slot)) return true;
            int team = 0;
            foreach (WorldParticipant participant in session.Bootstrap.Blueprint.Participants)
                if (participant.SlotId == slot) team = participant.Team;
            if (team == 0) return false;
            foreach (WorldParticipant participant in session.Bootstrap.Blueprint.Participants)
                if (participant.Team == team && controls.Contains(participant.SlotId)) return true;
            return false;
        }

        private bool ShowsNation(int sender, string nation, C3WorldCatalogs catalogs)
        {
            C3ControlSet controls = roster.Players[sender].Controls;
            foreach (WorldParticipant participant in session.Bootstrap.Blueprint.Participants)
                if (controls.Contains(participant.SlotId) &&
                    string.Equals(participant.CountrySid, nation, StringComparison.OrdinalIgnoreCase))
                    return true;
            EntityManager entities = session.World.EntityManager;
            using EntityQuery objects = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<C3NationUnitIndex>());
            using NativeArray<WorldEntityOwner> owners = objects.ToComponentDataArray<WorldEntityOwner>(Allocator.Temp);
            using NativeArray<C3NationUnitIndex> kinds = objects.ToComponentDataArray<C3NationUnitIndex>(Allocator.Temp);
            for (int index = 0; index < owners.Length; index++)
            {
                if (!controls.Contains(owners[index].SlotId) || !kinds[index].IsResolved) continue;
                C3NationUnitId id = catalogs.NationUnits.DefinitionAt(kinds[index].BlobArrayIndex - 1).Id;
                if (string.Equals(id.NationSid.ToString(), nation, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // A point ping's object, named as the server holds it when the
        // sender's side sees it, the point its own; otherwise the ground at
        // the point, the object and its name dropped.
        internal C3PingSend Named(int sender, in C3PingSend ping, Unity.Mathematics.float2 half)
        {
            Unity.Mathematics.float2 point = Unity.Mathematics.math.clamp(ping.Point, -half, half);
            if (ping.Subject != 0 && TryResource(ping.Subject, out Entity resource, out string kind, out bool deposit))
            {
                // A tree, stone or deposit is named while the sender's side
                // sees its place; a deposit also under the sender's Geology.
                Unity.Mathematics.float2 place = session.World.EntityManager
                    .GetComponentData<Unity.Transforms.LocalTransform>(resource).Position.xz;
                return SeesPlace(sender, place) || deposit && Geology(sender)
                    ? C3PingSend.At(Unity.Mathematics.math.clamp(place, -half, half), ping.Subject, "", kind)
                    : C3PingSend.At(point);
            }
            if (ping.Subject == 0 || !TryObject(ping.Subject, out Entity entity) || !Sees(sender, entity))
                return C3PingSend.At(point);
            EntityManager entities = session.World.EntityManager;
            C3NationUnitId id = C3WorldCatalogAccess.IdOf(entities, entity);
            Unity.Mathematics.float2 at = entities.GetComponentData<Unity.Transforms.LocalTransform>(entity).Position.xz;
            return C3PingSend.At(Unity.Mathematics.math.clamp(at, -half, half), ping.Subject, id.NationSid.ToString(),
                id.ObjectSid.ToString(), entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value);
        }

        // An action ping's host stays when it is on the sender's side, the
        // sender's or a teammate's, its point then the host's own; otherwise
        // the ping keeps its point alone. A teammate's host is told as theirs,
        // and the sender's stock and locks say nothing of it, so they go.
        internal C3PingSend Hosted(int sender, in C3PingSend ping, Unity.Mathematics.float2 half)
        {
            Unity.Mathematics.float2 point = Unity.Mathematics.math.clamp(ping.Point, -half, half);
            ulong host = 0;
            uint hostSlot = 0;
            bool theirs = false;
            EntityManager entities = session.World.EntityManager;
            if (ping.Subject != 0 && TryObject(ping.Subject, out Entity entity) &&
                OnSide(sender, entities.GetComponentData<WorldEntityOwner>(entity).SlotId))
            {
                host = ping.Subject;
                PlayerSlotId owner = entities.GetComponentData<WorldEntityOwner>(entity).SlotId;
                hostSlot = owner.Value;
                theirs = !roster.Players[sender].Controls.Contains(owner);
                point = Unity.Mathematics.math.clamp(
                    entities.GetComponentData<Unity.Transforms.LocalTransform>(entity).Position.xz, -half, half);
            }
            if (theirs) return C3PingSend.For(ping.Action, ping.Nation, ping.Item, ping.Label, point, host, theirs: true,
                hostSlot: hostSlot);
            return C3PingSend.For(ping.Action, ping.Nation, ping.Item, ping.Label, point, host, ping.Values, ping.Locked,
                KnownNeeds(ping.Needs), hostSlot: hostSlot);
        }

        // The needs the catalogs hold, as "unit:nation/id" or
        // "research:nation/id"; any other goes.
        private string[] KnownNeeds(string[] needs)
        {
            if (needs.Length == 0) return needs;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(session.World.EntityManager);
            var known = new List<string>(needs.Length);
            foreach (string need in needs)
            {
                int colon = need.IndexOf(':'), slash = need.IndexOf('/');
                if (colon < 0 || slash < colon) continue;
                string nation = need[(colon + 1)..slash], id = need[(slash + 1)..];
                bool holds = need.StartsWith("unit:", StringComparison.Ordinal)
                    ? catalogs.NationUnits.TryGet(new C3NationUnitId(nation, id), out _)
                    : need.StartsWith("research:", StringComparison.Ordinal) &&
                      catalogs.Research.TryGet(new C3ResearchId(nation, id), out _);
                if (holds) known.Add(need);
            }
            return known.ToArray();
        }

        // A HUD fact keeps the object it is about while the sender's side
        // sees it, its point then the object's; otherwise it has no place.
        internal C3PingSend Informed(int sender, in C3PingSend ping, Unity.Mathematics.float2 half)
        {
            if (ping.Subject == 0 || !TryObject(ping.Subject, out Entity entity) || !Sees(sender, entity))
                return C3PingSend.Info(ping.Item, ping.Label, ping.Values);
            Unity.Mathematics.float2 at = session.World.EntityManager
                .GetComponentData<Unity.Transforms.LocalTransform>(entity).Position.xz;
            return C3PingSend.Info(ping.Item, ping.Label, ping.Values, Unity.Mathematics.math.clamp(at, -half, half),
                ping.Subject);
        }

        // A tree, stone or deposit by its world id: its kind as a ping names
        // it, "deposit:gold" or "surface:wood".
        private bool TryResource(ulong id, out Entity entity, out string kind, out bool deposit)
        {
            kind = string.Empty;
            deposit = false;
            entity = Entity.Null;
            EntityManager entities = session.World.EntityManager;
            if (session.World.GetExistingSystemManaged<C3AuthorityCommandExecutionSystem>() is not { } index ||
                !index.TryGetIndexedEntity(id, out entity) || !entities.Exists(entity) ||
                !entities.HasComponent<Unity.Transforms.LocalTransform>(entity)) return false;
            if (entities.HasComponent<C3ResourceDeposit>(entity))
            {
                deposit = true;
                kind = C3PingTopics.Deposit(entities.GetComponentData<C3ResourceDeposit>(entity).Kind.ToString());
                return true;
            }
            if (!entities.HasComponent<C3SurfaceResource>(entity)) return false;
            kind = C3PingTopics.Surface(entities.GetComponentData<C3SurfaceResource>(entity).Kind);
            return true;
        }

        private bool SeesPlace(int sender, Unity.Mathematics.float2 place)
        {
            if (session.World.GetExistingSystemManaged<C3VisionSystem>() is not { } vision) return true;
            ulong teams = SenderTeams(sender, vision);
            return (teams & vision.RevealedTeams) != 0 || (vision.VisibleTeams(place) & teams) != 0;
        }

        // Geology shows deposits fog hides to a side that researched it.
        private bool Geology(int sender)
        {
            C3PlayerEconomies economies = C3PlayerEconomies.Of(session.World.EntityManager);
            foreach (WorldParticipant participant in session.Bootstrap.Blueprint.Participants)
                if (roster.Players[sender].Controls.Contains(participant.SlotId) &&
                    economies.TryGet(participant.SlotId.Value, out C3PlayerEconomyState? economy) && economy.Geology)
                    return true;
            return false;
        }

        private bool TryObject(ulong id, out Entity entity)
        {
            entity = Entity.Null;
            EntityManager entities = session.World.EntityManager;
            return session.World.GetExistingSystemManaged<C3AuthorityCommandExecutionSystem>() is { } index &&
                index.TryGetIndexedEntity(id, out entity) && entities.Exists(entity) &&
                entities.HasComponent<WorldEntityOwner>(entity) && entities.HasComponent<C3NationUnitIndex>(entity) &&
                entities.HasComponent<Unity.Transforms.LocalTransform>(entity) &&
                entities.GetComponentData<C3NationUnitIndex>(entity).IsResolved;
        }

        // The sender's side sees the object: one of the sender's teams holds
        // it in view, or the match reveals it to them.
        private bool Sees(int sender, Entity entity)
        {
            if (session.World.GetExistingSystemManaged<C3VisionSystem>() is not { } vision) return true;
            ulong teams = SenderTeams(sender, vision);
            return (teams & vision.RevealedTeams) != 0 || (vision.VisibleTeams(entity) & teams) != 0;
        }

        private ulong SenderTeams(int sender, C3VisionSystem vision)
        {
            ulong teams = 0;
            foreach (WorldParticipant participant in session.Bootstrap.Blueprint.Participants)
            {
                if (!roster.Players[sender].Controls.Contains(participant.SlotId)) continue;
                int team = vision.TeamOf(participant.SlotId.Value);
                if (team >= 0) teams |= 1UL << team;
            }
            return teams;
        }

        // The roster seat's credential, for a tool that joins as that seat.
        internal C3JoinCredential CredentialOf(int player) => roster.Players[player].Credential;

        internal void SendServerChat(string text) =>
            SendChat(C3Chat.ServerSender, C3WireText.Clip(text, C3ChatSendCodec.MaximumTextBytes), alliesOnly: false);

        // The recent lines a joining player or observer (player null) may
        // read, oldest first: a rejoining client starts its chat from them.
        private void SendChatBacklog(int peerId, int? player)
        {
            if (session.World.GetExistingSystemManaged<C3ServerPlayerViewSystem>() is not { } views) return;
            int reader = player ?? roster.Players.Count;
            foreach (C3Chat line in views.Chat.Where(line => Reads(reader, line))
                         .TakeLast(C3ServerPlayerViewSystem.ChatBacklogLines))
                transport.SendOutOfBand(peerId, C3ChatCodec.Packet(line));
        }

        // The seat a restored line goes to now, from its writer's saved
        // countries, or null to drop it: the one seat that plays all of
        // them. A team line also needs every one of them in that seat alone,
        // a writer on nonzero teams only, and every seat it would reach to
        // play only the writer's saved teams: a seat that took another
        // team's country, a country hostile to all (team 0) or a share of
        // the writer's hears none of it.
        internal int? RestoredWriter(C3ControlSet saved, bool alliesOnly)
        {
            if (saved.IsEmpty) return null;
            int? writer = null;
            bool shared = false;
            for (int index = 0; index < roster.Players.Count; index++)
            {
                uint held = roster.Players[index].Controls.Mask & saved.Mask;
                if (held == 0) continue;
                if (held != saved.Mask) shared = true;
                else if (writer == null) writer = index;
                else return null;
            }
            if (writer is not int seat || !alliesOnly) return writer;
            HashSet<int> teams = TeamsOf(saved);
            if (shared || teams.Count == 0 || teams.Contains(0)) return null;
            for (int reader = 0; reader < roster.Players.Count; reader++)
                if (SharesTeam(seat, reader) && !teams.IsSupersetOf(TeamsOf(roster.Players[reader].Controls)))
                    return null;
            return seat;
        }

        // The map teams of the countries, team 0 (hostile to all) included.
        private HashSet<int> TeamsOf(C3ControlSet controls)
        {
            var teams = new HashSet<int>();
            foreach (WorldParticipant participant in session.Bootstrap.Blueprint.Participants)
                if (controls.Contains(participant.SlotId)) teams.Add(participant.Team);
            return teams;
        }

        // A chat reader: a roster seat by its index, or past the roster the
        // observers, which read the public lines.
        private bool Reads(int reader, in C3Chat line) =>
            reader < roster.Players.Count ? Hears(reader, line) : !line.AlliesOnly;

        // A seat whose countries lost keeps them in the roster, and with them
        // its team's chat; only a seat that joined to watch is apart.
        private bool Hears(int player, in C3Chat line) => line.Player == C3Chat.ServerSender || !Spectates(player) &&
            (!line.AlliesOnly || line.Player < roster.Players.Count && SharesTeam(line.Player, player));

        // The original matches nonzero map teams, including the sender.
        // Spectators have no country team.
        private bool SharesTeam(int one, int other)
        {
            foreach (WorldParticipant from in session.Bootstrap.Blueprint.Participants)
            {
                if (from.Team == 0 || !roster.Players[one].Controls.Contains(from.SlotId)) continue;
                foreach (WorldParticipant to in session.Bootstrap.Blueprint.Participants)
                {
                    if (to.Team == from.Team && roster.Players[other].Controls.Contains(to.SlotId)) return true;
                }
            }
            return false;
        }

        // A rejoin resumes the player's selection, groups, choices and plan queue.
        private static C3PlayerViewSample Resumed(C3RecordedPlayerView track)
        {
            C3PlayerViewSample sample = C3PlayerViewSample.Empty;
            sample.Fields = C3PlayerViewFields.Selection;
            sample.Selection = track.Selection.Select(id => id.Value).ToArray();
            sample.SetControlGroups(track.ControlGroups);
            if (track.FormationChoice is { } formation) sample.SetFormationChoice(formation);
            if (track.Market is { } market) sample.SetMarket(market);
            sample.SetPlans(track.Plans);
            return sample;
        }

        // The connection plays the host, which may shut the match down.
        public bool MayControlMatch(int peerId) =>
            playersByPeer.TryGetValue(peerId, out int player) && roster.MayControlMatch(player);

        // The connection may learn every side's state: the match has the
        // cheats rule, or it plays no country.
        public bool MaySeeAll(int peerId) =>
            playersByPeer.TryGetValue(peerId, out int player) &&
            (session.Rules.Cheats || roster.Players[player].Kind == C3PlayerKind.Spectator ||
             roster.Players[player].Controls.IsEmpty);

        // The connection plays a country still in the match: it may pause
        // and resume it. A spectator may not, unless it is alone (Alone).
        public bool MayPause(int peerId, out int player) =>
            playersByPeer.TryGetValue(peerId, out player) && (IsPlaying(player) || Alone);

        // The match's only person, its countries all bots': a spectator then
        // pauses and cheats as a player does, since it spoils no one's match.
        internal bool Alone => roster.Players.Count == 1;

        // Saving belongs to the host even when it controls no country, a
        // hosted room's controller included, and to the departed host back
        // in its seat, whose credential seated it as it would stop the
        // server (MayStopServer).
        public bool MaySaveMatch(int peerId) =>
            playersByPeer.TryGetValue(peerId, out int player) &&
            (roster.Players[player].IsHost || player == departedHost && !released[player]);

        public void SendToSavers(byte[] packet)
        {
            foreach (int peerId in new List<int>(playersByPeer.Keys))
                if (MaySaveMatch(peerId)) transport.SendOutOfBand(peerId, packet);
        }

        // Why the connection may not download the match's replay and save
        // from this server, or null when it may (C3MatchDownloads).
        public C3DownloadDenial? DownloadDenial(int peerId) => playersByPeer.ContainsKey(peerId)
            ? C3MatchDownloads.Denial(session.Rules.Downloads, MaySaveMatch(peerId), MatchDecided,
                transport.TryGetConnection(peerId, out Entity connection) && session.World
                    .GetExistingSystemManaged<C3ServerReplicationSystem>().WatchesAsSpectator(connection))
            : C3DownloadDenial.NotHost;

        public void Dispose()
        {
            transport.Unhandle(C3Packets.Join, OnJoin);
            transport.PeerDisconnected -= OnPeerDisconnected;
            transport.Unhandle(C3Packets.Surrender, OnSurrender);
            transport.Unhandle(C3Packets.MatchLoaded, OnMatchLoaded);
            transport.Unhandle(C3Packets.MatchLoading, OnMatchLoading);
            results.ResultsChanged -= OnResultsChanged;
            if (facts != null) facts.Reported -= SendFact;
        }

        private void OnJoin(int peerId, in C3Join message)
        {
            int player = FindPlayer(message.Credential);
            if (player < 0)
            {
                Reject(peerId, C3JoinRejectReason.UnknownCredential);
                return;
            }

            if (playersByPeer.TryGetValue(peerId, out int current))
            {
                if (current != player)
                {
                    Reject(peerId, C3JoinRejectReason.AlreadyJoined);
                }

                return;
            }

            if (!transport.TryGetConnection(peerId, out Entity connection))
            {
                return;
            }

            EntityManager entities = session.World.EntityManager;
            if (peers[player] is int previous)
            {
                // Reconnect: the credential re-binds its player and the old
                // connection plays nothing from now on.
                playersByPeer.Remove(previous);
                if (transport.TryGetConnection(previous, out Entity previousConnection))
                {
                    entities.RemoveComponent<C3ConnectionPlayer>(previousConnection);
                }

                transport.Disconnect(previous, C3MatchEndedCodec.Packet(new C3MatchEnded(ReplacedReason)));
            }

            peers[player] = peerId;
            rejoining[player] = joinedOnce[player];
            joinedOnce[player] = true;
            // A rejoin is a new client that loads again.
            loaded[player] = false;
            givenUp[player] = false;
            progress[player] = 0;
            lastProgress[player] = Clock();
            playersByPeer.Add(peerId, player);
            entities.AddComponentData(connection, ConnectionPlayer(player));
            entities.AddComponent<C3NetworkBootstrapSendState>(connection);
            C3RosterView view = RosterFor(player);
            var views = session.World.GetExistingSystemManaged<C3ServerPlayerViewSystem>();
            C3RecordedPlayerView? track = views != null && views.Tracks.TryGetValue(player, out var found) ? found : null;
            transport.SendOutOfBand(peerId, C3JoinAcceptedCodec.Packet(
                new C3JoinAccepted(player, view, track?.Camera, track == null ? null : C3PlayerViewCodec.Recorded(Resumed(track)))));
            // The backlog travels on the control lane before the results,
            // which tell the client its restored chat is complete
            // (C3MatchControlClient.RestoringChat).
            SendChatBacklog(peerId, player);
            transport.SendOutOfBand(peerId, ResultsPacket());
            if (watchers.Count > 0) transport.SendOutOfBand(peerId, WatchersPacket(player));
            if (roster.Players[player].Controls.IsEmpty) views?.SendTracksTo(peerId);
            BroadcastRoster(except: peerId);
            Joined?.Invoke(player);
        }

        internal bool HasConnectedSpectator
        {
            get
            {
                foreach ((int _, int player) in playersByPeer)
                    if (roster.Players[player].Controls.IsEmpty) return true;
                return false;
            }
        }

        internal void SendToSpectators(byte[] packet)
        {
            foreach ((int peerId, int player) in playersByPeer)
                if (roster.Players[player].Controls.IsEmpty) transport.SendOutOfBand(peerId, packet);
        }

        private void OnPeerDisconnected(int peerId)
        {
            if (playersByPeer.Remove(peerId, out int player))
            {
                peers[player] = null;
                // A loaded client that leaves has nothing left to wait for;
                // one that leaves while loading has crashed or quit.
                givenUp[player] |= loaded[player];
                loaded[player] = false;
                BroadcastRoster(except: null);
                // A drop during the start hold pauses nothing, even when it
                // ends the hold.
                bool held = waiting;
                GiveUp(player, "left the match server while loading");
                if (!held && multiplayer && IsPlaying(player)) Dropped?.Invoke(player);
            }
        }

        private void OnMatchLoading(int peerId, in C3MatchLoading message)
        {
            if (playersByPeer.TryGetValue(peerId, out int player)) NoteProgress(player, message.Progress);
        }

        private void OnMatchLoaded(int peerId, in C3MatchLoaded message)
        {
            if (!playersByPeer.TryGetValue(peerId, out int player) || loaded[player]) return;
            loaded[player] = true;
            rejoining[player] = false;
            absent[player] = 0;
            BroadcastRoster(except: null);
            Settled?.Invoke(player);
        }

        // A player out of the match keeps its primary slot for its resource
        // bar; a winner keeps playing.
        private C3ConnectionPlayer ConnectionPlayer(int player)
        {
            if (controlledSides.TryGetValue(player, out PlayerSlotId side))
                return new C3ConnectionPlayer { Controls = side.IsValid ? C3ControlSet.Of(side) : default, PrimarySlot = side.Value };
            C3ControlSet controls = roster.Players[player].Controls;
            bool finished = C3PlayerResults.AllLost(results.Results, controls);
            return new C3ConnectionPlayer
            {
                Controls = finished ? default : controls,
                FinishedControls = finished ? controls : default,
                PrimarySlot = controls.Primary.Value
            };
        }

        internal bool TryControlSide(int peerId, PlayerSlotId side)
        {
            if (!session.Rules.Cheats || !playersByPeer.TryGetValue(peerId, out int player) ||
                roster.Players[player].Kind == C3PlayerKind.Spectator && !Alone ||
                side.IsValid && !System.Linq.Enumerable.Any(roster.Countries, country => country.Slot == side) ||
                !transport.TryGetConnection(peerId, out Entity connection) ||
                !session.World.EntityManager.HasComponent<C3NetworkLiveReplication>(connection)) return false;
            EntityManager entities = session.World.EntityManager;
            if (entities.GetComponentData<C3ConnectionPlayer>(connection).Controls.Mask == (side.IsValid ? C3ControlSet.Bit(side.Value) : 0))
                return true;
            controlledSides[player] = side;
            entities.SetComponentData(connection, ConnectionPlayer(player));
            session.World.GetExistingSystemManaged<C3ServerReplicationSystem>().RefreshControl(peerId);
            return true;
        }

        internal PlayerSlotId ControlledSide(int peerId) =>
            playersByPeer.TryGetValue(peerId, out int player) && controlledSides.TryGetValue(player, out var side)
                ? side : default;

        internal void RulesChanged(C3MatchRules previous, C3MatchRules current)
        {
            bool restored = previous.Cheats && !current.Cheats && controlledSides.Count != 0;
            if (restored)
            {
                EntityManager entities = session.World.EntityManager;
                var replication = session.World.GetExistingSystemManaged<C3ServerReplicationSystem>();
                foreach ((int peer, int player) in playersByPeer)
                {
                    if (!controlledSides.Remove(player) || !transport.TryGetConnection(peer, out Entity connection)) continue;
                    entities.SetComponentData(connection, ConnectionPlayer(player));
                    replication.RefreshControl(peer);
                }
                controlledSides.Clear();
            }
            if (restored || previous.HideNames != current.HideNames || previous.SpectatorView != current.SpectatorView)
            {
                BroadcastRoster(except: null);
                SetWatchers(watchers);
            }
        }

        private byte[] ResultsPacket() =>
            C3MatchResultsCodec.Packet(new C3MatchResultsMessage(results.Results));

        private void OnResultsChanged()
        {
            EntityManager entities = session.World.EntityManager;
            foreach ((int peerId, int player) in playersByPeer)
            {
                if (transport.TryGetConnection(peerId, out Entity connection))
                {
                    entities.SetComponentData(connection, ConnectionPlayer(player));
                }
            }

            SendToJoined(ResultsPacket());
            // A finished player no longer counts down to surrender.
            BroadcastRoster(except: null);
        }

        // A player gives up its own country, never another.
        private void OnSurrender(int peerId, in C3Surrender message)
        {
            if (!playersByPeer.TryGetValue(peerId, out int player) ||
                !roster.Players[player].Controls.Primary.IsValid)
            {
                return;
            }

            Act(player, C3ActionKind.Surrender, C3ActionReason.None, Array.Empty<byte>());
            SurrenderSlots(player, C3ControlSet.Bit(roster.Players[player].Controls.Primary.Value));
        }

        // A leaver loses every country no other remaining player controls;
        // the original's leaver gives nothing to its teammates.
        private void Surrender(int player)
        {
            uint mask = 0;
            foreach (PlayerSlotId slot in roster.Players[player].Controls.Slots)
            {
                bool shared = false;
                for (int other = 0; other < roster.Players.Count; other++)
                    shared |= other != player && !released[other] && roster.Players[other].Controls.Contains(slot);
                if (!shared) mask |= C3ControlSet.Bit(slot.Value);
            }

            SurrenderSlots(player, mask);
        }

        private void SurrenderSlots(int player, uint slots)
        {
            if (slots == 0) return;
            EntityManager entities = session.World.EntityManager;
            using EntityQuery query = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3PlayerResourceLedger>(), ComponentType.ReadOnly<C3PlayerMatchState>());
            using NativeArray<Entity> ledgers = query.ToEntityArray(Allocator.Temp);
            foreach (Entity ledger in ledgers)
            {
                uint slot = entities.GetComponentData<C3PlayerResourceLedger>(ledger).PlayerSlot;
                if ((slots & C3ControlSet.Bit(slot)) == 0) continue;
                Debug.Log($"C3 player {player} surrenders slot {slot}.");
                entities.SetComponentEnabled<C3SurrenderRequest>(ledger, true);
            }
        }

        private int FindPlayer(C3JoinCredential credential)
        {
            for (int index = 0; index < roster.Players.Count; index++)
            {
                if (!released[index] && roster.Players[index].Credential == credential)
                {
                    return index;
                }
            }

            return -1;
        }

        private void BroadcastRoster(int? except)
        {
            // In-process delivery is synchronous. A callback may join another
            // player and broadcast a newer roster before this send returns.
            // Read the roster here (JoinAccepted can re-enter too), and stop
            // an older broadcast once a newer one has reached its recipients.
            uint broadcast = ++rosterBroadcast;
            foreach ((int peerId, int player) in new List<KeyValuePair<int, int>>(playersByPeer))
            {
                if (broadcast != rosterBroadcast) return;
                if (peerId != except)
                {
                    transport.SendOutOfBand(peerId, C3RosterChangedCodec.Packet(new C3RosterChanged(RosterFor(player))));
                }
            }

            byte[] observed = C3RosterChangedCodec.Packet(new C3RosterChanged(Roster));
            foreach (int peerId in new List<int>(observers))
            {
                if (broadcast != rosterBroadcast) return;
                transport.SendOutOfBand(peerId, observed);
            }
        }

        private void Reject(int peerId, C3JoinRejectReason reason) =>
            transport.Disconnect(peerId, C3JoinRejectedCodec.Packet(new C3JoinRejected(reason)));

        private static bool Contains(IReadOnlyList<WorldParticipant> participants, PlayerSlotId slot)
        {
            foreach (WorldParticipant participant in participants)
            {
                if (participant.SlotId == slot)
                {
                    return true;
                }
            }

            return false;
        }
    }

    // The two ends of a match or lobby connection compare multiplayer protocol
    // versions (C3NetworkProtocol.Version). A strict build refuses a mismatch;
    // the others play on with a warning. The transport checks the protocol
    // that the hello and the join name first, before anything else is read.
    public static class C3JoinCheck
    {
        public static bool Refuses(int protocol, int ownProtocol, bool strict) => strict && protocol != ownProtocol;
    }

    // The client end of the join handshake, one per client session. It joins
    // with the session's credential after ServerHello and owns the client's
    // view of the roster, the match results and the C3LocalPlayer singleton.
    // Once its countries all have a result, the local player commands
    // nothing and watches like a spectator, as the server treats it.
    public sealed class C3MatchPlayersClient : IDisposable
    {
        private readonly C3ClientSession session;
        private readonly C3NetworkTransportSystem transport;
        private readonly C3JoinCredential credential;
        internal C3JoinCredential Credential => credential;

        private C3MatchPlayersClient(
            C3ClientSession session,
            C3NetworkTransportSystem transport,
            C3JoinCredential credential)
        {
            if (!credential.IsValid)
            {
                throw new ArgumentException("A client joins with a credential.", nameof(credential));
            }

            this.session = session;
            this.transport = transport;
            this.credential = credential;
        }

        // Joins with credential, and follows the roster, from here.
        internal static C3MatchPlayersClient Start(C3ClientSession session, C3NetworkTransportSystem transport, C3JoinCredential credential)
        {
            var started = new C3MatchPlayersClient(session, transport, credential);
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
            transport.Handle(C3Packets.JoinAccepted, OnJoinAccepted);
            transport.Handle(C3Packets.JoinRejected, OnJoinRejected);
            transport.Handle(C3Packets.RosterChanged, OnRosterChanged);
            transport.Handle(C3Packets.Watchers, OnWatchers);
            transport.Handle(C3Packets.MatchResults, OnMatchResults);
        }

        // Every player's result is in: victory is decided.
        public bool MatchDecided => Results.Count > 0 && Results.All(entry => entry.Result != C3PlayerResult.Playing);

        // Every player's result.
        public IReadOnlyList<C3PlayerResultEntry> Results { get; private set; } =
            Array.Empty<C3PlayerResultEntry>();

        // The result of this client's own country: Playing for a spectator.
        public C3PlayerResult Result => Player is int player && Roster.Players[player].Controls.Primary.IsValid
            ? C3PlayerResults.Of(Results, Roster.Players[player].Controls.Primary)
            : C3PlayerResult.Playing;

        // Raised when the server sends results that differ from the last.
        public event Action? ResultsChanged;

        // The roster index of this client's player; null until the join is accepted.
        public int? Player { get; private set; }
        public bool IsJoined => Player.HasValue;

        // Only this player's last camera, returned privately on join or rejoin.
        public C3PlayerCamera? InitialCamera { get; private set; }
        internal C3PlayerViewSample? InitialView { get; private set; }

        // The slots this client commands, empty for a spectator or before the join.
        private C3ControlSet? controlOverride;
        internal PlayerSlotId? ControlledSide => controlOverride?.Primary;
        public C3ControlSet ControlledSlots => controlOverride ??
            (Player is int player ? Roster.Players[player].Controls : default);

        // Clears source-scoped results, fog reveal and side-control override
        // when the client switches to another server or replay source.
        internal void ResetForSourceSwitch()
        {
            controlOverride = null;
            Results = Array.Empty<C3PlayerResultEntry>();
            Watched = default;
            EntityManager entities = session.World.EntityManager;
            using (EntityQuery decided = entities.CreateEntityQuery(typeof(C3ClientMatchDecided)))
                entities.DestroyEntity(decided);
            using (EntityQuery revealed = entities.CreateEntityQuery(typeof(C3ClientFogRevealed)))
                entities.DestroyEntity(revealed);
            if (IsJoined) WriteLocalPlayer();
        }

        private static C3ControlSet ControlsFor(PlayerSlotId side) => C3ControlSet.FromMask(side.IsValid ? C3ControlSet.Bit(side.Value) : 0);

        internal void ControlSide(PlayerSlotId side) => SetControlOverride(ControlsFor(side));
        internal void RestoreRosterControls() => SetControlOverride(null);

        private void SetControlOverride(C3ControlSet? controls)
        {
            if (controlOverride == controls) return;
            controlOverride = controls;
            session.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().ChangeResourceOwner();
            using (var revealed = session.World.EntityManager.CreateEntityQuery(typeof(C3ClientFogRevealed)))
                session.World.EntityManager.DestroyEntity(revealed);
            Watched = default;
            WriteLocalPlayer();
            RosterChanged?.Invoke();
        }

        // The first controlled slot: the HUD's resource bar and colours.
        // Invalid for a spectator.
        public PlayerSlotId PrimarySlot => ControlledSlots.Primary;
        public bool IsSpectator => IsJoined && ControlledSlots.IsEmpty;

        // A spectator, or a player whose countries and teammates are all
        // out: it gets the spectator's view and HUD, and picks the side it
        // watches. Its seat stays a player's, so a host keeps the match's
        // controls. The server decides the view by diplomacy
        // (C3ServerReplicationSystem.WatchesAsSpectator); teams name it here.
        public bool WatchesAsSpectator => IsSpectator ||
            IsJoined && controlOverride == null && TeamOut() && !PlaysMissionAlone;

        // An offline mission: one person plays it, and its outcome is the
        // mission's own.
        public bool PlaysMissionAlone => Alone && session.Mission.State != null;

        private bool TeamOut()
        {
            C3ControlSet controls = ControlledSlots;
            if (session.Bootstrap is not { } bootstrap || !C3PlayerResults.AllLost(Results, controls)) return false;
            IReadOnlyList<WorldParticipant> participants = bootstrap.Blueprint.Participants;
            var teams = new HashSet<int>();
            foreach (WorldParticipant participant in participants)
                if (controls.Contains(participant.SlotId) && participant.Team != 0) teams.Add(participant.Team);
            foreach (C3PlayerResultEntry entry in Results)
            {
                if (entry.Result != C3PlayerResult.Playing) continue;
                foreach (WorldParticipant participant in participants)
                    if (participant.SlotId == entry.Slot && teams.Contains(participant.Team)) return false;
            }
            return true;
        }
        // The match's only person, its countries all bots' (C3MatchPlayersServer.MayPause).
        public bool Alone => IsJoined && Roster.Players.Count == 1;

        // Presentation only. The joined identity and its empty control set
        // stay unchanged when a spectator watches a country.
        public PlayerSlotId Watched { get; private set; }

        public bool Watch(PlayerSlotId slot)
        {
            if (!WatchesAsSpectator || slot.IsValid && !System.Linq.Enumerable.Any(Roster.Countries,
                    country => country.Slot == slot)) return false;
            Watched = slot;
            WriteLocalPlayer();
            session.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().WatchLocalResources();
            return true;
        }

        // Presentation only, the side and what the server sends unchanged:
        // null draws the fog as the map's rules give it, true draws the
        // player's own sight's fog even where the map is revealed, false
        // draws none (the editor's View > Fog and the original's Ctrl+F).
        public bool? FogShown { get; private set; }

        public void ShowFog(bool? shown)
        {
            FogShown = shown;
            WriteLocalPlayer();
        }

        // This client plays the host, whose speed requests the server
        // honours (C3MatchRoster.MayControlMatch).
        public bool MayControlMatch => Player is int player && Roster.Players[player].IsHost &&
            (Roster.Hosted || !IsSpectator || Roster.Players.All(other => other.Kind != C3PlayerKind.Human));
        public C3RosterView Roster { get; private set; } = C3RosterView.Empty;
        public C3JoinRejectReason? Rejection { get; private set; }

        // Raised when the join is accepted and whenever the roster changes.
        public event Action? RosterChanged;
        public event Action<C3JoinRejectReason>? JoinRejected;

        // Who watches the match's delayed broadcast (C3MatchWatchers).
        public IReadOnlyList<C3MatchWatcher> Watchers { get; private set; } = Array.Empty<C3MatchWatcher>();
        public event Action? WatchersChanged;

        // The seat is given up for good (Abandon); the server drops this
        // connection, ending the match for it.
        public void Leave()
        {
            session.Reporting?.Left(C3MatchLeft.Left);
            transport.SendOutOfBandToServer(C3MatchLeaveCodec.Packet(new C3MatchLeave(credential)));
        }

        public void Dispose()
        {
            transport.Unhandle(C3Packets.ServerHello, OnServerHello);
            transport.Unhandle(C3Packets.JoinAccepted, OnJoinAccepted);
            transport.Unhandle(C3Packets.JoinRejected, OnJoinRejected);
            transport.Unhandle(C3Packets.RosterChanged, OnRosterChanged);
            transport.Unhandle(C3Packets.Watchers, OnWatchers);
            transport.Unhandle(C3Packets.MatchResults, OnMatchResults);
        }

        private void OnServerHello(int peerId, in C3ServerHello message) =>
            transport.SendOutOfBandToServer(C3JoinCodec.Packet(new C3Join(credential, C3NetworkProtocol.Version, C3Build.Version)));

        private void OnJoinAccepted(int peerId, in C3JoinAccepted message)
        {
            if (session.State == WorldSessionState.Disposed)
            {
                return;
            }

            Player = message.Player;
            Roster = message.Roster;
            InitialCamera = message.Camera;
            if (message.View is { } view)
            {
                C3WireReader reader = new(view);
                InitialView = C3PlayerViewSample.Unmarshal(ref reader);
                reader.EnsureComplete();
            }
            else InitialView = null;
            WriteLocalPlayer();
            RosterChanged?.Invoke();
        }

        private void OnMatchResults(int peerId, in C3MatchResultsMessage message)
        {
            if (session.State == WorldSessionState.Disposed) return;
            session.Control.ChatRestored();
            if (System.Linq.Enumerable.SequenceEqual(Results, message.Players)) return;

            bool watched = WatchesAsSpectator;
            Results = message.Players;
            EntityManager entities = session.World.EntityManager;
            using (EntityQuery decided = entities.CreateEntityQuery(typeof(C3ClientMatchDecided)))
            {
                if (Results.Count > 0 && Results.All(entry => entry.Result != C3PlayerResult.Playing))
                {
                    if (decided.IsEmptyIgnoreFilter) entities.CreateSingleton<C3ClientMatchDecided>();
                }
                else entities.DestroyEntity(decided);
            }
            if (IsJoined)
            {
                WriteLocalPlayer();
                // The resource bar leaves the player's own country for the
                // side it watches, none while it watches everyone.
                if (WatchesAsSpectator != watched)
                    session.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().WatchLocalResources();
            }

            ResultsChanged?.Invoke();
        }

        // A recording the client plays in place it watches as a replay's
        // viewer does, controlling nothing (C3InPlaceReplay); Resume gives
        // back the side it controlled.
        internal void Spectate() => SetControlOverride(C3ControlSet.FromMask(0));

        internal void Resume(PlayerSlotId? controlled)
        {
            controlOverride = controlled is { } side ? ControlsFor(side) : null;
            session.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().ChangeResourceOwner();
            WriteLocalPlayer();
            RosterChanged?.Invoke();
        }

        private void WriteLocalPlayer()
        {
            C3ControlSet controls = ControlledSlots;
            if (controlOverride == null && C3PlayerResults.AllLost(Results, controls))
            {
                controls = default;
            }

            C3LocalPlayer local = new()
            {
                Controls = controls,
                Sight = ControlledSlots,
                PrimarySlot = PrimarySlot,
                IsSpectator = WatchesAsSpectator,
                ShowsFog = FogShown == true,
                HidesFog = FogShown == false
            };
            if (local.IsSpectator)
            {
                local.Sight = Watched.IsValid ? C3ControlSet.Of(Watched) : default;
                local.PrimarySlot = Watched;
            }
            EntityManager entities = session.World.EntityManager;
            using (EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadWrite<C3LocalPlayer>()))
            {
                if (query.IsEmptyIgnoreFilter)
                {
                    entities.CreateSingleton(local);
                }
                else
                {
                    query.SetSingleton(local);
                }
            }
        }


        private void OnJoinRejected(int peerId, in C3JoinRejected message)
        {
            Rejection = message.Reason;
            JoinRejected?.Invoke(message.Reason);
        }

        // A roster that only brings new round trips replaces the old one
        // without raising RosterChanged: the players overlay reads them as it
        // refreshes, and nothing else follows them.
        private void OnRosterChanged(int peerId, in C3RosterChanged message)
        {
            C3RosterView previous = Roster;
            Roster = message.Roster;
            if (!PingsOnly(previous, Roster)) RosterChanged?.Invoke();
        }

        private static bool PingsOnly(C3RosterView before, C3RosterView after) =>
            before.Hosted == after.Hosted && before.IdleBots == after.IdleBots &&
            before.Countries.SequenceEqual(after.Countries) && before.Players.SequenceEqual(after.Players);

        private void OnWatchers(int peerId, in C3MatchWatchers message)
        {
            Watchers = message.Watchers;
            WatchersChanged?.Invoke();
        }
    }
}
