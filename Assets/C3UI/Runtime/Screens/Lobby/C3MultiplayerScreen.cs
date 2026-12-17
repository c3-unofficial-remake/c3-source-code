// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Menu;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Lobby
{
    public enum C3MultiplayerMode { Lan, Online }

    // The multiplayer screen: a nav panel, the LAN or online room list with
    // filters, Create Game, Join Game and Join by IP in one window, and online
    // the global chat drawer with who is online. A room the player is in
    // takes the window's place; the player may browse rooms and come back to
    // it without leaving it. A view only: the menu feeds it rooms, players
    // and chat, and acts on its requests.
    public sealed partial class C3MultiplayerScreen : C3Screen
    {
        private readonly C3Modal window;
        private readonly C3Sidebar sidebar;
        private readonly VisualElement workspace;
        private readonly VisualElement communitySlot;
        private readonly C3Process process;
        // The base game's: what the filters offer and the room list labels by.
        private C3MatchPresets presets = C3MatchPresets.None;
        private CancellationTokenSource? presetCancellation;
        private readonly C3UiText text;
        private readonly C3Table table;
        private readonly C3Button join;
        private readonly C3Tooltip joinTooltip = new();
        private readonly C3Button watch;
        private readonly C3Tooltip watchTooltip = new();
        private readonly C3Select mapType;
        private readonly C3Select size;
        private readonly C3Select resources;
        private readonly C3Select peace;
        private readonly C3Select playerCount;
        private readonly C3Checkbox hideFull;
        private readonly C3Checkbox hidePassword;
        private readonly C3Input search;
        private readonly C3ScreenNotice notice;
        private readonly C3OnlineCommunity community;
        private readonly bool showVersionColumn;
        private C3MultiplayerMode mode;
        private IReadOnlyList<C3MultiplayerRoom> rooms = Array.Empty<C3MultiplayerRoom>();
        private List<C3MultiplayerRoom> listed = new();
        private C3LobbyRoomScreen? room;
        private bool roomShown;
        // What the player asked for before leaving the room for it.
        private Action? afterLeaving;
        private C3ConfirmDialog? leaving;
        // The online room's coordinator name, null for a LAN room.
        private string? roomKey;
        private C3LobbyDialog? dialog;
        private C3ConfirmDialog? signingOut;
        private bool signedIn;
        private string? accountNickname;

        // The chat drawer's design width.
        private const float ChatWidth = 1190;

        public C3MultiplayerScreen(C3Process process, C3UiText text, C3MultiplayerMode mode,
            C3BuildKind buildKind = C3Build.Kind)
        {
            this.process = process;
            this.text = text;
            showVersionColumn = buildKind != C3BuildKind.Production;
            name = "multiplayer";
            focusable = true;
            AddToClassList("c3-multiplayer-screen");
            (Resources.Load<VisualTreeAsset>("C3MultiplayerScreen")
                ?? throw new InvalidOperationException("C3MultiplayerScreen.uxml is missing.")).CloneTree(this);
            window = this.Q<C3Modal>("window");
            window.DismissRequested += Escape;
            sidebar = this.Q<C3Sidebar>("sidebar");
            C3Layers.Follow(this.Q("connection-paper"), sidebar.Column);
            C3Layers.Follow(this.Q("sign-in-paper"), sidebar.Column);
            workspace = this.Q("workspace");
            sidebar.Workspace = workspace;
            sidebar.Fitted += Arrange;
            communitySlot = this.Q("community-slot");
            table = this.Q<C3Table>("rooms");
            table.Scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            join = this.Q<C3Button>("join");
            watch = this.Q<C3Button>("watch");
            search = this.Q<C3Input>("search");
            notice = new C3ScreenNotice(this);
            mapType = Filter("map-type", "@ui.multiplayer.all_maps", MapChoices(C3MatchChoices.TerrainType));
            size = Filter("map-size", "@ui.multiplayer.any_size", MapChoices(C3MatchChoices.MapSize));
            resources = Filter("resources", "@ui.multiplayer.any_resources", presets.Resources.Rows.Select(row => row.Label));
            peace = Filter("peace", "@ui.multiplayer.any_peace", presets.PeaceTimes.Rows.Select(row => row.Label));
            playerCount = Filter("player-count", "@ui.multiplayer.any_players",
                Enumerable.Range(1, C3LobbyState.MaximumPlayers).Select(count => count.ToString()));
            hideFull = this.Q<C3Checkbox>("hide-full");
            hidePassword = this.Q<C3Checkbox>("hide-password");
            hideFull.RegisterValueChangedCallback(_ => Refresh());
            hidePassword.RegisterValueChangedCallback(_ => Refresh());
            search.RegisterValueChangedCallback(_ => Refresh());
            table.SelectionChanged += _ => ShowJoinable();
            // A disabled button gets no pointer events: its wrapper says why.
            joinTooltip.Bind(this.Q<VisualElement>("join-hint"),
                () => Selected is { } why && JoinBlock(why) is { } text ? C3TooltipContent.Text(text) : null);
            watchTooltip.Bind(this.Q<VisualElement>("watch-hint"),
                () => Selected is { } why && WatchBlock(why) is { } tip ? C3TooltipContent.Text(tip) : null);
            table.Activated += _ =>
            {
                if (Selected is { Watchable: true, Joinable: false }) OutOfRoom(WatchSelected);
                else JoinOrReturn();
            };
            this.Q<C3Button>("refresh").clicked += () => RefreshRequested?.Invoke();
            this.Q<C3Button>("connection-retry").clicked += () => RefreshRequested?.Invoke();
            this.Q<C3Button>("create").clicked += () => OutOfRoom(OpenCreate);
            join.clicked += JoinOrReturn;
            watch.clicked += () => OutOfRoom(WatchSelected);
            this.Q<C3Button>("join-ip").clicked += () => OutOfRoom(OpenJoinByAddress);
            this.Q<C3Button>("settings").clicked += () => SettingsRequested?.Invoke();
            this.Q<C3Button>("addons").clicked += () => AddonsRequested?.Invoke();
            this.Q<C3Button>("sign-out").clicked += ConfirmSignOut;
            this.Q<C3Button>("account").clicked += () => AccountRequested?.Invoke();
            C3TextMarkup.Links(this.Q<Label>("sign-in-message"), C3TextColors.InkLink, C3TextColors.InkLinkHover);
            this.Q<C3Button>("sign-in-start").clicked += () => SignInRequested?.Invoke();
            this.Q<C3Button>("sign-in-open").clicked += () => SignInReopenRequested?.Invoke();
            this.Q<C3Button>("sign-in-cancel").clicked += () =>
            {
                ShowSignIn();
                SignInCancelled?.Invoke();
            };
            this.Q<C3Button>("current-mode").clicked += () => Browse(this.mode);
            this.Q<C3Button>("switch-mode").clicked += () => Browse(this.mode == C3MultiplayerMode.Online ? C3MultiplayerMode.Lan : C3MultiplayerMode.Online);
            this.Q<C3Button>("return-room").clicked += () => PresentRoom(true);
            this.Q<C3Button>("leave-room").clicked += () => room?.Leave();
            this.Q<C3Button>("back").clicked += GoBack;
            C3Layers.Register(this, () =>
            {
                Escape();
                return true;
            });
            community = new C3OnlineCommunity(text, process.Settings);
            community.Submitted += text => ChatSubmitted?.Invoke(text);
            communitySlot.Add(community);
            Localize();
            SwitchMode(mode);
            VisualElement vignette = this.Q("vignette");
            VisualElement seam = this.Q("seam");
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                process.UiScale.Changed += PreferencesChanged;
                if (presetCancellation == null && presets == C3MatchPresets.None) LoadPresets();
                // Darker towards the edges, as the design's radial gradient.
                vignette.style.backgroundImage = C3LoadingScreen.Gradient(64, 64, (u, v) =>
                {
                    float distance = new Vector2(u - .5f, v - .5f).magnitude * 2;
                    return distance < .5f ? Mathf.Lerp(.15f, .45f, distance / .5f) : Mathf.Lerp(.45f, .95f, (distance - .5f) / .5f);
                });
                seam.style.backgroundImage = C3LoadingScreen.Gradient(64, 1, (u, _) =>
                    Mathf.SmoothStep(0, 1, 1 - Mathf.Abs(2 * u - 1)));
                Fit();
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                process.UiScale.Changed -= PreferencesChanged;
                presetCancellation?.Cancel();
                presetCancellation = null;
                foreach (VisualElement layer in new[] { vignette, seam })
                {
                    C3GeneratedObject.Destroy(layer.style.backgroundImage.value.texture);
                    layer.style.backgroundImage = StyleKeyword.None;
                }
                CloseOverlay();
            });
            LoadPresets();
        }

        private void LoadPresets()
        {
            var request = new CancellationTokenSource();
            presetCancellation = request;
            C3Background.Run("room list presets", async () =>
            {
                try
                {
                    C3MatchPresets ready = await C3WorldCatalogLoader.SummaryPresetsAsync(process.Install, C3MatchRules.Default,
                        cancellationToken: request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    presets = ready;
                    SetChoices(mapType, MapChoices(C3MatchChoices.TerrainType));
                    SetChoices(size, MapChoices(C3MatchChoices.MapSize));
                    SetChoices(resources, presets.Resources.Rows.Select(row => row.Label));
                    SetChoices(peace, presets.PeaceTimes.Rows.Select(row => row.Label));
                    Refresh();
                }
                finally
                {
                    if (presetCancellation == request) presetCancellation = null;
                    request.Dispose();
                }
            }, request.Token);
        }

        private static void SetChoices(C3Select select, IEnumerable<string> choices)
        {
            string previous = select.value;
            string first = select.choices[0];
            select.choices = new[] { first }.Concat(choices).ToList();
            select.SetValueWithoutNotify(select.choices.Contains(previous) ? previous : first);
        }

        public event Action? BackRequested;

        // Leaving the screen leaves the room too.
        private void GoBack() => OutOfRoom(() =>
        {
            CloseOverlay();
            BackRequested?.Invoke();
        }, leaves: true);

        // Escape never leaves a room: from the room list it goes back to it.
        private void Escape()
        {
            if (room != null) PresentRoom(true);
            else GoBack();
        }

        private void Browse(C3MultiplayerMode target)
        {
            if (mode != target) SwitchMode(target);
            else
            {
                bool pending = this.Q("connecting").style.display.value == DisplayStyle.Flex ||
                    this.Q("sign-in").style.display.value == DisplayStyle.Flex;
                ShowPage();
                if (pending) RefreshRequested?.Invoke();
            }
        }

        // Joining the room the player is in goes back to it.
        private void JoinOrReturn()
        {
            if (room != null && Selected is { } listed && (roomKey != null
                    ? listed.Key == roomKey
                    : listed.Name == room.GameName && listed.Host == room.HostName))
                PresentRoom(true);
            else OutOfRoom(JoinSelected);
        }

        // A c3:// link's room, as Join or Watch on its row would open it; a
        // room the list does not hold (null), or one the link cannot open
        // now, says why.
        public void OpenLinked(C3MultiplayerRoom? listed, bool watch)
        {
            if (listed == null)
            {
                ShowStatus(text.Key("ui.multiplayer.link_no_room",
                    "The link's room is not listed: it has closed, or the link is wrong."));
                return;
            }

            if (room != null && roomKey == listed.Key)
            {
                PresentRoom(true);
                return;
            }
            int row = listed.Key.Length == 0 ? -1 : this.listed.FindIndex(shown => shown.Key == listed.Key);
            if (row >= 0) table.Select(row);
            if (listed.BuildRefused || listed.OtherBuild != null && listed.Incompatible)
            {
                ShowStatus(OtherBuildText(listed));
                return;
            }
            if (watch ? !listed.Watchable : !listed.Joinable)
            {
                ShowStatus(watch
                    ? text.Key("ui.multiplayer.link_cannot_watch", "This room's match cannot be watched now.")
                    : text.Key("ui.multiplayer.link_cannot_join", "This room cannot be joined now."));
                return;
            }
            OutOfRoom(() =>
            {
                if (watch) Watch(listed);
                else Join(listed);
            });
        }

        // Another room, or none: the player leaves the current room first, and
        // the action goes on once it is gone (CloseRoom). leaves: the action
        // itself leaves it.
        private void OutOfRoom(Action action, bool leaves = false)
        {
            if (room == null)
            {
                action();
                return;
            }

            if (leaving != null) return;
            var dialog = new C3ConfirmDialog("@customgame.btn.leaveroom", "@ui.multiplayer.leave_room_first",
                "@customgame.btn.leaveroom", "@btn.cancel");
            leaving = dialog;
            dialog.Cancelled += CloseLeaving;
            dialog.Confirmed += () =>
            {
                CloseLeaving();
                // A room that ended meanwhile needs no leaving.
                if (leaves || room == null)
                {
                    action();
                    return;
                }

                afterLeaving = action;
                room.Leave();
            };
            dialog.Open(this);
        }
        public event Action? SettingsRequested;
        public event Action? AddonsRequested;
        public event Action? RefreshRequested;

        private void ConfirmSignOut()
        {
            if (signingOut != null) return;
            var confirm = new C3ConfirmDialog("@ui.multiplayer.sign_out", "@ui.multiplayer.sign_out_confirm",
                "@ui.multiplayer.sign_out", "@btn.cancel") { name = "sign-out-confirm" };
            signingOut = confirm;
            void Close()
            {
                confirm.RemoveFromHierarchy();
                signingOut = null;
            }
            confirm.Cancelled += Close;
            confirm.Confirmed += () =>
            {
                Close();
                SignOutRequested?.Invoke();
            };
            confirm.Open(this);
        }

        // The mode the player switched to; the owner starts listing its rooms.
        public event Action<C3MultiplayerMode>? ModeChanged;

        // Game name, password (empty: an open room).
        public event Action<string, string>? CreateRequested;

        // The room and the password the player gave (empty when none is asked).
        public event Action<C3MultiplayerRoom, string>? JoinRequested;

        // A started watchable room and the password the spectator gave (empty when none is asked).
        public event Action<C3MultiplayerRoom, string>? WatchRequested;

        // Address, port, password.
        public event Action<string, ushort, string>? JoinAddressRequested;

        // A global chat line.
        public event Action<string>? ChatSubmitted;

        // Create Game's suggestion.
        public string DefaultGameName { get; set; } = string.Empty;
        public IReadOnlyList<C3MultiplayerRoom> VisibleRooms => listed;
        public C3MultiplayerMode Mode => mode;
        internal bool ShowVersionColumn => mode == C3MultiplayerMode.Online && showVersionColumn;

        private C3ControlsRoot Host => GetFirstAncestorOfType<C3ControlsRoot>()
            ?? throw new InvalidOperationException("The multiplayer screen needs a C3ControlsRoot.");

        private C3MultiplayerRoom? Selected => table.selectedIndex >= 0 && table.selectedIndex < listed.Count
            ? listed[table.selectedIndex]
            : null;

        public void ShowRooms(IReadOnlyList<C3MultiplayerRoom> value)
        {
            if (this.Q("connecting").style.display.value == DisplayStyle.Flex) ShowPage();
            rooms = value;
            Refresh();
        }

        public void ShowUsers(IReadOnlyList<C3MultiplayerUser> users) => community.ShowUsers(users);

        // The room the player is in, in the window's place, until the menu
        // opens a new screen. Its own close button would only leave it.
        public void ShowRoom(C3LobbyRoomScreen value, string? key)
        {
            CloseLeaving();
            afterLeaving = null;
            roomKey = key;
            CloseOverlay();
            notice.Show(string.Empty);
            room?.RemoveFromHierarchy();
            room = value;
            // Leaving is the room's Leave button and the card's: Escape never leaves.
            C3Modal roomWindow = room.Q<C3Modal>("window");
            roomWindow.ShowClose = false;
            roomWindow.CanDismiss = () => false;
            room.WidthFitted += Fit;
            workspace.Add(room);
            PresentRoom(true);
        }

        // The room is gone: the room list stays, and what the player left it for goes on.
        public void CloseRoom()
        {
            if (room == null) return;
            // A room that ends on its own takes the question about leaving it along.
            CloseLeaving();
            room?.RemoveFromHierarchy();
            room = null;
            roomKey = null;
            ShowPage();
            Action? next = afterLeaving;
            afterLeaving = null;
            next?.Invoke();
        }

        private void CloseLeaving()
        {
            leaving?.RemoveFromHierarchy();
            leaving = null;
        }

        // The room, or the room list with the room card in the nav panel.
        private void PresentRoom(bool shown)
        {
            this.Q("connecting").style.display = DisplayStyle.None;
            this.Q("sign-in").style.display = DisplayStyle.None;
            roomShown = shown && room != null;
            if (room != null) room.style.display = roomShown ? DisplayStyle.Flex : DisplayStyle.None;
            window.style.display = roomShown ? DisplayStyle.None : DisplayStyle.Flex;
            this.Q("room-card").style.visibility = room != null ? Visibility.Visible : Visibility.Hidden;
            this.Q<C3Button>("return-room").Checked = roomShown;
            this.Q<Label>("room-name").text = room?.GameName ?? string.Empty;
            this.Q<C3Button>("current-mode").Checked = true;
            this.Q<C3Button>("switch-mode").Checked = false;
            Fit();
        }

        internal C3OnlineCommunity Community => community;
        internal C3ChatMenu Moderation => community.Moderation;
        internal bool ChatExpanded => community.Expanded;
        internal event Action ChatCollapsed
        {
            add => community.Collapsed += value;
            remove => community.Collapsed -= value;
        }

        internal void DeleteChat(long id) => community.DeleteMessage(id);
        internal void AddChat(C3CommunityMessage line, bool notify) => community.AddMessage(line, notify);

        public void AddChat(string sender, string text, long at = 0, bool notify = false, bool markdown = false,
            bool announcement = false, long messageId = 0, string? accountId = null) =>
            community.AddMessage(sender, text, at, notify, markdown, announcement, messageId, accountId);
        public void AddChatNotice(Func<string> message) => community.AddNotice(message);
        public void AddChatNotice(string markdown) => community.AddNotice(markdown);
        // A transcript replaces the shown one.
        public void SetChat(IEnumerable<C3CommunityMessage> messages) => community.SetMessages(messages);

        // A build without online play browses the LAN only.
        public void BrowseLanOnly() => this.Q<C3Button>("switch-mode").style.display = DisplayStyle.None;

        public void ShowStatus(string text, string? details = null)
        {
            if (this.Q("connecting").style.display.value == DisplayStyle.Flex) ShowPage();
            notice.Show(text, details);
        }

        public void ShowProgress(string text) => ShowConnectionState(text, retry: false);

        internal void ShowOfflineChat(IEnumerable<C3CommunityMessage> messages)
        {
            communitySlot.style.display = DisplayStyle.Flex;
            community.SetMessages(messages);
        }

        // Entering a room: a progress paper over the list, which stays as it
        // is (a list update must not swap it back in), until ShowRoom.
        public void ShowEntering(string text, Action? cancel = null) => notice.Show(text, progress: true, cancel: cancel);

        public void ShowConnectionError(string text) => ShowConnectionState(text, retry: true);

        private void ShowConnectionState(string text, bool retry)
        {
            ShowPage();
            notice.Hide();
            foreach (VisualElement part in new[] { this.Q("heading"), this.Q("filters"), table, this.Q("bottom-bar"), communitySlot })
                part.style.display = DisplayStyle.None;
            window.style.display = DisplayStyle.None;
            this.Q("connecting").style.display = DisplayStyle.Flex;
            C3UiText.Literal(this.Q<Label>("connection-message"), text);
            this.Q("connection-retry").style.display = retry ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private C3Select Filter(string name, string first, IEnumerable<string> choices)
        {
            C3Select select = this.Q<C3Select>(name);
            select.choices = new[] { first }.Concat(choices).ToList();
            select.SetValueWithoutNotify(first);
            select.RegisterValueChangedCallback(_ => Refresh());
            return select;
        }

        private void Localize()
        {
            this.Q<C3Button>("current-mode").Caption = mode == C3MultiplayerMode.Online ? "@ui.multiplayer.online" : "@ui.multiplayer.title";
            this.Q<C3Button>("switch-mode").Caption = mode == C3MultiplayerMode.Online ? "@ui.multiplayer.title" : "@ui.multiplayer.online";
            window.Title = mode == C3MultiplayerMode.Lan
                ? "@ui.multiplayer.title"
                : "@menu.btn.multiplayer";
            C3UiText.Apply(hideFull.labelElement, "@ui.multiplayer.hide_full", text);
            C3UiText.Apply(hidePassword.labelElement, "@ui.multiplayer.hide_password", text);
            search.Q<TextField>().textEdition.placeholder = text.Translate("@ui.multiplayer.search");
            community.Localize();
            ShowCounts();
        }

        private void ShowCounts()
        {
            this.Q<Label>("rooms-shown").text = text.Key("ui.multiplayer.rooms_shown", "%shown% of %total% rooms shown")
                .Replace("%shown%", listed.Count.ToString()).Replace("%total%", rooms.Count.ToString());
            community.ShowRoomCount(rooms.Count);
        }

        private void PreferencesChanged()
        {
            Localize();
            Fit();
        }

        private void Refresh()
        {
            C3MultiplayerRoom? selected = Selected;
            string query = search.value.Trim();
            bool settingsFiltered = mapType.index > 0 || size.index > 0 || resources.index > 0 || peace.index > 0;
            listed = rooms.Where(room =>
                (!room.Incompatible || !settingsFiltered) &&
                (mapType.index <= 0 || mapType.value == C3MatchChoices.Label(presets, room.Map, C3MatchChoices.TerrainType)) &&
                (size.index <= 0 || size.value == C3MatchChoices.Label(presets, room.Map, C3MatchChoices.MapSize)) &&
                (resources.index <= 0 || Chosen(presets.Resources, resources, room.Resources)) &&
                (peace.index <= 0 || Chosen(presets.PeaceTimes, peace, room.PeaceTime)) &&
                (playerCount.index <= 0 || room.Players == playerCount.index) &&
                (!hideFull.value || !room.Full || room.Watchable) &&
                (!hidePassword.value || !room.Password) &&
                (room.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 text.StreamerNames.Display(room.Host, process.Settings.Current).Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
            var columns = new List<C3TableColumn<C3MultiplayerRoom>>
            {
                new(() => new C3LocalizedLabel("@ui.multiplayer.room"), 216, RoomCell),
                new(() => new C3LocalizedLabel("@ui.lobby.host"), 176, HostCell),
                new(SettingsHeading, 510, SettingsCell),
                new(() => new C3LocalizedLabel("@internet.pass"), 84, PasswordCell) { Stretch = false },
                new(() => new C3LocalizedLabel("@internet.players"), 72,
                    room => Centered($"{room.Players}/{room.Capacity}")) { Stretch = false }
            };
            if (mode == C3MultiplayerMode.Lan)
                columns.Add(new C3TableColumn<C3MultiplayerRoom>(() => new C3LocalizedLabel("@internet.ping"), 62, PingCell)
                    { Stretch = false, Divider = false, JoinsSkin = true });
            else if (showVersionColumn)
                columns.Add(new C3TableColumn<C3MultiplayerRoom>(() => new C3LocalizedLabel("@ui.multiplayer.game_version"), 156, VersionCell)
                    { Stretch = false, Divider = false, JoinsSkin = true });
            table.SetRows(listed, columns.ToArray());
            for (int i = 0; i < listed.Count; i++)
            {
                string tip = RoomTooltip(listed[i]);
                if (tip.Length != 0) table.Rows.ElementAt(i).tooltip = tip;
            }
            int index = selected == null ? -1 : listed.FindIndex(room => room.Key == selected.Key);
            if (index >= 0) table.Select(index);
            ShowJoinable();
            ShowCounts();
        }

        private string RoomName(C3MultiplayerRoom room)
        {
            string name = room.Name;
            if (room.Cheats) name += " [" + text.Key("ui.cheats.title", "Cheats") + "]";
            // Settings it cannot read, or another game version: one mark.
            if (room.Incompatible || room.OtherBuild != null)
                name += " [" + text.Key("ui.multiplayer.incompatible", "Incompatible") + "]";
            // One status: the host away, in game, full, or an open lobby.
            string status = room.HostReconnecting ? text.Key("ui.multiplayer.host_reconnecting", "Host reconnecting")
                : room.Started ? text.Key("ui.multiplayer.in_game", "In game")
                : room.Full ? text.Key("ui.multiplayer.full", "Full")
                : text.Key("ui.multiplayer.in_lobby", "In lobby");
            return name + " [" + status + "]";
        }

        private void ShowJoinable()
        {
            join.SetEnabled(Selected is { Joinable: true });
            watch.SetEnabled(Selected is { Watchable: true });
        }

        // Why the selected room cannot be joined; null when it can.
        internal string? JoinBlock(C3MultiplayerRoom room) =>
            room.Joinable ? null
            : room.BuildRefused || room.OtherBuild != null && room.Incompatible ? OtherBuildText(room)
            : room.Incompatible ? text.Key("ui.multiplayer.incompatible", "Incompatible")
            : room.HostReconnecting ? text.Key("ui.multiplayer.join_blocked.host_away", "The host is away. Wait until they are back.")
            : room.Started ? text.Key("ui.multiplayer.join_blocked.started", "The match has already started.")
            : text.Key("ui.lobby.rejected.full", "The room is full.");

        // Why the selected room cannot be watched; null when it can.
        internal string? WatchBlock(C3MultiplayerRoom room) =>
            room.Watchable ? null
            : room.BuildRefused || room.OtherBuild != null && room.Incompatible ? OtherBuildText(room)
            : room.Incompatible ? text.Key("ui.multiplayer.incompatible", "Incompatible")
            : room.HostReconnecting ? text.Key("ui.multiplayer.join_blocked.host_away", "The host is away. Wait until they are back.")
            : !room.Started ? text.Key("ui.multiplayer.watch_blocked.not_started", "Wait until the match starts.")
            : text.Key("ui.multiplayer.watch_blocked.disabled", "This match does not allow external spectators.");

        // Another protocol's room, a Production room's game version (when the
        // version column is hidden), and a hosted room's required addons name
        // themselves on hover.
        private VisualElement RoomCell(C3MultiplayerRoom room)
        {
            var label = new C3LocalizedLabel(RoomName(room));
            string tip = RoomTooltip(room);
            if (tip.Length != 0) label.tooltip = tip;
            return label;
        }

        internal string RoomTooltip(C3MultiplayerRoom room)
        {
            var lines = new List<string>();
            if (room.OtherBuild != null) lines.Add(OtherBuildText(room));
            else if (!ShowVersionColumn && room.Version.Length != 0)
                lines.Add($"{text.Key("ui.multiplayer.game_version", "Game version")}: {room.Version}");
            if (room.RequiredAddons.Count != 0)
                lines.Add(text.Key("ui.multiplayer.required_addons", "Required addons: %addons%")
                    .Replace("%addons%", string.Join(", ", room.RequiredAddons)));
            return lines.Count != 0 ? string.Join("\n", lines) : string.Empty;
        }

        internal string OtherBuildText(C3MultiplayerRoom room)
        {
            string version = room.Version.Length != 0 ? room.Version : (room.OtherBuild ?? string.Empty);
            string text = this.text.Key("ui.multiplayer.other_version",
                    "This room runs a different game version (%version%).")
                .Replace("%version%", version);
            return room.BuildRefused
                ? text + " " + this.text.Key("ui.multiplayer.other_version_refused", "This game version cannot join it.")
                : text;
        }

        private static Label Centered(string text)
        {
            var label = new Label(text);
            label.AddToClassList("c3-multiplayer-centered");
            return label;
        }

        internal C3Image Flag(int color)
        {
            var flag = new C3Image
            {
                Source = "hud-material://customgame.flag.2",
                BackgroundSize = C3BackgroundSize.Stretch,
                Tint = C3Objects.C3PlayerColors.FlagOf(process, color)
            };
            flag.AddToClassList("c3-multiplayer-flag");
            return flag;
        }

        private VisualElement HostCell(C3MultiplayerRoom room)
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            row.AddToClassList("c3-multiplayer-host");
            row.Add(Flag(room.HostColor));
            row.Add(new Label(text.StreamerNames.Display(room.Host, process.Settings.Current)) { enableRichText = false });
            return row;
        }

        private static VisualElement PasswordCell(C3MultiplayerRoom room)
        {
            var cell = new C3Flex { Align = C3FlexAlign.Center, Justify = C3FlexJustify.Center };
            if (room.Password)
            {
                var gate = new C3Image
                {
                    Source = "hud-material://icons.control.gateclose",
                    BackgroundSize = C3BackgroundSize.Contain,
                    BackgroundPosition = new Vector2(0.5f, 0.5f)
                };
                gate.style.width = 24;
                gate.style.height = 24;
                cell.Add(gate);
            }

            return cell;
        }

        // A measured ping, green when it is low.
        private static VisualElement PingCell(C3MultiplayerRoom room)
        {
            if (room.Ping is not { } ping) return Centered(string.Empty);
            Label label = Centered(ping.ToString());
            label.AddToClassList(ping < 60 ? "c3-multiplayer-ping-good" : "c3-multiplayer-ping-slow");
            return label;
        }

        private static VisualElement VersionCell(C3MultiplayerRoom room)
        {
            string version = room.Version.Length != 0 ? room.Version : (room.OtherBuild ?? string.Empty);
            Label label = Centered(version);
            if (version.Length != 0) label.tooltip = version;
            return label;
        }

        private static VisualElement SettingsHeading() => SettingsRow(new[]
        {
            "@customgame.text.terraintype", "@map.size", "@endgamestatistics.resources", "@randommap.settings.peacetime"
        });

        // What a map filter lists: the labels the generators' fields of
        // that id give their values, a label once.
        private IEnumerable<string> MapChoices(string field) => presets.Generators
            .SelectMany(generator => generator.Find(field)?.Values ?? Array.Empty<C3SettingChoice>()).Select(value => value.Label).Distinct();

        // Whether a filter's chosen row is the room's value.
        private static bool Chosen<T>(C3PresetList<T> list, C3Select filter, string value) where T : C3MatchPreset =>
            filter.index - 1 < list.Count && list.Find(value) == list.Rows[filter.index - 1];

        private VisualElement SettingsCell(C3MultiplayerRoom room) => room.Incompatible
            ? SettingsRow(Array.Empty<string>())
            : SettingsRow(new[]
            {
                C3MatchChoices.Label(presets, room.Map, C3MatchChoices.TerrainType),
                C3MatchChoices.Label(presets, room.Map, C3MatchChoices.MapSize),
                C3MatchChoices.Label(presets.Resources, room.Resources), C3MatchChoices.Label(presets.PeaceTimes, room.PeaceTime)
            });

        private static VisualElement SettingsRow(string[] values)
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Gap = C3Space.Gap, Align = C3FlexAlign.Center };
            row.AddToClassList("c3-multiplayer-settings-cell");
            // Sized for the longest English and Ukrainian values; they share
            // the column's slack and ellipsize when it runs short.
            int[] widths = { 154, 106, 90, 102 };
            for (int i = 0; i < values.Length; i++)
            {
                var label = new C3LocalizedLabel(values[i]);
                label.style.flexBasis = widths[i];
                label.style.flexGrow = 1;
                row.Add(label);
            }

            return row;
        }

        // The old room's window fits its content: the workspace centres it.
        private void Fit() => sidebar.WindowWidth = roomShown ? room?.FittedWidth : null;

        // The window and the chat at the 1920x1080 design's scale.
        private void Arrange(float scale, Vector2 windowSize)
        {
            window.DesignSize = windowSize;
            if (room?.Q<C3Modal>("window") is { } roomWindow)
                roomWindow.DesignSize = new Vector2(room.FittedWidth ?? windowSize.x, windowSize.y);
            foreach (C3Image art in this.Query<C3Image>(className: "c3-multiplayer-portrait-art").ToList())
                art.style.width = contentRect.height * 1920f / 1024;
            communitySlot.style.left = (contentRect.width - ChatWidth * scale) / 2;
            communitySlot.style.scale = new Scale(new Vector2(scale, scale));
        }

        public void SwitchMode(C3MultiplayerMode value)
        {
            CloseOverlay();
            notice.Show(string.Empty);
            bool changed = mode != value;
            mode = value;
            PresentAccount();
            bool online = mode == C3MultiplayerMode.Online;
            communitySlot.style.display = online ? DisplayStyle.Flex : DisplayStyle.None;
            // C3Flex resolves visible children after UI Toolkit applies display changes.
            schedule.Execute(() => this.Q<C3Flex>("nav-buttons").Gap = C3Space.Block);
            this.Q("refresh").style.display = online ? DisplayStyle.None : DisplayStyle.Flex;
            this.Q("join-ip").style.display = online ? DisplayStyle.None : DisplayStyle.Flex;
            rooms = Array.Empty<C3MultiplayerRoom>();
            ShowStatus(string.Empty);
            ShowPage();
            Refresh();
            Fit();
            if (changed) ModeChanged?.Invoke(mode);
        }

        // The player chose to sign in: the owner opens the coordinator's page.
        public event Action? SignInRequested;

        // Open the sign-in page in the browser again.
        public event Action? SignInReopenRequested;

        public event Action? SignInCancelled;
        public event Action? SignOutRequested;
        public event Action? AccountRequested;

        public string? AccountNickname
        {
            set
            {
                accountNickname = value;
                C3UiText.Literal(this.Q<C3Button>("account").Q<Label>("caption"), text.StreamerNames.Display(value ?? string.Empty, process.Settings.Current));
                PresentAccount();
            }
        }

        private void PresentAccount()
        {
            bool online = signedIn && mode == C3MultiplayerMode.Online;
            community.AccountNickname = online ? accountNickname : null;
            this.Q("account").style.display = online && !string.IsNullOrEmpty(accountNickname)
                ? DisplayStyle.Flex : DisplayStyle.None;
            this.Q("sign-out").style.display = online ? DisplayStyle.Flex : DisplayStyle.None;
        }

        // Sign out shows while a session for the coordinator is kept.
        public bool SignedIn
        {
            set
            {
                signedIn = value;
                if (!value) AccountNickname = null;
                PresentAccount();
                schedule.Execute(() => this.Q<C3Flex>("nav-buttons").Gap = C3Space.Block);
            }
        }

        // The coordinator's own sign-in text in Markdown, in place of the built-in one.
        public string? SignInText { get; set; }

        public bool AccountSetupPending { get; set; }

        // The coordinator's sign-in image over the text; null leaves no room for one.
        public void ShowSignInArt(Texture2D? art)
        {
            Image image = this.Q<Image>("sign-in-art");
            image.image = art;
            image.style.display = art == null ? DisplayStyle.None : DisplayStyle.Flex;
            if (art != null) image.style.height = Mathf.Min(SignInArtHeight, SignInArtWidth * art.height / (float)art.width);
        }

        private const float SignInArtWidth = 576;
        private const float SignInArtHeight = 324;

        // The coordinator requires signing in: the sign-in view takes the
        // rooms' place. error: why the last try failed.
        public void ShowSignIn(string? error = null) => PresentSignIn(waiting: false, error, null);

        // The browser is open; the game waits for the player to finish there.
        // userCode: the device code the browser asks the player to match.
        public void ShowSignInWaiting(string? userCode = null) => PresentSignIn(waiting: true, null, userCode);

        public void HideSignIn() => ShowPage();

        private void PresentSignIn(bool waiting, string? error, string? userCode)
        {
            ShowPage();
            foreach (VisualElement part in new[] { this.Q("heading"), this.Q("filters"), table, this.Q("bottom-bar") })
                part.style.display = DisplayStyle.None;
            window.style.display = DisplayStyle.None;
            this.Q("sign-in").style.display = DisplayStyle.Flex;
            // No chat for a player the coordinator has not let in.
            communitySlot.style.display = DisplayStyle.None;
            Label message = this.Q<Label>("sign-in-message");
            if (AccountSetupPending)
                message.text = C3TextMarkup.Escape(waiting
                    ? text.Key("ui.multiplayer.setup_waiting", "Finish account setup in your browser, then return to the game.")
                    : text.Key("ui.multiplayer.setup_required", "Choose and confirm your account nickname in the browser before playing online."));
            else if (!waiting && SignInText != null)
                message.text = C3TextMarkup.Markdown(SignInText, C3TextColors.InkLink);
            else
                message.text = C3TextMarkup.Escape(waiting
                    ? text.Key("ui.multiplayer.sign_in_waiting", "Finish signing in in your browser, then return to the game.")
                    : text.Key("ui.multiplayer.sign_in_required", "This server requires signing in."));
            this.Q<C3Button>("sign-in-start").Caption = AccountSetupPending
                ? "@ui.multiplayer.setup_continue" : "@ui.multiplayer.sign_in";
            Label code = this.Q<Label>("sign-in-code");
            // In groups of four, as 5BW5 6B4B.
            code.text = userCode == null ? string.Empty
                : System.Text.RegularExpressions.Regex.Replace(userCode, ".{4}(?!$)", "$0 ");
            code.style.display = userCode == null ? DisplayStyle.None : DisplayStyle.Flex;
            Label failure = this.Q<Label>("sign-in-error");
            failure.text = error ?? string.Empty;
            failure.style.display = error == null ? DisplayStyle.None : DisplayStyle.Flex;
            this.Q("sign-in-start").style.display = waiting ? DisplayStyle.None : DisplayStyle.Flex;
            this.Q("sign-in-waiting").style.display = waiting ? DisplayStyle.Flex : DisplayStyle.None;
            schedule.Execute(() => this.Q<C3Flex>("sign-in-layout").Gap = C3Space.Block);
        }

        private void ShowPage()
        {
            CloseOverlay();
            this.Q<C3Button>("current-mode").Checked = true;
            PresentRoom(false);
            foreach (VisualElement part in new[] { this.Q("heading"), this.Q("filters"), table, this.Q("bottom-bar") })
                part.style.display = DisplayStyle.Flex;
            communitySlot.style.display = mode == C3MultiplayerMode.Online ? DisplayStyle.Flex : DisplayStyle.None;
            schedule.Execute(() => this.Q<C3Flex>("main").Gap = C3Space.Gap);
            Localize();
            Fit();
        }
    }
}
