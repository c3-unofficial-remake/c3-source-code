// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Runtime;
using C3UI.Localization;
using C3UI.Screens.Lobby;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // The multiplayer screen's online mode: the game coordinator's room
    // list, players and chat, and signing in.
    internal sealed class C3OnlineBrowser : IC3RoomDirectory
    {
        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly C3MultiplayerMenu menu;
        // goOnline: the menu's presence, opened on first use and kept.
        private readonly Func<C3OnlinePresence> goOnline;
        private C3OnlinePresence? online;
        private double nextRoleCheck;
        private CancellationTokenSource? checkingRole;
        private readonly HashSet<string> unreadableRooms = new();
        private C3GameLink? pendingLink;
        private IReadOnlyList<C3MultiplayerRoom> onlineRooms = Array.Empty<C3MultiplayerRoom>();
        // The device authorization under way; its private code stays here.
        private CancellationTokenSource? signingIn;
        private C3CoordinatorAuth.DeviceCode? device;

        public C3OnlineBrowser(C3Process process, C3UiText text, C3MultiplayerMenu menu, Func<C3OnlinePresence> goOnline)
        {
            this.process = process;
            this.text = text;
            this.menu = menu;
            this.goOnline = goOnline;
            Screen.ChatCollapsed += StopRoleCheck;
            Screen.Community.BlockRequested += id =>
            {
                var presence = online;
                if (presence == null) return;
                _ = presence.BlockAsync(blocks => blocks.BlockAsync(id), notice =>
                {
                    if (online == presence) Screen.AddChatNotice(notice);
                });
            };
            Screen.Moderation.Submitted += action => _ = ModerateAsync(action);
            Screen.ChatSubmitted += text => online?.Client?.Chat(text);
            Screen.SignInRequested += () => _ = SignInAsync();
            Screen.SignInReopenRequested += () =>
            {
                if (device != null) menu.OpenUrl(device.VerificationUri.AbsoluteUri);
            };
            Screen.SignInCancelled += StopSigningIn;
            Screen.SignOutRequested += () =>
            {
                StopSigningIn();
                _ = online?.SignOutAsync();
            };
            Screen.AccountRequested += () =>
            {
                if (online is { AccountAuthenticated: true, Server: { } server })
                    menu.OpenUrl(C3CoordinatorAuth.AccountPage(server).AbsoluteUri);
            };
        }

        private C3MultiplayerScreen Screen => menu.Screen;

        public void Show()
        {
            online = goOnline();
            online.Connected += Bind;
            online.OfflineHistoryReceived += ShowOfflineHistory;
            online.Failed += Failed;
            online.Lost += Reconnecting;
            if (online.Failure != null) Failed(online.Failure);
            else if (online.Client == null) Reconnecting(string.Empty);
            else Bind();
        }

        public void ForgetLink() => pendingLink = null;

        // The coordinator's listing comes by presence, which online play updates.
        public void Update()
        {
            if (online?.Client is not { AccountId: not null, IsClosed: false }) return;
            if (!Screen.ChatExpanded || checkingRole != null || Time.realtimeSinceStartupAsDouble < nextRoleCheck) return;
            nextRoleCheck = Time.realtimeSinceStartupAsDouble + 10;
            _ = CheckRoleAsync(online);
        }

        private void StopRoleCheck()
        {
            nextRoleCheck = 0;
            var pending = checkingRole;
            checkingRole = null;
            pending?.Cancel();
        }

        // A grant or revocation on another connection changes which authors the stream identifies.
        private async Task CheckRoleAsync(C3OnlinePresence presence)
        {
            using var check = new CancellationTokenSource();
            checkingRole = check;
            try
            {
                await presence.RefreshChatRoleAsync(check.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                Debug.LogWarning($"C3 online: could not refresh chat permissions: {exception.Message}");
            }
            finally
            {
                if (checkingRole == check) checkingRole = null;
            }
        }

        private async Task ModerateAsync(C3ChatModeration action)
        {
            if (online?.Client is not { IsClosed: false } client) return;
            try
            {
                await client.ModerateAsync(action);
                if (online?.Client == client && action.Action != C3ChatAction.Delete)
                    Screen.AddChatNotice(text.Key("ui.moderation.applied", "Moderation action applied."));
            }
            catch (Exception)
            {
                if (online?.Client != client || client.IsClosed) return;
                Screen.AddChatNotice(text.Key("ui.moderation.failed", "Moderation action failed."));
                nextRoleCheck = 0;
            }
        }

        private void ShowOfflineHistory()
        {
            if (online?.Blocks is { } blocks && blocks.OfflineHistory.Count > 0)
                Screen.ShowOfflineChat(Chat(blocks.OfflineHistory));
        }

        private void ClearChat()
        {
            Screen.AccountNickname = null;
            StopRoleCheck();
            Screen.Moderation.Bind(C3ChatRole.None, string.Empty);
            Screen.SetChat(Array.Empty<C3CommunityMessage>());
        }

        public void OpenLink(C3GameLink link)
        {
            pendingLink = link;
            if (Screen.Mode != C3MultiplayerMode.Online) Screen.SwitchMode(C3MultiplayerMode.Online);
            else OpenPendingLink();
        }

        // A coordinator transcript as the community chat shows it.
        internal static IEnumerable<C3CommunityMessage> Chat(IEnumerable<C3CentralEvent> messages) =>
            messages.Select(ChatLine);

        private static C3CommunityMessage ChatLine(C3CentralEvent message) =>
            new(message.nickname, message.text, message.at, message.format == "markdown",
                message.kind == "announcement", message.ChatId, message.accountId, message.deleted, message.blocked);

        private void Bind()
        {
            C3CentralClient? client = online?.Client;
            if (client == null) return;
            Screen.ShowStatus(string.Empty);
            Screen.Community.EnableInput(true);
            Screen.SignedIn = online!.SignedIn;
            Screen.AccountSetupPending = false;
            client.Welcome += Welcomed;
            client.RoomsChanged += ShowOnlineRooms;
            client.UsersChanged += ShowUsers;
            client.ChatReceived += ShowChat;
            client.ErrorReceived += ShowChatError;
            client.ChatHistoryReceived += ShowChatHistory;
            client.ChatDeleted += Screen.DeleteChat;
            ShowChatHistory();
            if (client.Welcomed) Welcomed();
            if (client.RoomsLoaded) ShowOnlineRooms();
            else Screen.ShowProgress(text.Key("internet.connecting", "Connecting..."));
            ShowUsers();
        }

        public void Hide()
        {
            StopSigningIn();
            Unsubscribe();
        }

        private void Unsubscribe()
        {
            if (online == null) return;
            online.Connected -= Bind;
            online.OfflineHistoryReceived -= ShowOfflineHistory;
            online.Failed -= Failed;
            online.Lost -= Reconnecting;
            if (online.Client is { } client)
            {
                client.Welcome -= Welcomed;
                client.RoomsChanged -= ShowOnlineRooms;
                client.UsersChanged -= ShowUsers;
                client.ChatReceived -= ShowChat;
                client.ErrorReceived -= ShowChatError;
                client.ChatHistoryReceived -= ShowChatHistory;
                client.ChatDeleted -= Screen.DeleteChat;
            }

            ClearChat();
            online = null;
        }

        private void Reconnecting(string reason)
        {
            ClearChat();
            Screen.Community.EnableInput(false);
            Screen.ShowProgress(text.Key("internet.connecting", "Connecting..."));
            ShowOfflineHistory();
        }

        // Create Game suggests the name the coordinator welcomed.
        private void Welcomed()
        {
            if (online == null) return;
            Screen.DefaultGameName = menu.DefaultGameName(online.Nickname);
            Screen.AccountNickname = online.AccountAuthenticated ? online.Nickname : null;
            OpenPendingLink();
        }

        private void Failed(string reason)
        {
            ClearChat();
            // A kept session can be signed out of, whatever failed.
            Screen.SignedIn = online?.SignedIn ?? false;
            if (online?.Refusal == "auth_required")
            {
                Screen.ShowStatus(string.Empty);
                Screen.SignInText = online.SignIn?.Text;
                Screen.ShowSignInArt(null);
                Screen.ShowSignIn();
                if (online.SignIn?.Thumbnail is { } thumbnail) _ = ShowThumbnailAsync(thumbnail);
                return;
            }

            Screen.ShowConnectionError(text.Key("ui.multiplayer.offline", "Online play is unavailable:") + " " + reason);
        }

        private async Task ShowThumbnailAsync(Uri url)
        {
            if (!process.SignInThumbnails.TryGetValue(url.AbsoluteUri, out Texture2D? art))
            {
                byte[]? image;
                try
                {
                    image = await C3CoordinatorAuth.ThumbnailAsync(url, CancellationToken.None);
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
                                                      or IOException)
                {
                    Debug.LogWarning($"C3 online: no sign-in thumbnail: {exception.Message}");
                    return;
                }

                art = image == null ? null : Decode(image);
                process.SignInThumbnails[url.AbsoluteUri] = art;
            }

            if (online?.SignIn?.Thumbnail == url) Screen.ShowSignInArt(art);
        }

        private static Texture2D? Decode(byte[] image)
        {
            var texture = new Texture2D(2, 2) { name = "Sign-in thumbnail" };
            if (texture.LoadImage(image, markNonReadable: true) &&
                texture.width <= C3CoordinatorAuth.MaximumThumbnailSide &&
                texture.height <= C3CoordinatorAuth.MaximumThumbnailSide)
                return texture;
            UnityEngine.Object.Destroy(texture);
            return null;
        }

        // The browser explicitly approves the device. A successful token is
        // an independent game session, saved only after its me projection.
        internal async Task SignInAsync()
        {
            if (online?.Server is not { } server) return;
            StopSigningIn();
            var cancellation = new CancellationTokenSource();
            signingIn = cancellation;
            CancellationToken token = cancellation.Token;
            try
            {
                C3CoordinatorAuth.DeviceAuthorization authorization = online.SignIn?.Device
                    ?? throw new C3CoordinatorAuthResponseException("The coordinator does not advertise device authorization.");
                C3CoordinatorAuth.DeviceCode started = await C3CoordinatorAuth.RequestDeviceAsync(server,
                    process.Config.Server.CoordinatorToken, authorization, token);
                token.ThrowIfCancellationRequested();
                device = started;
                menu.OpenUrl(started.VerificationUri.AbsoluteUri);
                Screen.ShowSignInWaiting(started.UserCode);
                C3CoordinatorSession session = await C3CoordinatorAuth.AwaitDeviceAsync(server,
                    process.Config.Server.CoordinatorToken, started, token);
                token.ThrowIfCancellationRequested();
                process.Profile.SaveAccountSession(server, new C3AccountSession(session.Session, session.Expires));
                StopSigningIn();
                Screen.HideSignIn();
                menu.Show(C3MultiplayerMode.Online);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (C3AccountBannedException exception)
            {
                if (signingIn != cancellation) return;
                StopSigningIn();
                Screen.ShowConnectionError(exception.Message);
            }
            catch (Exception exception) when (exception is C3SignInRequiredException or HttpRequestException
                                                  or OperationCanceledException or C3CoordinatorAuthResponseException
                                                  or C3DeviceAuthorizationException
                                                  or IOException or UnauthorizedAccessException)
            {
                if (signingIn != cancellation) return;
                Debug.LogWarning($"C3 online: sign-in failed: {exception.Message}");
                StopSigningIn();
                Screen.ShowSignIn(exception switch
                {
                    C3DeviceAuthorizationException { Failure: C3DeviceAuthorizationFailure.Denied } =>
                        text.Translate("@ui.multiplayer.device_denied"),
                    C3DeviceAuthorizationException { Failure: C3DeviceAuthorizationFailure.Expired } =>
                        text.Translate("@ui.multiplayer.device_expired"),
                    C3DeviceAuthorizationException { Failure: C3DeviceAuthorizationFailure.InvalidGrant } =>
                        text.Translate("@ui.multiplayer.device_invalid"),
                    C3CoordinatorAuthResponseException => text.Key("ui.multiplayer.sign_in_bad_response",
                        "The server answered the sign-in with something this game cannot read."),
                    IOException or UnauthorizedAccessException => text.Key("ui.multiplayer.sign_in_not_saved",
                        "Signed in, but the game could not save it:") + " " + exception.Message,
                    _ => text.Key("ui.multiplayer.sign_in_failed", "Sign-in failed. Try again.")
                });
            }
        }

        internal void StopSigningIn()
        {
            signingIn?.Cancel();
            signingIn?.Dispose();
            signingIn = null;
            device = null;
        }

        private void ShowOnlineRooms()
        {
            if (online?.Client is not { RoomsLoaded: true } client) return;
            onlineRooms = OnlineRooms(client.Rooms.Values, unreadableRooms, process.Install.Addons,
                process.Config.Server.HiddenAddons);
            Screen.ShowRooms(onlineRooms);
            OpenPendingLink();
        }

        private void OpenPendingLink()
        {
            if (pendingLink is not { } link || online?.Client is not { RoomsLoaded: true, Welcomed: true }) return;
            pendingLink = null;
            Screen.OpenLinked(onlineRooms.FirstOrDefault(room => room.Key == link.Room),
                link.Action == C3GameLinkAction.Watch);
        }

        // Every build sees every room, so a room of another build can carry
        // settings this build does not know. Such a room lists as
        // incompatible rather than hiding the whole list; unreadable keeps it
        // logged once.
        internal static List<C3MultiplayerRoom> OnlineRooms(IEnumerable<C3CentralListing> listings,
            HashSet<string> unreadable, C3AddonRegistry? registry = null, IReadOnlyCollection<string>? hidden = null,
            int ownProtocol = C3NetworkProtocol.Version, bool? strict = null)
        {
            var rows = new List<C3MultiplayerRoom>();
            foreach (C3CentralListing listing in listings)
            {
                try
                {
                    rows.Add(OnlineRoom(listing, registry, hidden, ownProtocol, strict));
                }
                catch (FormatException error)
                {
                    if (unreadable.Add(listing.room))
                        Debug.LogWarning($"[C3] Room '{listing.name}' ({listing.room}) lists as incompatible: {error.Message}");
                    rows.Add(new C3MultiplayerRoom(listing.room, listing.name, listing.host, listing.color,
                        new C3MapGenerator.MapParameters(C3MapGenerator.MapParameters.DefaultSeed, 1), default, default, listing.password, listing.players, listing.slots, null,
                        incompatible: true, otherBuild: C3MultiplayerMenu.OtherBuild(listing.protocol, listing.version, listing.build, ownProtocol),
                        buildRefused: C3MultiplayerMenu.Refused(listing.protocol, ownProtocol, strict), hostReconnecting: Reconnecting(listing), started: listing.started,
                        version: listing.version));
                }
            }

            return rows;
        }

        // A hosted room lists its server as the host. No ping: measuring one
        // takes an ICE connection per listed room.
        // registry: names the room's required addons this player holds;
        // hidden: the addons it lists none of.
        internal static C3MultiplayerRoom OnlineRoom(C3CentralListing room, C3AddonRegistry? registry = null,
            IReadOnlyCollection<string>? hidden = null, int ownProtocol = C3NetworkProtocol.Version, bool? strict = null)
        {
            (C3LobbyMap map, C3MatchRules rules) = room.Settings();
            C3SpectatorsRule spectators = room.spectatorMode switch
            {
                "off" => C3SpectatorsRule.Off,
                "ask-host" => C3SpectatorsRule.AskHost,
                "password" => C3SpectatorsRule.Password,
                "open" => C3SpectatorsRule.Open,
                _ => room.spectators ? rules.Spectators : C3SpectatorsRule.Off
            };
            return new C3MultiplayerRoom(room.room, room.name, room.host,
                room.color, map.Parameters(1), rules.Resources, rules.PeaceTime,
                room.password, room.players, room.slots, null, rules.Cheats,
                otherBuild: C3MultiplayerMenu.OtherBuild(room.protocol, room.version, room.build, ownProtocol),
                buildRefused: C3MultiplayerMenu.Refused(room.protocol, ownProtocol, strict),
                hostReconnecting: Reconnecting(room), started: room.started,
                version: room.version,
                spectators: spectators,
                spectatorDelay: rules.SpectatorDelay,
                watchEndpoint: spectators != C3SpectatorsRule.Off ? room.watch : string.Empty)
            {
                // An adapter goes with its item and is never shown on its own.
                RequiredAddons = room.required
                    .Where(id => registry?.Find(id)?.Manifest.Adapts == null && hidden?.Contains(id) != true)
                    .Select(id => registry?.Find(id)?.Name ?? id).ToArray()
            };
        }

        private static bool Reconnecting(C3CentralListing room) => room.status == C3CentralRoomStatus.Waiting;

        private void ShowUsers()
        {
            if (online?.Client is not { } client) return;
            List<C3MultiplayerUser> users = client.Users.Values
                .OrderBy(user => user.nickname, StringComparer.OrdinalIgnoreCase)
                .Select(user => new C3MultiplayerUser(user.nickname, user.status switch
                {
                    "game" => C3MultiplayerUserStatus.Game,
                    "lobby" => C3MultiplayerUserStatus.Lobby,
                    _ => C3MultiplayerUserStatus.Idle
                }))
                .ToList();
            Screen.ShowUsers(users);
        }

        private void ShowChat(C3CentralEvent chat) =>
            Screen.AddChat(ChatLine(chat), chat.nickname != online?.Nickname);

        private void ShowChatError(string code, string _)
        {
            if (code == "muted")
                Screen.AddChatNotice(() => text.Key("ui.moderation.muted", "You are muted and cannot send messages."));
            else if (code == "rate_limited")
                Screen.AddChatNotice(() => text.Key("ui.moderation.rate_limited", "You are sending messages too quickly."));
            else if (code == "chat_send_failed")
                Screen.AddChatNotice(() => text.Key("ui.chat.send_failed", "Could not send message."));
        }

        private void ShowChatHistory()
        {
            var client = online!.Client!;
            Screen.Moderation.Bind(client.ChatRole, client.AccountId ?? string.Empty);
            Screen.Community.ReplaceHistory(Chat(client.ChatHistory));
        }
    }
}
