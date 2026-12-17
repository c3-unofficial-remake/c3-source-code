// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3UI.Localization;
using C3Runtime;
using C3World;
using C3Net;
using Debug = UnityEngine.Debug;

namespace C3Presentation
{
    // How long a rejoin waits (C3ProcessOptions.RejoinTimes). Tests shorten them.
    internal sealed class C3RejoinTimes
    {
        public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);
        // Abandoned, the seat is given up once the server answers, tried this
        // long since Abandon; then nothing more is sent.
        public TimeSpan GiveUpWithin { get; set; } = TimeSpan.FromSeconds(30);
        // Tried this long without an answer, since the start or the last
        // status, the server counts as stopped; a later answer takes that
        // back. Only time with a connection under way counts: going online
        // or entering the room never reaches the server.
        public TimeSpan StoppedAfter { get; set; } = TimeSpan.FromSeconds(30);
    }

    // The way back into the remembered match, from the main menu or the
    // paper over a match whose connection dropped:
    // a pre-join connection to its server, through its room where it has one
    // (the network that reaches it, IC3RoomConnector), that shows the match's status, becomes the match connection on
    // Rejoin, or gives the seat up on Abandon. A match the server says is
    // over and a seat that is gone forget the match. A server that does not
    // answer, and a room that is gone (a hosted room's server may open it
    // again), are tried again while the match is fresh.
    // A coordinator that refuses this player (kicked, replaced, a full room,
    // another build, its login) is not asked again until Rejoin retries, and
    // the status says why; a match that ended says so too. A server that
    // has not answered for a while, or whose host says it stopped, is a
    // stopped one: nothing is left to rejoin and the player may only leave,
    // until its host says where it resumed (MoveTo). On the LAN a resumed
    // server answers where the stopped one did. Abandon forgets the match at
    // once and gives the seat up as soon as the server answers, tried for
    // GiveUpWithin, then dropped. The owner calls Update every frame.
    internal sealed class C3Rejoin : IDisposable
    {
        private TimeSpan RetryDelay => process.RejoinTimes.RetryDelay;
        private TimeSpan GiveUpWithin => process.RejoinTimes.GiveUpWithin;
        private TimeSpan StoppedAfter => process.RejoinTimes.StoppedAfter;

        // The networks whose rooms a remembered match may be in.
        private readonly IC3RoomConnector[] networks;
        private readonly CancellationTokenSource lifetime = new();
        private IC3Room? room;
        private bool entering;
        private C3PreJoinClient? connection;
        private long retryAt;
        private string? failure;
        // Why the coordinator refused this player, shown in Text; null otherwise.
        private string? refused;
        // Set from inside the room's update; handled after it.
        private string? roomClosed;
        private C3RoomRemoval roomRemoval;
        private bool hostSaidStopped;
        // The host said the server stopped; nothing is tried until it says
        // where the match resumed.
        private bool hostStopped;
        // Where the room's host said the match resumed, read in the room's
        // update and applied after it.
        private NetworkConnectEndpoint? movedTo;
        // Seconds a connection has tried the server since its last answer.
        private double unanswered;
        private long updatedAt = Stopwatch.GetTimestamp();
        // The server answered this rejoin once.
        private bool reached;
        // When an abandoned rejoin stops trying to give the seat up; 0 before Abandon.
        private long giveUpBy;

        private readonly C3Process process;
        // The session's, which the match it rejoins signals through.
        private readonly C3PeerSignals signals;
        private readonly C3UiText text;

        // networks: the session's, for a match's room.
        public C3Rejoin(C3Process process, C3UiText text, C3PeerSignals signals, C3RememberedMatch match,
            params IC3RoomConnector[] networks)
        {
            this.process = process;
            this.text = text;
            this.signals = signals;
            Match = match;
            this.networks = networks;
        }

        public C3RememberedMatch Match { get; private set; }

        // The seat waits for this player, or another connection plays it.
        public bool CanRejoin => connection is { CanPromote: true, Status: { Seat: C3MatchSeat.Free or C3MatchSeat.Taken } };

        // The server answers that this player hosted it and left it playing
        // on: Stop server ends the match for everyone (StopServer).
        public bool CanStopServer => connection is { CanPromote: true, Status: { MayStopServer: true } };

        // The match ending forgets it, as any end does (Gone).
        public void StopServer()
        {
            if (CanStopServer) connection!.StopServer();
        }

        // The coordinator refused this player: Rejoin tries again (RetryNow).
        public bool CanRetry => refused != null && connection == null;

        public void RetryNow()
        {
            if (!CanRetry) return;
            refused = null;
            retryAt = 0;
            Changed?.Invoke();
        }

        // Why the match cannot be reached now: the coordinator's refusal, or
        // the last try's failure; null while it answers or is being reached.
        public string? Reason => refused ?? (Stopped ? StoppedText : failure);

        // The match server has not answered for StoppedAfter of trying, or
        // its host said it stopped: Rejoin is not offered. It may only be
        // this player's network.
        public bool Stopped { get; private set; }

        // Stopped after it answered this rejoin, or as its host said: the
        // server, not the way to it, is gone, so Abandon forgets the match.
        public bool CanLeave => Stopped && (reached || hostStopped);

        // Abandon was asked: the match is forgotten and only the seat's give-up
        // is left to send.
        public bool Abandoned => giveUpBy != 0;

        // Nothing is open or tried any more: the rejoin was spent or disposed.
        internal bool Over => lifetime.IsCancellationRequested;

        // A connection or room is open, or the room is being entered.
        internal bool Holds => connection != null || room != null || entering;

        // The match line of the menu's rejoin paper: where it runs, its map,
        // its sides, then its time or why there is none yet.
        public string Text
        {
            get
            {
                var parts = new List<string>
                {
                    Match.IsOnline ? text.Key("ui.rejoin.online", "Online") : text.Key("ui.rejoin.lan", "LAN"),
                    Match.Setup is { } setup
                        ? text.Key("ui.rejoin.random_map", "Random map") + " · " + Sides(setup)
                        : text.Key("ui.rejoin.saved_game", "Saved game")
                };
                if (connection?.Status is not { } status)
                {
                    parts.Add(refused ?? (Stopped ? StoppedText : failure != null
                        ? text.Key("ui.rejoin.unreachable", "The match does not answer. Trying again...")
                        : text.Key("ui.rejoin.connecting", "Reaching the match...")));
                    return string.Join(" · ", parts);
                }

                if (status.MayStopServer)
                {
                    parts.Add(text.Key("ui.rejoin.own_server", "Your server is still running. Players in the match: %count%.")
                        .Replace("%count%", status.Connected.ToString(System.Globalization.CultureInfo.CurrentCulture)));
                }

                if (status.WaitingForPlayers)
                {
                    parts.Add(text.Key("ui.rejoin.loading", "The players are loading the match."));
                }
                else
                {
                    uint seconds = status.GameSeconds;
                    parts.Add(seconds >= 3600
                        ? FormattableString.Invariant($"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}")
                        : FormattableString.Invariant($"{seconds / 60}:{seconds % 60:00}"));
                    if (status.Paused) parts.Add(text.Key("ui.rejoin.paused", "Paused."));
                }

                if (status.Seat == C3MatchSeat.Taken)
                    parts.Add(text.Key("ui.rejoin.taken", "Another connection plays your seat."));
                return string.Join(" · ", parts);
            }
        }

        // "2 vs 2": the countries of each team; a country without one is a
        // side of its own.
        private string Sides(C3MatchSetup setup)
        {
            var sizes = new List<int>();
            var sides = new Dictionary<int, int>();
            foreach (C3MatchCountry country in setup.Countries)
            {
                if (country.Team != 0 && sides.TryGetValue(country.Team, out int side))
                {
                    sizes[side]++;
                    continue;
                }

                if (country.Team != 0) sides.Add(country.Team, sizes.Count);
                sizes.Add(1);
            }

            return string.Join($" {text.Key("ui.rejoin.versus", "vs")} ", sizes);
        }

        // The status or Text changed.
        public event Action? Changed;

        // The match is over for this player; the remembered match is forgotten.
        // With why to keep showing (it ended), or null to show nothing.
        public event Action<string?>? Gone;

        public void Update()
        {
            if (Over) return;
            if (Abandoned && Stopwatch.GetTimestamp() >= giveUpBy)
            {
                Forget($"the match server did not answer within {GiveUpWithin.TotalSeconds:0}s");
                return;
            }

            // Tries end with the entry's freshness, as the menu offers it; a
            // server that answers shows the match runs, and keeps it.
            if (connection?.Status == null && !Match.IsFresh(DateTimeOffset.UtcNow))
            {
                Forget("it is no longer fresh");
                return;
            }

            room?.Update();
            if (hostSaidStopped)
            {
                hostSaidStopped = false;
                ServerStopped();
            }

            if (movedTo is { } moved)
            {
                movedTo = null;
                MoveTo(moved);
            }

            if (roomClosed is { } closed)
            {
                // Entered again with the next try; a connection already made
                // needs it no more.
                roomClosed = null;
                room?.Dispose();
                room = null;
                if (Refusal(roomRemoval) is { } why) Refuse(why);
                else if (connection == null) Retry(closed);
            }

            connection?.Update();
            // Its answer may have ended this rejoin (Forget): nothing opens again.
            if (Over) return;
            long now = Stopwatch.GetTimestamp();
            if (connection is { Status: null }) unanswered += (double)(now - updatedAt) / Stopwatch.Frequency;
            updatedAt = now;
            if (connection == null && !entering && !hostStopped && now >= retryAt) Open();
            bool stopped = hostStopped ||
                refused == null && connection?.Status == null && unanswered >= StoppedAfter.TotalSeconds;
            if (stopped == Stopped) return;
            Stopped = stopped;
            if (stopped) Debug.Log($"C3 rejoin: the match server has not answered for {StoppedAfter.TotalSeconds:0}s; it counts as stopped.");
            Changed?.Invoke();
        }

        // The seat goes for good. The match is forgotten now, whatever the
        // server's state; the leave goes once the server answers, and its
        // answer that the seat is gone ends the rejoin. A server that stopped
        // after answering has no seat left to give, nor has a coordinator
        // that refuses this player a way to it.
        public void Abandon()
        {
            if (Over || Abandoned) return;
            Debug.Log("C3 rejoin: forgetting the remembered match: this player abandoned it.");
            C3RememberedMatch.Forget(process.Profile);
            giveUpBy = Stopwatch.GetTimestamp() + (long)(GiveUpWithin.TotalSeconds * Stopwatch.Frequency);
            if (CanLeave) Forget("the stopped match server has no seat left to give");
            else if (refused != null) Forget(refused);
            else if (CanRejoin) connection!.Leave();
            else Debug.Log($"C3 rejoin: gives the seat up once the match server answers, within {GiveUpWithin.TotalSeconds:0}s.");
        }

        // The host said the match server stopped: nothing is left to rejoin
        // until the host resumes it (MoveTo). The match stays remembered.
        public void ServerStopped()
        {
            if (hostStopped) return;
            Debug.Log("C3 rejoin: its host says the match server stopped.");
            hostStopped = true;
            DropConnection();
            Stopped = true;
            Changed?.Invoke();
        }

        // The host resumed the match on another server (an online one's new
        // peer identity): the rejoin reaches that one from now on, and the
        // remembered match points there. An abandoned match stays forgotten.
        public void MoveTo(NetworkConnectEndpoint server)
        {
            if (Over || Abandoned || !hostStopped && server.Equals(Match.Server)) return;
            Debug.Log("C3 rejoin: the match resumed on another server.");
            Match = Match.At(server);
            Match.Save(process.Profile);
            hostStopped = false;
            DropConnection();
            Stopped = false;
            unanswered = 0;
            failure = null;
            retryAt = 0;
            Changed?.Invoke();
        }

        private void DropConnection()
        {
            if (connection == null) return;
            connection.Changed -= OnChanged;
            connection.Dispose();
            connection = null;
        }

        // The launch takes the connection, and the room where it has one,
        // which carries the connection's ICE signals; this rejoin is spent.
        public (C3PreJoinClient Connection, IC3Room? Room) Take()
        {
            if (!CanRejoin) throw new InvalidOperationException("The match cannot be rejoined now.");
            C3PreJoinClient taken = connection!;
            taken.Changed -= OnChanged;
            connection = null;
            IC3Room? takenRoom = room;
            room = null;
            Dispose();
            return (taken, takenRoom);
        }

        public void Dispose()
        {
            lifetime.Cancel();
            if (connection != null) connection.Changed -= OnChanged;
            connection?.Dispose();
            connection = null;
            room?.Dispose();
            room = null;
        }

        private void Open()
        {
            // A match with a room is reached through it.
            if (Match.IsOnline && room == null)
            {
                if (networks.FirstOrDefault(network => network.Reaches(Match)) is { } reaching)
                    _ = EnterRoomAsync(reaching);
                else Forget("this build plays no online matches");
                return;
            }

            try
            {
                connection = new C3PreJoinClient(Match.Server, Match.Credential, signals);
                connection.Changed += OnChanged;
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                Retry(exception.Message);
            }
        }

        private async Task EnterRoomAsync(IC3RoomConnector network)
        {
            entering = true;
            try
            {
                (IC3Room? joined, string? gone, bool ended) =
                    await network.EnterMatchRoomAsync(Match, signals, lifetime.Token);
                if (lifetime.IsCancellationRequested)
                {
                    joined?.Dispose();
                    return;
                }

                if (joined == null)
                {
                    if (ended) Forget(gone!, Ended);
                    else Forget(gone!);
                    return;
                }

                room = joined;
                // The host's word that its match server stopped, while its
                // room still stands.
                joined.ServerStopped += () => hostSaidStopped = true;
                joined.ServerMoved += moved => movedTo = moved;
                joined.Closed += reason =>
                {
                    roomClosed = reason;
                    roomRemoval = joined.Removal;
                };
                Open();
            }
            catch (C3RoomRefusedException refusal)
            {
                Debug.Log($"C3 online: the coordinator refused the rejoin ({refusal.Code}): {refusal.Message}");
                if (Refusal(refusal.Code) is { } why) Refuse(why);
                else Retry(C3RoomText.Refusal(text, refusal.Code));
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (InvalidOperationException offline)
            {
                // The player cannot go online now.
                Retry(offline.Message);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                Retry(exception.Message);
            }
            finally
            {
                entering = false;
            }
        }

        private void OnChanged()
        {
            C3PreJoinClient current = connection!;
            if (current.MatchOver)
            {
                Forget(current.Failure ?? "it is over", Ended);
                return;
            }

            if (current.Status is { Seat: C3MatchSeat.Gone })
            {
                Forget("its seat is gone");
                return;
            }

            if (current.Failure is { } reason)
            {
                current.Changed -= OnChanged;
                current.Dispose();
                connection = null;
                Retry(reason);
                return;
            }

            failure = null;
            if (current.Status != null)
            {
                unanswered = 0;
                reached = true;
            }
            // Each status until the seat is gone: a leave sent before an
            // earlier connection failed went with it.
            if (Abandoned && CanRejoin) current.Leave();
            Changed?.Invoke();
        }

        private void Retry(string reason)
        {
            if (failure == null) Debug.Log($"C3 rejoin: the match does not answer ({reason}); trying again.");
            failure = reason;
            retryAt = Stopwatch.GetTimestamp() + (long)(RetryDelay.TotalSeconds * Stopwatch.Frequency);
            Changed?.Invoke();
        }

        private void Refuse(string why)
        {
            Debug.Log($"C3 rejoin: the coordinator refused this player: {why}");
            if (Abandoned)
            {
                Forget(why);
                return;
            }

            refused = why;
            retryAt = long.MaxValue;
            Changed?.Invoke();
        }

        // Abandoned, the match was forgotten already: a match remembered since
        // is another's.
        private void Forget(string why, string? shown = null)
        {
            if (Abandoned)
            {
                Debug.Log($"C3 rejoin: the abandon ends: {why}.");
            }
            else
            {
                Debug.Log($"C3 rejoin: forgetting the remembered match: {why}.");
                C3RememberedMatch.Forget(process.Profile);
            }

            Dispose();
            Gone?.Invoke(shown);
        }

        private string Ended => text.Key("ui.rejoin.ended", "The match has ended.");

        private string StoppedText =>
            text.Key("ui.match.server_stopped", "The match server stopped unexpectedly.");

        // What a coordinator refusal (its error code, or a room's close code)
        // tells this player; null for a refusal that may pass, tried again.
        private string? Refusal(string code) => code switch
        {
            "no_room" or "unavailable" => null,
            // Retrying would sign in no better: the player signs in first.
            "auth_required" => text.Key("ui.rejoin.refused.sign_in",
                "Sign in to the online service in Multiplayer, then rejoin."),
            _ => C3RoomText.Refusal(text, code)
        };

        private string? Refusal(C3RoomRemoval removal) => removal switch
        {
            C3RoomRemoval.Kicked => text.Key("ui.rejoin.refused.kicked", "You were kicked from the room."),
            C3RoomRemoval.Replaced => Replaced,
            _ => null
        };

        private string Replaced =>
            text.Key("ui.rejoin.refused.replaced", "Another connection of yours took your place.");
    }
}
