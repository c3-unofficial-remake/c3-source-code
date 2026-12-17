// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using Newtonsoft.Json.Linq;

namespace C3Lobby
{
    // One canonical game identity and the coordinator's HTTP/SSE community projection.
    public sealed class C3CentralClient : IDisposable
    {
        private readonly C3CoordinatorEvents? events;
        private readonly CancellationTokenSource lifetime;
        private readonly Dictionary<string, C3CentralUser> users = new();
        private readonly Dictionary<string, C3CentralListing> rooms = new();
        private readonly C3ChatHistory<C3CentralEvent> chatHistory = new(message => message.at);
        private bool closed;
        private bool announced;
        private long chatRevision;
        private long minimumBlockRevision;
        private readonly string id;
        private readonly string nickname;
        private readonly string kind;

        private C3CentralClient(
            Uri server,
            string coordinatorToken,
            C3CoordinatorEvents? events,
            string token,
            string id,
            string nickname,
            string kind,
            CancellationToken cancellationToken
        )
        {
            Server = server;
            CoordinatorToken = coordinatorToken;
            this.events = events;
            Token = token;
            this.id = id;
            this.nickname = nickname;
            this.kind = kind;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        public Uri Server { get; }
        // The process's coordinatorToken setting, on every request to Server.
        public string CoordinatorToken { get; }
        public string Session { get; private set; } = string.Empty;
        public string Nickname { get; private set; } = string.Empty;
        public string Token { get; }
        public C3ChatRole Role { get; private set; }
        public bool ChatStaff { get; private set; }
        internal long? SnapshotBlockRevision { get; private set; }

        internal C3ChatRole ChatRole => ChatStaff ? Role : C3ChatRole.None;
        internal string? AccountId => kind == "registered" ? id : null;
        public bool IsRoomServer => kind == "server";
        public bool Welcomed => announced;
        public bool IsClosed => closed || events?.CloseReason != null;
        // A shutdown's retryMs: when to connect again.
        public TimeSpan? RetryAfter { get; private set; }
        public IReadOnlyDictionary<string, C3CentralUser> Users => users;
        public IReadOnlyDictionary<string, C3CentralListing> Rooms => rooms;
        public bool RoomsLoaded { get; private set; }
        public IReadOnlyList<C3CentralEvent> ChatHistory => chatHistory.Messages;
        public event Action? Welcome;
        public event Action? UsersChanged;
        public event Action? RoomsChanged;
        public event Action<C3CentralEvent>? ChatReceived;
        public event Action? ChatHistoryReceived;
        internal event Action<long>? ChatDeleted;
        public event Action<string, string>? ErrorReceived;
        public event Action<string>? Closed;

        public static async Task<C3CentralClient> ConnectAsync(
            Uri server,
            string coordinatorToken,
            string nickname,
            string key,
            CancellationToken cancellationToken,
            bool roomServer = false,
            string? account = null,
            string? hostingCredential = null,
            bool seedHistory = true
        )
        {
            C3CoordinatorAuth.Metadata? metadata =
                roomServer || account == null
                    ? await C3CoordinatorAuth.MetadataAsync(server, coordinatorToken, cancellationToken)
                    : null;
            string token;
            if (roomServer)
            {
                if (metadata!.Required && hostingCredential is { Length: > 0 })
                    token = hostingCredential;
                else if (metadata!.Required)
                    throw new C3SignInRequiredException(
                        "Configure hostingToken for this registered-only deployment."
                    );
                else
                    token = (
                        await C3CoordinatorApi.AnonymousAsync(
                            server,
                            coordinatorToken,
                            nickname,
                            key,
                            true,
                            cancellationToken
                        )
                    ).Session;
            }
            else if (account != null)
                token = account;
            else if (metadata!.Required)
                throw new C3SignInRequiredException("This deployment requires signing in.");
            else
                token = (
                    await C3CoordinatorApi.AnonymousAsync(
                        server,
                        coordinatorToken,
                        nickname,
                        key,
                        false,
                        cancellationToken
                    )
                ).Session;
            JObject session = await C3CoordinatorApi.CallAsync(
                server,
                coordinatorToken,
                "session",
                HttpMethod.Get,
                null,
                token,
                cancellationToken
            );
            if (roomServer && session.Value<string>("kind") != "server")
                throw new C3SignInRequiredException("A room server requires a hosting credential.");
            // Seed the transcript before subscribing. The stream's opening snapshot
            // supersedes it, including any changes made between the two requests.
            JObject? snapshot = seedHistory && !roomServer && session.Value<string>("kind") == "registered"
                ? await C3CoordinatorApi.CallAsync(
                    server, coordinatorToken, "snapshot", HttpMethod.Get, null, token, cancellationToken
                )
                : null;
            C3CoordinatorEvents? events = roomServer
                ? null
                : await C3CoordinatorEvents.ConnectAsync(
                    server,
                    coordinatorToken,
                    "events",
                    token,
                    cancellationToken
                );
            C3CentralClient? client = null;
            try
            {
                client = new C3CentralClient(
                    server,
                    coordinatorToken,
                    events,
                    token,
                    C3CoordinatorApi.Text(session, "id"),
                    C3CoordinatorApi.Text(session, "nickname"),
                    C3CoordinatorApi.Text(session, "kind"),
                    cancellationToken
                );
                if (client.AccountId != null)
                    client.Role = C3ChatModeration.Role(session);
                if (snapshot != null)
                    client.ReplaceHistory(snapshot.Value<bool>("chatStaff"),
                        snapshot["messages"]?.ToObject<C3CentralEvent[]>() ?? Array.Empty<C3CentralEvent>());
                return client;
            }
            catch
            {
                if (client != null) client.Dispose();
                else events?.Dispose();
                throw;
            }
        }

        internal static C3CentralClient Over(Uri server, C3CoordinatorEvents events) =>
            new(
                server,
                string.Empty,
                events,
                "test-token",
                "test-id",
                "Tester",
                "anonymous",
                CancellationToken.None
            );

        public void SetStatus(string status) =>
            _ = SendAsync("presence", new JObject { ["status"] = status });

        public void Chat(string text) => _ = SendAsync("chat", new JObject { ["text"] = text });

        internal Task ModerateAsync(C3ChatModeration action)
        {
            if (IsClosed || !action.Allowed(ChatRole, id))
                throw new InvalidOperationException();
            var request = action.Request();
            return C3CoordinatorApi.CallAsync(
                Server, CoordinatorToken, request.Path, request.Method, request.Body, Token, lifetime.Token
            );
        }

        private async Task SendAsync(string path, JObject body)
        {
            try
            {
                await C3CoordinatorApi.CallAsync(
                    Server,
                    CoordinatorToken,
                    path,
                    HttpMethod.Post,
                    body,
                    Token,
                    lifetime.Token
                );
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (C3SignInRequiredException)
            {
                Fail("auth_required", "The coordinator ended the session.");
            }
            catch (C3CoordinatorRequestException exception) when (path == "chat" &&
                exception.Status == HttpStatusCode.Forbidden && exception.Message == "chat muted")
            {
                Fail("muted", exception.Message);
            }
            catch (C3CoordinatorRequestException exception) when (path == "chat" &&
                exception.Status == HttpStatusCode.TooManyRequests)
            {
                Fail("rate_limited", exception.Message);
            }
            catch (Exception exception)
            {
                UnityEngine.Debug.LogWarning($"C3 online: the coordinator refused {path}: {exception}");
                Fail(path == "chat" ? "chat_send_failed" : "rejected", exception.Message);
            }
        }

        private void Fail(string code, string message)
        {
            // Async HTTP callbacks queue notifications; Unity owners observe them in Update.
            pendingErrors.Enqueue((code, message));
        }

        private readonly System.Collections.Concurrent.ConcurrentQueue<(
            string Code,
            string Message
        )> pendingErrors = new();

        public void Update()
        {
            if (closed)
                return;
            if (!announced)
            {
                announced = true;
                Session = id;
                Nickname = nickname;
                Welcome?.Invoke();
            }
            while (!closed && pendingErrors.TryDequeue(out var error))
                ErrorReceived?.Invoke(error.Code, error.Message);
            while (!closed && events != null && events.TryReceive(out C3CentralEvent message))
                Handle(message);
            if (!closed && events?.CloseReason is { } reason)
            {
                closed = true;
                ClearChatStaff();
                Closed?.Invoke(reason);
            }
        }

        private void Projection(C3CentralEvent message)
        {
            users.Clear();
            foreach (C3CentralUser user in message.users)
                users[user.session] = user;
            rooms.Clear();
            foreach (JObject raw in message.rooms)
            {
                if (raw["summary"]?["data"] is not JObject)
                    continue;
                try
                {
                    C3CentralListing room = C3CentralProtocol.Listing(raw);
                    rooms[room.room] = room;
                }
                catch (FormatException exception)
                {
                    UnityEngine.Debug.LogWarning(
                        $"Skipped an unreadable coordinator room: {exception}"
                    );
                }
            }
            RoomsLoaded = true;
            UsersChanged?.Invoke();
            RoomsChanged?.Invoke();
        }

        private void ClearChatStaff()
        {
            ChatStaff = false;
            foreach (var line in chatHistory.Messages) line.StripStaffFields();
        }

        private void ReplaceHistory(bool chatStaff, C3CentralEvent[] messages)
        {
            ClearChatStaff();
            ChatStaff = chatStaff;
            foreach (var line in messages) Redact(line);
            chatHistory.Replace(messages);
        }

        private void Redact(C3CentralEvent line)
        {
            if (line.blocked) line.StripStaffFields();
            else if (line.deleted && ChatRole == C3ChatRole.None) line.text = string.Empty;
        }

        internal void ExpectBlockRevision(long revision) =>
            minimumBlockRevision = Math.Max(minimumBlockRevision, revision);

        private bool ApplyChatEvent(C3CentralEvent message)
        {
            if (message.chatRevision <= chatRevision || message.blockRevision < minimumBlockRevision)
                return false;
            if (message.chatRevision is long chat) chatRevision = chat;
            if (message.blockRevision is long blocks) ExpectBlockRevision(blocks);
            return true;
        }

        private void Handle(C3CentralEvent message)
        {
            switch (message.type)
            {
                case "snapshot":
                    // The first snapshot belongs to a new stream, even after a coordinator restart.
                    if (SnapshotBlockRevision.HasValue &&
                        ((message.chatRevision ?? 0) < chatRevision ||
                         (message.blockRevision ?? 0) < minimumBlockRevision)) break;
                    chatRevision = message.chatRevision ?? 0;
                    SnapshotBlockRevision = message.blockRevision ?? 0;
                    ExpectBlockRevision(SnapshotBlockRevision.Value);
                    ReplaceHistory(message.chatStaff, message.messages);
                    Projection(message);
                    ChatHistoryReceived?.Invoke();
                    break;
                case "state":
                    Projection(message);
                    break;
                case "chat":
                    if (!ApplyChatEvent(message)) break;
                    // A chat queued during the opening snapshot may already be in its history.
                    if (message.ChatId > 0 && chatHistory.Messages.Any(line => line.ChatId == message.ChatId))
                        break;
                    Redact(message);
                    chatHistory.Add(message);
                    ChatReceived?.Invoke(message);
                    break;
                case "chat_deleted":
                    if (message.ChatId <= 0 || !ApplyChatEvent(message)) break;
                    foreach (var line in chatHistory.Messages)
                    {
                        if (line.ChatId != message.ChatId) continue;
                        line.deleted = true;
                        Redact(line);
                    }
                    // The drawer can still show a row that aged out of history.
                    ChatDeleted?.Invoke(message.ChatId);
                    break;
                case "session_ended":
                    ErrorReceived?.Invoke("auth_required", "The coordinator ended the session.");
                    events?.Dispose();
                    break;
                case "shutdown":
                    RetryAfter = TimeSpan.FromMilliseconds(message.retryMs);
                    events?.Dispose();
                    break;
            }
        }

        public void Dispose()
        {
            closed = true;
            Role = C3ChatRole.None;
            ClearChatStaff();
            lifetime.Cancel();
            events?.Dispose();
        }
    }
}
