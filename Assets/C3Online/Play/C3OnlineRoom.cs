// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Net;
using C3Runtime;
using C3UI.Localization;
using C3UI.Screens.Lobby;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // A joined game coordinator room with its warm peer-to-peer link to the
    // host. The lobby rides on the room
    // (C3CentralLobbyLink); the owner calls Update every frame. A player's
    // room, entered through online play (Through), goes on into its match.
    internal sealed class C3OnlineRoom : IC3Room, IC3RoomBlocks
    {
        // A player keeping its room (KeepJoined) waits about this long before
        // each try, doubled up to the maximum (C3Backoff).
        private static readonly TimeSpan KeepDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaximumKeepDelay = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan KeepTimeout = TimeSpan.FromSeconds(20);

        // How long a lobby waits for its room to come back after a drop,
        // as while the coordinator restarts.
        // The coordinator holds a dropped seat this long.
        public static readonly TimeSpan LobbyGrace = TimeSpan.FromMinutes(2);

        // The refusal of a join into the room this identity hosts.
        public const string OwnRoom = "own_room";
        private TimeSpan? keepGrace;

        private readonly CancellationTokenSource lifetime = new();
        private Func<CancellationToken, Task<C3CentralClient>>? keepPresence;
        // The text keeping's refusals are told in.
        private C3UiText? keepText;
        // Across drops: reset only once the player is back in the room.
        private readonly C3Backoff keepBackoff = new(KeepDelay, MaximumKeepDelay);
        private readonly CancellationTokenSource keepStopped = new();
        private bool keeping;
        // The online play a player's room was entered through.
        private C3CoordinatorPlay? play;
        // Where a resumed match's room members learn it runs.
        private C3MatchServerAnnouncement? announcement;
        // What the started room of this host lists while its match runs,
        // republished when who may watch changes. A hosted room's server
        // mirrors the match server's changes itself (C3HostedRoomServer).
        private (C3LobbySummary Summary, string Watch, C3LobbyHost Lobby, C3LobbyStart Start)? held;

        internal C3OnlineRoom(C3CentralRoom room, C3RoomPeers peers)
        {
            Room = room;
            Peers = peers;
            room.LobbyReceived += (from, packet) =>
            {
                if (from != room.Host) return;
                if (C3LobbyMatchServerMoved.TryRead(packet, out NetworkConnectEndpoint moved)) ServerMoved?.Invoke(moved);
                else if (C3LobbyMatchServerStopped.Is(packet)) ServerStopped?.Invoke();
            };
        }

        public C3CentralRoom Room { get; }
        public C3RoomPeers Peers { get; }

        public string Key => Room.Room;
        string? IC3Room.Key => Key;
        public Uri? Coordinator => play?.Presence?.Server;
        IC3MatchServerPeers? IC3Room.Peers => Peers;
        public bool HandsHost => true;
        public bool IsClosed => Room.IsClosed;

        public C3RoomRemoval Removal => Room.CloseCode switch
        {
            C3CentralProtocol.CloseKicked => C3RoomRemoval.Kicked,
            C3CentralProtocol.CloseReplaced => C3RoomRemoval.Replaced,
            _ => C3RoomRemoval.None
        };

        public bool HostAway => Room.Reconnecting && !Room.IsHost;
        public bool Hosted => Room.Controller.Length > 0;
        public IC3MatchReportTarget MatchReports => Room.MatchReports();
        IC3MatchReportTarget? IC3Room.MatchReports => MatchReports;

        // A player's room, entered through its session's online play.
        internal C3OnlineRoom Through(C3CoordinatorPlay entered)
        {
            play = entered;
            return this;
        }

        public event Action<string>? HandOverRefused
        {
            add => Room.HandOverRefused += value;
            remove => Room.HandOverRefused -= value;
        }

        public event Action? StatusChanged
        {
            add => Room.StatusChanged += value;
            remove => Room.StatusChanged -= value;
        }

        public event Action? JoinedRoom
        {
            add => Room.JoinedRoom += value;
            remove => Room.JoinedRoom -= value;
        }

        public event Action<string>? Closed
        {
            add => Room.Closed += value;
            remove => Room.Closed -= value;
        }

        public event Action<string, string>? SpectatorRequested
        {
            add => Room.SpectatorRequestReceived += value;
            remove => Room.SpectatorRequestReceived -= value;
        }

        public event Action<string>? SpectatorRequestCancelled
        {
            add => Room.SpectatorRequestCancelled += value;
            remove => Room.SpectatorRequestCancelled -= value;
        }

        public event Action? ServerStopped;
        public event Action<NetworkConnectEndpoint>? ServerMoved;

        public C3LobbyHost HostLobby(C3LobbyState state) =>
            C3CentralLobbyLink.HostLobby(state, C3NetworkProtocol.Version, Room, Peers);

        public C3LobbyClient JoinLobby(string name, string password, C3GameInstallation install,
            IReadOnlyList<C3BotType> offeredBots) =>
            C3CentralLobbyLink.JoinLobby(Room, name, password, C3NetworkProtocol.Version, install, offeredBots, Peers);

        public void KeepPassword(string password)
        {
            if (string.IsNullOrEmpty(Room.PasswordHash))
                Room.SetPasswordHash(C3CentralProtocol.HashRoomPassword(password));
        }

        public void Publish(C3LobbySummary summary, bool started) => Room.PublishSummary(summary, started);

        public void BindBlocks(C3LobbyRoomScreen screen, C3LobbyHost? host = null)
        {
            string boundHost = Room.Host;
            screen.BlockPlayer = player =>
            {
                if (play?.Presence is not { AccountAuthenticated: true, Blocks: not null } presence ||
                    !Room.Joined || IsClosed || Room.Started || Room.Reconnecting ||
                    Room.Member(Room.You) is not { connected: true, signallingOnly: false, server: false }) return null;

                // Hello names are unverified. A joiner can identify only the reserved player-host
                // seat. A dedicated server's controller also has IsHost, but can change independently.
                C3CentralMember? target;
                if (host != null)
                    target = Room.Members.FirstOrDefault(member => host.PlayerOf(member.member) == player.Id);
                else if (!Hosted && boundHost == Room.Host && player.IsHost && player.Id == C3LobbyState.HostPlayer)
                    target = Room.Member(boundHost);
                else return null;

                if (target is not { connected: true, server: false, signallingOnly: false } ||
                    target.member == Room.You) return null;
                string memberId = target.member;
                return () => _ = presence.BlockAsync(blocks => blocks.BlockAsync(Key, memberId), screen.AddChatNotice);
            };
        }

        public void InLobby() => play?.SetStatus("lobby");

        public void TakeForMatch(bool joiner, Action<NetworkConnectEndpoint> serverMoved, Action serverStopped)
        {
            if (joiner && play != null)
            {
                KeepJoined(play.WelcomedAsync, play.Text);
                ServerMoved += serverMoved;
                ServerStopped += () =>
                {
                    Debug.LogWarning("C3 online: the room host says the match server stopped.");
                    serverStopped();
                };
            }
            play?.SetStatus("game");
        }

        public void Started(C3LobbySummary summary, string address, ushort port, C3LobbyHost lobby, C3LobbyStart start,
            C3HostLaunch launch, CancellationToken lifetime)
        {
            Room.PublishSummary(summary, started: true, watchEndpoint: address);
            held = (summary, address, lobby, start);
            if (play?.Presence?.Server is { } coordinator)
                _ = LeaveRoomToServerAsync(launch, coordinator, lifetime, lobby);
        }

        public void Resumed(C3LobbySummary summary, string address, ushort port, C3LobbyStart start, C3HostLaunch launch,
            CancellationToken cancellationToken)
        {
            Room.PublishSummary(summary, started: true, watchEndpoint: address);
            announcement?.Dispose();
            announcement = new C3MatchServerAnnouncement(Room, address, port);
            if (play?.Presence?.Server is { } coordinator)
                _ = LeaveRoomToServerAsync(launch, coordinator, cancellationToken);
        }

        // An online host's started room: a server that plays on once its host
        // left takes it over (C3DetachedRoom), listed as the host listed it.
        // Optional: without a grant the match starts anyway.
        internal async Task LeaveRoomToServerAsync(C3HostLaunch launch, Uri coordinator,
            CancellationToken cancellationToken, C3LobbyHost? lobby = null)
        {
            if (Room.SummaryRequest.Length == 0) return;
            if (lobby != null)
                C3OnlineMatchReport.Try(() => launch.RoomMembers = C3MatchReportServer.Members(launch.LobbyStart, lobby, Room));
            C3ServerProcess server = launch.ServerProcess;
            void SendRoom(string grant) => server.SendRoom(coordinator.ToString(), Room.Room, Room.SummaryRequest,
                grant, Room.HostSecret, Room.CoordinatorToken, launch.RoomMembers, Room.PasswordHash);
            if (server.OutlivesParent) SendRoom(string.Empty);
            try
            {
                SendRoom(await Room.DelegateAsync(cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                string cause = Room.SafeFailureMessage(exception);
                Debug.LogWarning($"C3 online: could not get the match server's grant for {Room.Room}: {cause}");
            }
        }

        public void EndAnnouncement()
        {
            announcement?.Dispose();
            announcement = null;
        }

        public void TellServerStopped()
        {
            if (Room.IsHost) Room.SendLobby(null, C3LobbyMatchServerStopped.Packet());
        }

        public void DecideSpectator(string id, bool allow) => Room.DecideSpectatorRequest(id, allow);

        public void RepublishSpectators(C3SpectatorsRule mode, string? password, bool hasPassword,
            C3SpectatorDelayRule delay)
        {
            if (held is not { } listed) return;
            C3LobbySummary summary = listed.Summary;
            summary = new C3LobbySummary(summary.GameName, summary.HostName, summary.HostColor, summary.Players,
                summary.Seats, hasPassword, summary.Map,
                summary.Rules.WithSpectators(mode).WithSpectatorDelay(delay), summary.Roster);
            held = (summary, listed.Watch, listed.Lobby, listed.Start);
            Room.PublishSummary(summary, started: true, watchEndpoint: listed.Watch,
                passwordHash: password == null ? null : password.Length == 0 ? string.Empty : C3CentralProtocol.HashRoomPassword(password));
        }

        public void KickWatcher(C3MatchWatcher watcher)
        {
            if (held != null && watcher.Identity.Length > 0 && Room.MemberOfPeer(watcher.Identity) is { } member)
                Room.Kick(member.member, null, refusal =>
                {
                    if (refusal != null) Debug.LogWarning($"C3 online: the coordinator refused to kick watcher '{watcher.Name}': {refusal}.");
                });
        }

        public void KickSpectatorSeat(int player)
        {
            if (held is not { } listed) return;
            // The seat's lobby player is the one its credential was given to.
            C3JoinCredential credential = listed.Start.Roster.Players[player].Credential;
            int? seated = listed.Start.Credentials.Where(entry => entry.Value == credential)
                .Select(entry => (int?)entry.Key).FirstOrDefault();
            if (seated is { } lobbyPlayer &&
                Room.Members.FirstOrDefault(member => listed.Lobby.PlayerOf(member.member) == lobbyPlayer) is { } seat)
                Room.Kick(seat.member, null, refusal =>
                {
                    if (refusal != null) Debug.LogWarning($"C3 online: the coordinator refused to kick spectator seat {player}: {refusal}.");
                });
        }

        // Joins a room, or with create starts a new one (hosted when presence is
        // a room server, with its secret: C3CentralRoom.ConnectAsync), and
        // completes once the coordinator accepted: with the room, or a refusal
        // (its error code). peers: a match server's (C3RoomPeers.OfMatchServer)
        // or a player's own, over its session's signals; the room owns them.
        public static async Task<C3OnlineRoom> JoinAsync(C3CentralClient presence, string room, bool create,
            C3RoomPeers peers, CancellationToken cancellationToken, string secret = "", bool signallingOnly = false,
            string? initialSummary = null, bool spectator = false, string password = "", string passwordHash = "")
        {
            C3CentralRoom? joined = null;
            try
            {
                joined = await C3CentralRoom.ConnectAsync(
                    presence.Server, presence.CoordinatorToken, room, presence.Token, peers.Identity, create, cancellationToken, secret, presence.IsRoomServer, signallingOnly, initialSummary, spectator: spectator, password: password, passwordHash: passwordHash);
                peers.Attach(joined);
                (C3RoomRefusedException? refusal, string? closed) = await AnswerAsync(joined, cancellationToken);
                if (refusal != null) throw refusal;
                if (closed != null) throw new C3RoomRefusedException(closed);
                // One identity is one member: joining the room it hosts from
                // elsewhere takes the host's place, and the lobby would talk to itself.
                if (!create && !signallingOnly && !spectator && !presence.IsRoomServer && joined.IsHost)
                    throw new C3RoomRefusedException(OwnRoom);
                return new C3OnlineRoom(joined, peers);
            }
            catch (C3CoordinatorRequestException exception)
            {
                joined?.Dispose();
                peers.Dispose();
                throw new C3RoomRefusedException(exception.Code, exception.Message, exception);
            }
            catch
            {
                joined?.Dispose();
                peers.Dispose();
                throw;
            }
        }

        // Back in the room after its socket dropped (C3CentralRoom.Reconnect),
        // with a token from presence: a hosted room's server as the member it
        // was, a player as a member anew. Completes once the coordinator
        // accepted; throws C3RoomRefusedException when it refused
        // (no_room while the room is gone), and C3OnlineRoomDroppedException
        // when the new socket broke too.
        public async Task RejoinAsync(C3CentralClient presence, CancellationToken cancellationToken)
        {
            await Room.ReconnectAsync(presence.Server, presence.CoordinatorToken, presence.Token, Peers.Identity, cancellationToken);
            try
            {
                (C3RoomRefusedException? refusal, string? closed) = await AnswerAsync(Room, cancellationToken);
                if (refusal != null) throw refusal;
                if (closed != null) throw new C3OnlineRoomDroppedException(closed);
            }
            catch
            {
                // Unanswered: the room stays closed (IsClosed) for the next try, its seat kept.
                Room.DropSocket();
                throw;
            }
        }

        // The coordinator's answer to a join: nothing once joined, else its
        // error code or the socket's close reason.
        private static async Task<(C3RoomRefusedException? Refusal, string? Closed)> AnswerAsync(C3CentralRoom room,
            CancellationToken cancellationToken)
        {
            TaskCompletionSource<(C3RoomRefusedException?, string?)> answer = new();
            void Joined() => answer.TrySetResult((null, null));
            void Refused(string code, string message) => answer.TrySetResult((new C3RoomRefusedException(code, message), null));
            void Closed(string reason) => answer.TrySetResult((null, reason));
            room.JoinedRoom += Joined;
            room.ErrorReceived += Refused;
            room.Closed += Closed;
            try
            {
                using (cancellationToken.Register(() => answer.TrySetCanceled()))
                {
                    while (!answer.Task.IsCompleted)
                    {
                        room.Update();
                        await Task.Yield();
                    }
                }

                return await answer.Task;
            }
            finally
            {
                room.JoinedRoom -= Joined;
                room.ErrorReceived -= Refused;
                room.Closed -= Closed;
            }
        }

        // A player's room through its lobby and match: when the socket drops, or the
        // coordinator ends the room (a hosted room's server may create it again), the player joins it again with backoff, with a
        // token from presence, until StopKeeping (its match ended) or this
        // room is disposed. Being kicked or replaced, or a refusal other than
        // no_room, ends it too (KeepFailed; kicked or replaced, with the
        // player's text). The match itself never needs the room: it keeps
        // the player reachable for signals.
        // grace: how long after a drop, unbounded when null (a match).
        public void KeepJoined(Func<CancellationToken, Task<C3CentralClient>> presence, C3UiText text, TimeSpan? grace = null)
        {
            keepGrace = grace;
            if (keepPresence != null) return;
            keepPresence = presence;
            keepText = text;
            Room.Kept = true;
            Room.Closed += reason =>
            {
                if (keeping || keepStopped.IsCancellationRequested) return;
                if (Room.CloseCode == C3CentralProtocol.CloseKicked)
                    GiveUp(text.Key("internet.kicked", "You were kicked from the room"));
                else if (Room.CloseCode == C3CentralProtocol.CloseReplaced)
                    GiveUp(text.Key("ui.rejoin.refused.replaced", "Another connection of yours took your place."));
                // A lobby's room that is gone stays gone; a match's hosted room may come back.
                else if (keepGrace != null && Room.CloseCode == C3CentralProtocol.CloseRoomEnded)
                    Stop("the room ended");
                else _ = KeepAsync();
            };
        }

        // The match is over: a hosted room that lists itself open again must
        // not pull the player into its next lobby.
        public void StopKeeping(string why)
        {
            if (keepPresence != null && !keepStopped.IsCancellationRequested) Stop(why);
        }

        // Keeping gave up while the room is gone: the lobby on it ends.
        public event Action<string>? KeepFailed;

        private void GiveUp(string why)
        {
            Stop(why);
            KeepFailed?.Invoke(why);
        }

        private void Stop(string why)
        {
            keepStopped.Cancel();
            Debug.Log($"C3 online: no longer keeps room {Room.Room}: {why}.");
        }

        private async Task KeepAsync()
        {
            keeping = true;
            using CancellationTokenSource keep =
                CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, keepStopped.Token);
            // Checked between tries: a timer would cancel the backoff's Awaitable off the main thread.
            var dropped = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while (true)
                {
                    if (dropped.Elapsed >= keepGrace)
                    {
                        GiveUp("it did not come back in time");
                        return;
                    }
                    await keepBackoff.WaitAsync(keep.Token);
                    using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(keep.Token);
                    attempt.CancelAfter(KeepTimeout);
                    try
                    {
                        await RejoinAsync(await keepPresence!(attempt.Token), attempt.Token);
                        keepBackoff.Reset();
                        Debug.Log($"C3 online: back in room {Room.Room}.");
                        return;
                    }
                    catch (OperationCanceledException) when (keep.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (C3RoomRefusedException refused) when (refused.Code != "no_room")
                    {
                        GiveUp(Refusal(refused.Code, refused.Message));
                        return;
                    }
                    catch (Exception exception)
                    {
                        string why = exception is C3RoomRefusedException ? Refusal("no_room", exception.Message) : exception.Message;
                        Debug.Log($"C3 online: room {Room.Room} is not back ({why}); next try in about {keepBackoff.Next.TotalSeconds:0}s.");
                        if (exception is C3CoordinatorUnavailableException { RetryAfter: { } later })
                            await Task.Delay(later, keep.Token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                keeping = false;
            }
        }

        // What a coordinator refusal of this player's join means.
        private string Refusal(string code, string message) => code switch
        {
            "no_room" => "the room is gone for now; its server may create it again",
            "player_room_limit" => C3RoomText.PlayerRoomLimit(keepText!),
            "auth_required" => "the coordinator needs this player to sign in again",
            _ => message
        };

        public void Update()
        {
            Room.Update();
            Peers.Update();
        }

        public void Dispose()
        {
            EndAnnouncement();
            lifetime.Cancel();
            keepStopped.Cancel();
            Peers.Dispose();
            Room.Dispose();
        }
    }

    // A rejoin's socket broke before the coordinator answered: worth another try.
    internal sealed class C3OnlineRoomDroppedException : Exception
    {
        public C3OnlineRoomDroppedException(string reason)
            : base(reason)
        {
        }
    }
}
