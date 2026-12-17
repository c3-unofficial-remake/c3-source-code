// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Runtime;
using C3UI.Localization;
using UnityEngine;

namespace C3Presentation
{
    // This player's connection to the game coordinator while the menu is
    // online: it opens when the multiplayer screen
    // turns online and lasts through online rooms and matches, until the main
    // menu. A drop the coordinator did not mean connects again, with backoff.
    internal sealed class C3OnlinePresence : IDisposable
    {
        public static Uri Coordinator(C3ServerConfig config)
        {
            if (string.IsNullOrWhiteSpace(config.Coordinator))
                throw new C3CommandLineException("-c3-coordinator",
                    "No coordinator is configured. Set coordinator in c3.json to enable online play.");
            if (!Uri.TryCreate(config.Coordinator, UriKind.Absolute, out Uri server) ||
                server.Scheme is not ("http" or "https"))
                throw new C3CommandLineException("-c3-coordinator", "The coordinator setting must be an HTTP or HTTPS URL.");
            return server;
        }

        // The coordinator's nickname rule (its protocol.ts Nickname).
        public static readonly Regex ValidNickname = new(@"^[\p{L}\p{N}_.-]{3,16}$");

        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaximumReconnectDelay = TimeSpan.FromSeconds(5);
        private C3CoordinatorSession? anonymousSession;
        // The coordinator's own word on when to connect again: Retry-After, a shutdown's retryMs.
        private TimeSpan? retryAfter;

        private readonly CancellationTokenSource lifetime = new();
        // Across reconnects: reset only once the coordinator welcomed one.
        private readonly C3Backoff backoff = new(ReconnectDelay, MaximumReconnectDelay);
        private readonly string key = string.Empty;
        private readonly string coordinatorToken = string.Empty;
        private readonly C3Profile profile;
        private readonly C3UiText text;
        // What the coordinator lists this player as doing, again after a reconnect.
        private string status = "idle";
        private bool closed;
        private bool accountHello;

        public C3OnlinePresence(C3Process process, C3UiText text) : this(process, text, process.Config.Server)
        {
        }

        internal C3OnlinePresence(C3Process process, C3UiText text, C3ServerConfig config)
        {
            this.text = text;
            profile = process.Profile;
            // The online name and key let two players share one machine's
            // settings (local tests).
            Nickname = config.OnlineName is { Length: > 0 } name
                ? name
                : process.Settings.Current.EffectivePlayerName;
            try
            {
                Server = Coordinator(config);
            }
            catch (C3CommandLineException exception)
            {
                Failure = exception.Message;
                return;
            }
            coordinatorToken = config.CoordinatorToken;
            key = Key(process.Profile, Server, config);
            _ = ConnectAsync(Server, reconnecting: false);
        }

        public Uri? Server { get; }

        // The player's name, the coordinator's once it welcomed: a signed-in
        // player plays under the account's.
        public string Nickname { get; private set; }


        // Null until connected, and while it connects again; then until closed.
        public C3CentralClient? Client { get; private set; }

        // Why the connection failed or closed; null while it is fine.
        public string? Failure { get; private set; }

        internal C3UserBlocks? Blocks { get; private set; }
        internal event Action? OfflineHistoryReceived;

        internal async Task BlockAsync(Func<C3UserBlocks, Task> block, Action<Func<string>> notice)
        {
            if (Blocks is not { } blocks) return;
            string key;
            try
            {
                await block(blocks);
                key = "@ui.blocks.applied";
            }
            catch (Exception exception)
            {
                key = C3UserBlocks.FailureKey(exception);
            }

            if (Blocks == blocks) notice(() => text.Translate(key));
        }

        private void ForgetBlocks()
        {
            Blocks?.Dispose();
            Blocks = null;
        }

        // When the coordinator turned this player away: banned, or
        // auth_required (sign in, C3CoordinatorAuth).
        public string? Refusal { get; private set; }

        // Raised again after each reconnect, with a new Client.
        public event Action? Connected;
        public event Action<string>? Failed;
        // The connection dropped and connects again: Client is null until Connected.
        public event Action<string>? Lost;

        // idle, lobby or game.
        public void SetStatus(string value)
        {
            status = value;
            if (Client is { Welcomed: true } client) client.SetStatus(value);
        }

        // The coordinator's sign-in metadata, once read: its text and thumbnail.
        public C3CoordinatorAuth.Metadata? SignIn { get; private set; }

        // A session for the coordinator is kept: the player may sign out.
        public bool SignedIn => SignIn?.Required == true && Server != null && profile.AccountSession(Server) != null;

        // A saved session can remain while the coordinator admits guests.
        public bool AccountAuthenticated => accountHello && Failure == null &&
            Client is { Welcomed: true, IsClosed: false };

        // Ends the account's session and forgets it: the player signs in
        // again. A coordinator out of reach lets the session expire.
        public async Task SignOutAsync()
        {
            if (Server == null || profile.AccountSession(Server) is not { } session) return;
            profile.ForgetAccountSession(Server);
            // Sign-out is a new state even when setup or another refusal
            // already failed this presence; the view must lose Sign out.
            Failure = null;
            Fail(text.Key("ui.multiplayer.sign_in_required", "This server requires signing in."), "auth_required");
            Client?.Dispose();
            try
            {
                await C3CoordinatorAuth.LogoutAsync(Server, coordinatorToken, session.Session, CancellationToken.None);
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
            {
                Debug.LogWarning($"C3 online: the coordinator did not hear the sign-out: {exception.Message}");
            }
        }

        internal async Task RefreshChatRoleAsync(CancellationToken drawer)
        {
            if (Client is not { AccountId: not null, IsClosed: false } client) return;
            // ResponseHeadersRead leaves the response body outside HttpClient's timeout.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, drawer);
            deadline.CancelAfter(C3CoordinatorApi.Http.Timeout);
            C3CoordinatorSession session;
            try
            {
                session = await C3CoordinatorAuth.ValidateAsync(
                    client.Server, coordinatorToken, client.Token, deadline.Token);
            }
            catch (Exception) when (deadline.IsCancellationRequested)
            {
                return;
            }
            if (deadline.IsCancellationRequested) return;
            if (closed || Client != client || client.IsClosed || session.Role == client.Role) return;

            // Reopen with a fresh staff projection without treating a permission change as a network drop.
            Reconnect(client, "chat permissions changed", TimeSpan.Zero, refreshRole: true);
        }

        public void Update()
        {
            if (closed || Client == null) return;
            Client.Update();
        }

        public void Dispose()
        {
            closed = true;
            ForgetBlocks();
            lifetime.Cancel();
            Client?.Dispose();
        }

        // The first try fails for good; after a drop every try waits its
        // backoff first, and a failed one tries again.
        private async Task ConnectAsync(Uri server, bool reconnecting, bool refreshRole = false)
        {
            while (!closed)
            {
                try
                {
                    if (retryAfter is { } wait)
                    {
                        retryAfter = null;
                        await Task.Delay(wait, lifetime.Token);
                    }
                    else if (reconnecting) await backoff.WaitAsync(lifetime.Token);
                    string? account = await AccountAsync(server);
                    C3CentralClient client = await C3CentralClient.ConnectAsync(
                        server, coordinatorToken, Nickname, key, lifetime.Token, account: account,
                        seedHistory: !reconnecting || refreshRole);
                    if (closed || lifetime.IsCancellationRequested)
                    {
                        client.Dispose();
                        return;
                    }

                    if (client.AccountId == null || Blocks?.Token != client.Token) ForgetBlocks();
                    if (client.AccountId != null)
                    {
                        if (Blocks == null)
                        {
                            Blocks = new C3UserBlocks(client);
                            Blocks.OfflineHistoryReceived += () => OfflineHistoryReceived?.Invoke();
                        }
                        Blocks.Connect(client);
                    }
                    Client = client;
                    accountHello = SignIn?.Required == true;
                    client.Closed += reason => OnClosed(client, reason);
                    client.ErrorReceived += (code, message) =>
                    {
                        if (code == "auth_required" && SignIn?.Required == false)
                        {
                            anonymousSession = null;
                            OnClosed(client, "anonymous session expired");
                            return;
                        }
                        if (code != "auth_required") return;
                        profile.ForgetAccountSession(server);
                        client.Dispose();
                        Fail(message, code);
                    };
                    client.Welcome += () =>
                    {
                        Nickname = client.Nickname;
                        backoff.Reset();
                        if (status != "idle") client.SetStatus(status);
                    };
                    Connected?.Invoke();
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (C3SignInRequiredException exception)
                {
                    if (SignIn?.Required == false)
                    {
                        anonymousSession = null;
                        reconnecting = true;
                        continue;
                    }
                    profile.ForgetAccountSession(server);
                    Fail(exception.Message, "auth_required");
                    return;
                }
                catch (C3AccountBannedException exception)
                {
                    Fail(exception.Message, "banned");
                    return;
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"C3 online: cannot reach the coordinator: {exception}");
                    if (exception is C3CoordinatorUnavailableException { RetryAfter: { } later }) retryAfter = later;
                    if (reconnecting) continue;
                    if (exception is not C3CoordinatorUnavailableException)
                    {
                        Fail(exception.Message);
                        return;
                    }
                    // Down for now, as while it restarts: tried again, as after a drop.
                    reconnecting = true;
                    Lost?.Invoke(exception.Message);
                }
            }
        }

        // A drop the coordinator did not mean (a refusal failed first) connects again.
        private void OnClosed(C3CentralClient client, string reason)
        {
            if (closed || Client != client || Failure != null) return;
            Debug.LogWarning($"C3 online: presence dropped ({reason}); connecting again in about {(client.RetryAfter ?? backoff.Next).TotalSeconds:0}s.");
            Reconnect(client, reason, client.RetryAfter);
        }

        private void Reconnect(C3CentralClient client, string reason, TimeSpan? delay, bool refreshRole = false)
        {
            retryAfter = delay;
            Client = null;
            Blocks?.Disconnect();
            client.Dispose();
            Lost?.Invoke(reason);
            _ = ConnectAsync(client.Server, reconnecting: true, refreshRole: refreshRole);
        }

        // The session to say hello with, null when the coordinator needs no
        // sign-in. Anonymous instance credentials are reissued on expiry.
        private async Task<string?> AccountAsync(Uri server)
        {
            C3CoordinatorAuth.Metadata metadata = await C3CoordinatorAuth.MetadataAsync(server, coordinatorToken, lifetime.Token);
            SignIn = metadata;
            if (!metadata.Required)
            {
                if (!ValidNickname.IsMatch(Nickname))
                    throw new InvalidOperationException(text.Key("ui.multiplayer.bad_nickname", "Online play needs a valid player name (Settings > Profile)."));
                if (anonymousSession == null || anonymousSession.Expires <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                    anonymousSession = await C3CoordinatorApi.AnonymousAsync(server, coordinatorToken, Nickname, key, false,
                        lifetime.Token);
                return anonymousSession.Session;
            }
            if (metadata.Providers == 0)
                throw new InvalidOperationException(text.Key("ui.multiplayer.sign_in_unavailable", "This server offers no sign-in provider."));
            return (profile.AccountSession(server)
                ?? throw new C3SignInRequiredException(text.Key("ui.multiplayer.sign_in_required", "This server requires signing in."))).Session;
        }

        private void Fail(string reason, string? refusal = null)
        {
            if (Failure != null || closed) return;
            ForgetBlocks();
            lifetime.Cancel();
            Failure = reason;
            Refusal = refusal;
            Failed?.Invoke(reason);
        }

        // The configured key, else the profile's guest key on that
        // coordinator; none without a coordinator.
        internal static string Key(C3Profile profile, Uri? server, C3ServerConfig config) =>
            config.OnlineKey is { Length: > 0 } configured ? configured
            : server == null ? string.Empty
            : profile.GuestKey(server);
    }
}
