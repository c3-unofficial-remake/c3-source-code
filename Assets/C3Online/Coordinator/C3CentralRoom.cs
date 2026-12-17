// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using C3Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace C3Lobby
{
    // A member's socket to one room on the game coordinator: membership, the
    // host, the ICE servers for this member, and the relays (lobby packets
    // and ICE signals in binary frames, room chat). The lobby logic stays in
    // C3LobbyHost and C3LobbyClient; the room only forwards. The owner calls
    // Update every frame; events are raised from it.
    public sealed class C3CentralRoom : IDisposable
    {
        private C3CentralSocket socket;

        // Oldest first: the server promotes the first when the host leaves.
        private readonly List<C3CentralMember> members = new();
        private bool closed;
        private bool handingOver;

        // Private host proof retained across socket replacement and room recreation.
        private readonly string secret;
        private Uri server = null!;
        private string coordinatorToken = string.Empty;
        // Its sockets' C3CentralSocket.PingInterval; null: the game's own.
        private TimeSpan? pingInterval;
        private string credential = string.Empty;
        private bool roomServer;
        private bool signallingOnly;
        private bool spectator;
        private bool ownedRoom;
        private string passwordHash = string.Empty;
        public bool Started { get; private set; }
        internal string HostSecret => secret;
        internal string PasswordHash => passwordHash;
        internal void SetPasswordHash(string hash) => passwordHash = hash ?? string.Empty;
        internal C3MatchReportDestination MatchReports() => new(server, coordinatorToken, credential, Room);
        internal string CoordinatorToken => coordinatorToken;

        internal string SafeFailureMessage(Exception exception) =>
            C3CoordinatorApi.SafeFailureMessage(exception, coordinatorToken, credential, secret);
        private Task<string>? delegation;

        // A failed grant is not kept: the next call asks again.
        internal Task<string> DelegateAsync(CancellationToken cancellationToken)
        {
            if (delegation is not { IsFaulted: false, IsCanceled: false })
                delegation = DelegateCoreAsync(cancellationToken);
            return delegation;
        }

        private async Task<string> DelegateCoreAsync(CancellationToken cancellationToken)
        {
            JObject response = await C3CoordinatorApi.CallAsync(
                server,
                coordinatorToken,
                "hosting/grant",
                HttpMethod.Post,
                new JObject { ["room"] = Room, ["secret"] = secret },
                credential,
                cancellationToken
            );
            return C3CoordinatorApi.Text(response, "token");
        }

        private int nextRequest = 2;
        private readonly Dictionary<int, (long Sent, Action<string?> Completed)> kicks = new();
        // Commands the coordinator could not take while it restarts (error
        // code unavailable), sent again once RetryAt passes.
        private readonly Dictionary<int, string> sentCommands = new();
        private readonly List<string> retries = new();
        private readonly HashSet<int> resent = new();
        private long retryAt;

        internal TimeSpan KickTimeout { get; set; } = TimeSpan.FromSeconds(10);

        // The id HandOver's request carries; the coordinator echoes it in a refusal.
        private const int HandOverRequest = 1;

        private C3CentralRoom(string room, C3CentralSocket socket, string secret)
        {
            this.secret = secret;
            Room = room;
            this.socket = socket;
        }

        public string Room { get; }

        // Set once joined: this member's id and the host's.
        public string You { get; private set; } = string.Empty;
        public string Host { get; private set; } = string.Empty;
        public bool Joined => You.Length != 0;
        public bool IsHost => Joined && You == Host;

        // A hosted room's controller: the player whose lobby and match
        // requests its room server takes. Empty in a player-hosted room, and
        // in a hosted room no player is in.
        public string Controller { get; private set; } = string.Empty;
        public IReadOnlyList<C3CentralMember> Members => members;

        // A newly created room is waiting until its host has a relay connection.
        public bool Reconnecting { get; private set; }

        // From joined: STUN, and TURN with credentials when the coordinator has them.
        public IReadOnlyList<C3CentralIceServer> IceServers { get; private set; } =
            Array.Empty<C3CentralIceServer>();

        // Also after a Rejoin: the members may have changed meanwhile.
        public event Action? JoinedRoom;
        public event Action? MembersChanged;

        // The host changed: the old host left an open lobby and the
        // coordinator promoted its oldest member (Members no longer has it),
        // or the old host handed the room over (HandOver) and stays in it.
        public event Action<string>? HostChanged;

        // The coordinator refused HandOver: its error code.
        public event Action<string>? HandOverRefused;
        public event Action? Kicked;
        public event Action? ControllerChanged;

        // Reconnecting changed; also on a join into a waiting room.
        public event Action? StatusChanged;
        public event Action<string, byte[]>? LobbyReceived;
        public event Action<string, byte[]>? SignalReceived;
        public event Action<C3CentralEvent>? ChatReceived;
        public event Action<string, string>? SpectatorRequestReceived;
        public event Action<string>? SpectatorRequestCancelled;
        public event Action<string, string>? ErrorReceived;

        // The socket is gone (left, the room ended, or a failure); raised once
        // per socket (Rejoin).
        public event Action<string>? Closed;

        // coordinatorToken: C3CentralClient.CoordinatorToken. token:
        // C3CentralClient.Token. p2p: this process's GameNetworkingSockets
        // identity (C3RoomPeers). create: start the room (a name from
        // C3CentralProtocol.NewRoomName) when nobody is in it; without it an
        // empty room is refused (no_room). A room server's token always
        // creates, with its secret (32 hex digits of its own), and the room it
        // creates is hosted.
        public static async Task<C3CentralRoom> ConnectAsync(
            Uri server,
            string coordinatorToken,
            string room,
            string token,
            string p2p,
            bool create,
            CancellationToken cancellationToken,
            string secret = "",
            bool roomServer = false,
            bool signallingOnly = false,
            string? initialSummary = null,
            TimeSpan? pingInterval = null,
            bool spectator = false,
            string password = "",
            string passwordHash = ""
        )
        {
            if (secret.Length == 0)
                secret = Guid.NewGuid().ToString("N");
            if (create)
                await CreateAsync(
                    server,
                    coordinatorToken,
                    room,
                    token,
                    secret,
                    roomServer,
                    initialSummary,
                    passwordHash,
                    cancellationToken
                );
            C3CentralSocket socket = await OpenAsync(server, coordinatorToken, room, cancellationToken, pingInterval);
            var joining = new C3CentralRoom(room, socket, secret)
            {
                server = server,
                coordinatorToken = coordinatorToken,
                pingInterval = pingInterval,
                credential = token,
                roomServer = roomServer,
                signallingOnly = signallingOnly || spectator,
                spectator = spectator,
                ownedRoom = create,
                passwordHash = passwordHash ?? string.Empty,
                SummaryRequest = initialSummary ?? string.Empty,
            };
            socket.Send(joining.Join(token, p2p, password).ToString());
            return joining;
        }

        // Mono's socket hides a refused upgrade's status: the same URL over
        // HTTP says whether the build gate refused it.
        private static async Task<C3CentralSocket> OpenAsync(
            Uri server,
            string coordinatorToken,
            string room,
            CancellationToken cancellationToken,
            TimeSpan? pingInterval
        )
        {
            try
            {
                return await C3CentralSocket.ConnectAsync(
                    C3CentralProtocol.RoomUri(server, room),
                    coordinatorToken,
                    cancellationToken,
                    pingInterval
                );
            }
            catch (System.Net.WebSockets.WebSocketException exception)
            {
                try
                {
                    await C3CoordinatorApi.CallAsync(
                        server,
                        coordinatorToken,
                        "rooms/" + Uri.EscapeDataString(room) + "/socket",
                        HttpMethod.Get,
                        null,
                        null,
                        cancellationToken
                    );
                }
                catch (C3CoordinatorRequestException refused)
                    when (refused.Code == C3CoordinatorApi.TokenRefused)
                {
                    throw new C3CoordinatorRequestException(
                        refused.Status,
                        refused.Code,
                        refused.Message,
                        exception
                    );
                }
                catch (Exception probe) when (probe is not OperationCanceledException)
                {
                    UnityEngine.Debug.LogWarning(
                        $"C3 online: the room socket upgrade failed; its HTTP probe: {probe.Message}"
                    );
                }
                throw;
            }
        }

        private static async Task CreateAsync(
            Uri server,
            string coordinatorToken,
            string room,
            string token,
            string secret,
            bool hosted,
            string? summaryRequest,
            string passwordHash,
            CancellationToken cancellationToken
        )
        {
            JObject summary = summaryRequest is { Length: > 0 }
                ? (JObject)JObject.Parse(summaryRequest)["summary"]!
                : new JObject { ["name"] = "Room", ["started"] = false };
            var body = new JObject
            {
                ["room"] = room,
                ["secret"] = secret,
                ["hosted"] = hosted,
                ["summary"] = summary,
            };
            if (!string.IsNullOrEmpty(passwordHash))
                body["passwordHash"] = passwordHash;
            try
            {
                await C3CoordinatorApi.CallAsync(
                    server,
                    coordinatorToken,
                    "rooms",
                    HttpMethod.Post,
                    body,
                    token,
                    cancellationToken
                );
            }
            // The room is already there: this socket joins it.
            catch (C3CoordinatorRequestException exception)
                when (exception.Status == HttpStatusCode.Conflict
                    && exception.Message == "room exists"
                ) { }
        }

        internal static C3CentralRoom Over(
            string room,
            C3CentralSocket socket,
            string secret = ""
        ) => new(room, socket, secret) { roomServer = secret.Length != 0 };

        private C3CentralRequest Join(string token, string p2p, string password = "")
        {
            C3CentralRequest join = new C3CentralRequest("join")
                .Add("token", token)
                .Add("p2p", p2p);
            if (secret.Length != 0)
                join.Add("secret", secret);
            if (!string.IsNullOrEmpty(password))
                join.Add("password", password);
            if (signallingOnly)
                join.Add("signallingOnly", true);
            if (spectator)
                join.Add("spectator", true);
            return join;
        }

        public bool IsClosed => closed || socket.CloseReason != null;
        public bool CanRejoin => roomServer || ownedRoom;

        // Its owner joins it again after a broken socket (C3OnlineRoom.KeepJoined):
        // the lobby on it waits instead of ending.
        public bool Kept { get; internal set; }
        public int? CloseCode => socket.CloseCode;

        public async Task ReconnectAsync(
            Uri server,
            string coordinatorToken,
            string token,
            string p2p,
            CancellationToken cancellationToken
        )
        {
            if (!IsClosed)
                throw new InvalidOperationException("The room's socket is still open.");
            if (CanRejoin)
                await CreateAsync(
                    server,
                    coordinatorToken,
                    Room,
                    token,
                    secret,
                    roomServer,
                    SummaryRequest,
                    passwordHash,
                    cancellationToken
                );
            if (Started && !ownedRoom && !roomServer)
                signallingOnly = true;
            C3CentralSocket replacement = await OpenAsync(server, coordinatorToken, Room, cancellationToken, pingInterval);
            Reconnect(replacement, token, p2p);
        }

        // Detached transport tests can replace only the socket; runtime reconnect also creates missing owned rooms.
        internal void Reconnect(C3CentralSocket replacement, string token, string p2p)
        {
            if (!IsClosed)
                throw new InvalidOperationException("The room socket is still open.");
            FailKicks("closed");
            retries.Clear();
            sentCommands.Clear();
            resent.Clear();
            socket.Dispose();
            socket = replacement;
            credential = token;
            closed = false;
            handingOver = false;
            socket.Send(Join(token, p2p).ToString());
        }

        public C3CentralMember? Member(string member) =>
            members.Find(candidate => candidate.member == member);

        // The member whose p2p endpoint names this peer identity, as a
        // link's route gives it (C3GnsLink.TryGetRoute): the endpoint up to
        // its '@'.
        public C3CentralMember? MemberOfPeer(string identity) =>
            members.Find(candidate =>
            {
                int separator = candidate.p2p.IndexOf('@');
                return (separator < 0 ? candidate.p2p : candidate.p2p[..separator]) == identity;
            });

        // Host only: what the browser lists.
        // required: the ids of a hosted room's addons that are always on.
        // watchEndpoint: the match server's peer endpoint while external spectating is available.
        // passwordHash: null keeps the coordinator's existing room password hash, empty clears it,
        // non-empty sets or rotates it (including mid-match).
        public void PublishSummary(C3LobbySummary summary, bool started, IReadOnlyList<string>? required = null,
            string? watchEndpoint = null, string? passwordHash = null)
        {
            string spectatorMode = !started || string.IsNullOrEmpty(watchEndpoint)
                ? "off"
                : summary.Rules.Spectators switch
                {
                    C3World.C3SpectatorsRule.AskHost => "ask-host",
                    C3World.C3SpectatorsRule.Password => "password",
                    C3World.C3SpectatorsRule.Open => "open",
                    _ => "off"
                };
            bool spectators = spectatorMode != "off";
            var data = new JObject
            {
                ["protocol"] = C3World.C3NetworkProtocol.Version,
                ["build"] = C3Build.Identity,
                ["version"] = C3Build.Version,
                ["password"] = summary.HasPassword,
                ["color"] = summary.HostColor,
                ["rules"] = JObject.FromObject(summary.Settings()),
            };
            if (required is { Count: > 0 }) data["required"] = new JArray(required);
            if (spectators) data["watch"] = watchEndpoint;
            var request = new JObject
            {
                ["type"] = "summary",
                ["summary"] = new JObject
                {
                    ["name"] = summary.GameName,
                    ["map"] = string.Empty,
                    ["players"] = summary.Players,
                    ["slots"] = summary.Seats,
                    ["started"] = started,
                    ["spectators"] = spectators,
                    ["spectatorMode"] = spectatorMode,
                    ["data"] = data,
                    ["roster"] = Roster(summary.Roster),
                },
            };
            if (passwordHash != null)
            {
                this.passwordHash = passwordHash;
                request["passwordHash"] = passwordHash;
            }
            PublishSummary(request.ToString(Formatting.None));
        }

        private static JArray Roster(IReadOnlyList<C3LobbyRosterSeat> seats)
        {
            var roster = new JArray();
            foreach (C3LobbyRosterSeat seat in seats)
            {
                var entry = new JObject
                {
                    ["kind"] = seat.Kind switch
                    {
                        C3LobbyRosterKind.Human => "human",
                        C3LobbyRosterKind.Bot => "bot",
                        C3LobbyRosterKind.Closed => "closed",
                        C3LobbyRosterKind.Spectator => "spectator",
                        _ => "open"
                    },
                    ["color"] = seat.Color,
                    ["team"] = seat.Team,
                };
                if (seat.Nickname != null) entry["nickname"] = seat.Nickname;
                if (seat.Bot != null) entry["bot"] = seat.Bot;
                if (seat.Difficulty != null) entry["difficulty"] = seat.Difficulty;
                if (seat.Country != null) entry["country"] = seat.Country;
                if (seat.CountryName != null) entry["countryName"] = seat.CountryName;
                if (seat.ColorRgb != null) entry["colorRgb"] = seat.ColorRgb;
                if (seat.Kind is C3LobbyRosterKind.Human or C3LobbyRosterKind.Spectator) entry["ready"] = seat.Ready;
                roster.Add(entry);
            }

            return roster;
        }

        // The last summary request this host sent; empty before the first.
        public string SummaryRequest { get; private set; } = string.Empty;

        // A summary request as another host of the room sent it
        // (SummaryRequest): a match server lists the room its host left.
        public void PublishSummary(string request)
        {
            SummaryRequest = request;
            socket.Send(request);
        }

        // A lobby packet: from the host to one member, or to all when to is
        // null; from a member always to the host.
        public void SendLobby(string? to, byte[] packet) =>
            socket.Send(C3CentralRelay.Encode(C3CentralRelayKind.Lobby, to, packet));

        public void SendSignal(string to, byte[] signal) =>
            socket.Send(C3CentralRelay.Encode(C3CentralRelayKind.Signal, to, signal));

        // The host of an open player-hosted lobby: member hosts from now on,
        // and HostChanged follows. A hosted room's controller: member controls
        // the room from now on, and ControllerChanged follows.
        public void HandOver(string member)
        {
            handingOver = true;
            string transfer = new C3CentralRequest("transfer")
                .Add("id", HandOverRequest)
                .Add("member", member)
                .ToString();
            sentCommands[HandOverRequest] = transfer;
            socket.Send(transfer);
        }

        public void Chat(string text) =>
            socket.Send(new C3CentralRequest("chat").Add("text", text).ToString());

        public void DecideSpectatorRequest(string requestId, bool allow)
        {
            if (closed || socket.CloseReason != null || string.IsNullOrEmpty(requestId)) return;
            int request = nextRequest++;
            string decision = new C3CentralRequest("spectator_decision")
                .Add("id", request)
                .Add("requestId", requestId)
                .Add("allow", allow)
                .ToString();
            sentCommands[request] = decision;
            socket.Send(decision);
        }

        // The room's authority removes a member, which the coordinator bars
        // from coming back for a while. The hosted lobby server asks on behalf
        // of the controller; only a successful coordinator reply permits the
        // local lobby change.
        public void Kick(string member, string? controller, Action<string?> completed)
        {
            if (closed || socket.CloseReason != null)
            {
                completed("closed");
                return;
            }
            int request = nextRequest++;
            kicks.Add(request, (Stopwatch.GetTimestamp(), completed));
            var command = new C3CentralRequest("kick")
                .Add("id", request)
                .Add("member", member);
            if (controller != null) command.Add("controller", controller);
            string kick = command.ToString();
            sentCommands[request] = kick;
            socket.Send(kick);
        }

        public void Update()
        {
            if (closed)
            {
                return;
            }

            while (socket.TryReceive(out C3CentralMessage message))
            {
                if (message.Text != null)
                {
                    Handle(message.Text);
                }
                else
                {
                    Relay(message.Bytes!);
                }
            }

            if (socket.CloseReason is { } reason)
            {
                closed = true;
                FailKicks("closed");
                if (socket.CloseCode == C3CentralProtocol.CloseKicked)
                    Kicked?.Invoke();
                Closed?.Invoke(reason);
                return;
            }

            long now = Stopwatch.GetTimestamp();
            if (retries.Count != 0 && now >= retryAt)
            {
                foreach (string command in retries)
                    socket.Send(command);
                retries.Clear();
            }
            List<int>? expired = null;
            foreach (var kick in kicks)
            {
                long timeout = (long)(KickTimeout.TotalSeconds * Stopwatch.Frequency);
                if (now - kick.Value.Sent >= timeout)
                    (expired ??= new List<int>()).Add(kick.Key);
                // Unanswered halfway, as while the coordinator starts up: sent once more.
                else if (
                    (now - kick.Value.Sent) * 2 >= timeout
                    && resent.Add(kick.Key)
                    && sentCommands.TryGetValue(kick.Key, out string? again)
                )
                    socket.Send(again);
            }
            if (expired == null)
                return;
            foreach (int request in expired)
                if (kicks.Remove(request, out var kick))
                    kick.Completed("timeout");
        }

        // Leaving: an explicit leave frees the seat at once, ending a host's
        // started or hosted room; a socket that only closes keeps its seat
        // for the coordinator's grace.
        public void Dispose()
        {
            if (!IsClosed)
                socket.Send(new C3CentralRequest("leave").ToString());
            DropSocket();
        }

        // The socket alone, the seat kept: a rejoin that went unanswered tries again.
        internal void DropSocket()
        {
            socket.Dispose();
            FailKicks("closed");
        }

        // Dispose, completing once the close went out or the socket is gone:
        // a process that quits right after could cut it, delaying disconnect notification.
        public Task CloseAsync()
        {
            Dispose();
            return socket.Gone;
        }

        private void FailKicks(string refusal)
        {
            var pending = new List<(long Sent, Action<string?> Completed)>(kicks.Values);
            kicks.Clear();
            foreach (var kick in pending)
                kick.Completed(refusal);
        }

        private void Handle(string json)
        {
            C3CentralEvent message = C3CentralProtocol.Decode(json);
            switch (message.type)
            {
                case "joined":
                    You = message.you;
                    IceServers = message.ice;
                    Projection(message, true);
                    break;
                case "roster":
                case "room":
                    Projection(message, false);
                    break;
                case "chat":
                    ChatReceived?.Invoke(message);
                    break;
                case "spectator_request":
                    if (message.requestId.Length != 0)
                        SpectatorRequestReceived?.Invoke(message.requestId, message.nickname);
                    break;
                case "spectator_request_cancelled":
                    if (message.requestId.Length != 0)
                        SpectatorRequestCancelled?.Invoke(message.requestId);
                    break;
                case "ack":
                    sentCommands.Remove(message.id);
                    if (kicks.Remove(message.id, out var completed))
                        completed.Completed(null);
                    if (message.id == HandOverRequest)
                        handingOver = false;
                    break;
                case "error" when message.code == "unavailable":
                    // A request with an id goes again; one without is the summary.
                    string? again = sentCommands.TryGetValue(message.id, out string? sent)
                        ? sent
                        : message.id == 0 && SummaryRequest.Length != 0 ? SummaryRequest : null;
                    if (again != null && !retries.Contains(again))
                        retries.Add(again);
                    retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    break;
                case "error":
                    sentCommands.Remove(message.id);
                    string code = message.code.Length == 0 ? "rejected" : message.code;
                    if (kicks.Remove(message.id, out var refused))
                        refused.Completed(code);
                    else if (handingOver && message.id == HandOverRequest)
                    {
                        handingOver = false;
                        HandOverRefused?.Invoke(code);
                    }
                    else
                        ErrorReceived?.Invoke(
                            code,
                            code == C3CoordinatorApi.TokenRefused
                                ? C3CoordinatorApi.TokenRefusedText
                                : message.error
                        );
                    break;
            }
        }

        private void Projection(C3CentralEvent message, bool joined)
        {
            string oldHost = Host,
                oldController = Controller;
            bool wasWaiting = Reconnecting;
            Host = message.host;
            Controller = message.controller;
            Reconnecting = C3CentralProtocol.RoomStatus(message) == C3CentralRoomStatus.Waiting;
            Started = message.summary.Value<bool>("started");
            ownedRoom = You.Length != 0 && You == Host;
            members.Clear();
            members.AddRange(message.members);
            if (joined)
                JoinedRoom?.Invoke();
            else if (oldHost != Host)
                HostChanged?.Invoke(Host);
            if (oldController != Controller)
                ControllerChanged?.Invoke();
            MembersChanged?.Invoke();
            if (wasWaiting != Reconnecting)
                StatusChanged?.Invoke();
            if (joined && ownedRoom && SummaryRequest.Length != 0)
                socket.Send(SummaryRequest);
        }

        private void Relay(byte[] frame)
        {
            if (
                !C3CentralRelay.TryDecode(
                    frame,
                    out C3CentralRelayKind kind,
                    out string from,
                    out byte[] payload
                )
            )
            {
                return;
            }

            if (kind == C3CentralRelayKind.Lobby)
            {
                LobbyReceived?.Invoke(from, payload);
            }
            else
            {
                SignalReceived?.Invoke(from, payload);
            }
        }
    }
}
