// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3MapGenerator;
using C3Presentation;
using C3Runtime;
using C3UI.Screens.UnitControl;
using C3UI.Controls;
using C3UI.Controls.Hud;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Menu;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Lobby
{
    // The LAN room as the host or a joiner sees it. A
    // view only: it renders room snapshots and raises what the player asks
    // for. Provisional layout from the original's online custom game: one
    // Player select per seat shows the player in it (with Kick and Closed
    // for the host) or, for an empty seat, the seat's kind; a seated
    // player's Nation select also offers Spectator (bAddSpectator). An empty
    // Open seat is an absent player: no nation, team or colour.
    public sealed class C3LobbyRoomScreen : C3Screen, IDisposable
    {
        // An empty seat's kinds in list order: Open, the room's bot types,
        // Closed. Open and Spectator have no original text outside English and
        // are ours.
        private const string OpenChoice = "@ui.lobby.seat.open";
        private const string SpectatorChoice = "@ui.lobby.seat.spectator";
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] TeamChoices = { "-", "1", "2", "3", "4", "5", "6", "7", "8" };

        // The nations the room's rules offer.
        private IReadOnlyList<C3Nation> Nations => C3PlayableNations.Of(process.Install, room!.Rules);
        // The nations the seats' selects were built with.
        private string shownNations = string.Empty;

        // Random, Spectator for a seated player, then the nations.
        private List<string> NationChoices(C3LobbySeat seat)
        {
            List<string> choices = C3CustomGamePlayerSlot.NationChoices(Nations);
            if (seat.HasPlayer) choices.Insert(1, SpectatorChoice);
            return choices;
        }

        private string NationText(string choice) =>
            Nations.Any(nation => nation.Id == choice) ? text.Country(choice) : text.Translate(choice);
        // gui.txt customgame.kick and customgame.closed.
        private const string KickChoice = "@customgame.kick";
        private const string ClosedChoice = "@customgame.closed";
        private const string MakeHostChoice = "@ui.lobby.make_host";
        // An empty seat of a save: the player plays it instead of its own.
        private const string TakeChoice = "@ui.lobby.seat.take";
        // A save's country given to a room player: this prefix and its id.
        private const string PlayerChoice = "player:";
        private const string SavedNationChoice = "saved-nation";
        private enum PlayerAction { Kick, Close, MakeHost }

        // The room is this player's own: it closes the room and kicks. A hosted
        // room's controller has the host's say without that (Controls).
        private readonly bool ownsRoom;
        private bool controls;
        // An online room's host, or a hosted room's controller (Controls), may
        // hand the room to another player.
        private readonly bool handsHost;
        private C3ConfirmDialog? confirmation;
        // The layout follows the NewUI setting: a change rebuilds it in place.
        private bool expandedLayout;
        private C3Modal window = null!;
        private C3Table seats = null!;
        private readonly C3ScreenNotice notice;
        private C3HudChat chat = null!;
        private C3Input chatInput = null!;
        private C3Button start = null!;
        private Label downloadProgress = null!;
        private C3MatchSettingsPanel settings = null!;
        private C3PresetLoadException? authorityPresetFailure;
        private C3SavePicker savePicker = null!;
        private readonly List<VisualElement> layout = new();
        private readonly Func<MapParameters, Task<GeneratedMap>> generateMap;
        private readonly Func<GeneratedMap, CancellationToken, Task<Texture2D>> createPreview;
        private readonly bool closesRoom;
        private readonly C3Process process;
        private readonly C3UiText text;
        // Every settings panel this screen builds draws its seeds from one sequence.
        private readonly System.Random seeds;
        private C3LobbyStartBlock startBlock;
        private readonly C3Tooltip startTooltip = new();
        // The old layout window's width fitted to its content, in design
        // pixels; null for the expanded layout, which takes its host's.
        public float? FittedWidth { get; private set; }
        public event Action? WidthFitted;
        private IDisposable? startHintBinding;
        private string startHint = string.Empty;
        private C3LobbySnapshot? room;
        // The settings this room's controller changed, until a room state
        // answers them, and the room's settings before the first of them: a
        // room state that still holds those was built before the server took
        // the change.
        private (C3LobbyMap Map, C3MatchRules Rules, C3LobbyMap WasMap, C3MatchRules WasRules)? ownSettings;
        // The server's last acknowledged rules followed by the edits sent
        // after them. A map reply can carry an earlier set of rules.
        private readonly List<C3MatchRules> pendingRules = new();
        // A restore uses the server's options. Keep sending the requested
        // map with rule edits until a new map comes back or the player
        // changes the map again.
        private (C3LobbyMap Map, C3LobbyMap Displayed, C3LobbyMap Before)? mapRestore;
        private int self;
        private bool shownControls;
        // The save's minimap terrain and players, and the preview drawn over
        // it.
        private byte[]? terrainImage;
        private Texture2D? terrain;
        private C3MatchMeta? terrainMeta;
        private C3MinimapElement? savePreview;
        private (C3SavePreview? Seen, C3MapPreview Mode) savePreviewShown;
        private C3SaveView? saveView;
        private bool disposed;
        // Each proposal line's Apply and Decline and what the proposal would
        // change when it came (null: nothing the host could pick).
        private readonly List<(C3LobbyProposal Proposal, C3HudChat.ActionNotice Notice, (string Value, int Occupant)? State)> proposals = new();
        // Restrictions and pool proposals that came while the room's presets
        // loaded, settled or not, and the sender as each line names it.
        private readonly List<(C3LobbyProposal Proposal, C3HudChat.ActionNotice Notice, string Name, PoolFacts? Pool)> earlyRulesLines = new();

        // closesRoom: the host's leaving ends the room (LAN); an online
        // host's room goes on without it. handsHost: the host, or a hosted
        // room's controller, may make another player the host (HostRequested).
        // roomMap: the room's map as its server generated it (C3RoomPreview),
        // which this screen only renders; a screen without a room generates.
        public C3LobbyRoomScreen(C3Process process, C3UiText text, string gameRoot, bool isHost, C3LobbyMap map, C3MatchRules rules,
            bool closesRoom = true, bool handsHost = false, Func<MapParameters, Task<GeneratedMap>>? roomMap = null,
            System.Random? seeds = null) : this(process, text, gameRoot, isHost, map, new RoomRules { Value = rules }, closesRoom,
            handsHost, roomMap, seeds) { }

        // The rules the room has now, which its map is made and drawn with:
        // the room's addons change after the screen opens.
        private sealed class RoomRules
        {
            public C3MatchRules Value;
        }

        private readonly RoomRules? roomRules;
        private readonly C3ChatMenu playerMenu = new();

        private C3LobbyRoomScreen(C3Process process, C3UiText text, string gameRoot, bool isHost, C3LobbyMap map, RoomRules rules,
            bool closesRoom, bool handsHost, Func<MapParameters, Task<GeneratedMap>>? roomMap, System.Random? seeds) : this(
            process,
            text,
            roomMap ?? (parameters => Task.Run(() => C3MapGeneration.Generate(process.Install, rules.Value, parameters))),
            // The preview draws with the addons the map is made with.
            (generated, token) => C3GeneratedMapPreview.CreateAsync(process, gameRoot, generated, token,
                C3MatchAddons.Set(process.Install, rules.Value)),
            isHost, map, rules.Value, closesRoom, handsHost, seeds) => roomRules = rules;

        internal C3LobbyRoomScreen(
            C3Process process,
            C3UiText text,
            Func<MapParameters, Task<GeneratedMap>> generateMap,
            Func<GeneratedMap, CancellationToken, Task<Texture2D>> createPreview,
            bool isHost,
            C3LobbyMap map,
            C3MatchRules rules,
            bool closesRoom = true,
            bool handsHost = false,
            System.Random? seeds = null)
        {
            this.process = process;
            this.text = text;
            this.seeds = seeds ?? new System.Random();
            ownsRoom = isHost;
            this.handsHost = handsHost;
            this.generateMap = generateMap;
            this.createPreview = createPreview;
            this.closesRoom = closesRoom;
            controls = isHost;
            AddToClassList("c3-custom-game");
            AddToClassList("c3-lobby-room");
            PrimaryControl = "chat-input";
            notice = new C3ScreenNotice(this);
            Build(map, rules);
            RegisterCallback<AttachToPanelEvent>(_ => process.Settings.Changed += OnSettingsChanged);
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                process.Settings.Changed -= OnSettingsChanged;
                playerMenu.Close();
            });
        }

        // Settings opened over the room may switch NewUI: the room takes the
        // other layout, keeping its chat, settings and seats.
        private void OnSettingsChanged()
        {
            if (disposed || process.Settings.Current.NewUI == expandedLayout) return;
            Build(settings.Map, settings.Rules);
            if (room is not { } shown) return;
            room = null;
            Show(shown, self, startBlock, saveView, authorityPresetFailure);
        }

        private void Build(C3LobbyMap map, C3MatchRules rules)
        {
            foreach (VisualElement part in layout) part.RemoveFromHierarchy();
            layout.Clear();
            if (settings != null)
            {
                HideConfirmation();
                startHintBinding?.Dispose();
                startHintBinding = null;
                settings.Dispose();
            }
            // The layout the room leaves, which the window size carries over from.
            bool wasExpanded = expandedLayout;
            expandedLayout = process.Settings.Current.NewUI;
            string name = expandedLayout ? "C3CustomGameV2" : "C3LobbyRoomScreen";
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>(name)
                ?? throw new InvalidOperationException(name + ".uxml is missing.");
            int first = childCount;
            template.CloneTree(this);
            for (int index = first; index < childCount; index++) layout.Add(this[index]);
            // The old layout's chat is its template's; the room keeps its own.
            C3HudChat? templateChat = this.Q<C3HudChat>("room-chat");
            if (chat == null)
            {
                chat = templateChat ?? new C3HudChat { name = "room-chat", Persistent = true };
                chat.HistoryLimit = 100;
                // Outside a match only the commands that need no match: /help.
                chat.Commands = C3CommandSet.Create(C3CommandSide.Client, "/", text.Key);
                chat.MessageSubmitted += (message, _) => ChatSubmitted?.Invoke(message);
            }
            if (templateChat == null) this.Q<VisualElement>("seat-column").Add(chat);
            else if (templateChat != chat)
            {
                VisualElement column = templateChat.parent;
                int at = column.IndexOf(templateChat);
                templateChat.RemoveFromHierarchy();
                column.Insert(at, chat);
            }
            C3Modal? previous = window;
            window = this.Q<C3Modal>("window");
            // Its host's say over the window, such as the multiplayer screen's
            // no close and no dismissal, carries over to the new layout.
            if (previous != null)
            {
                window.ShowClose = previous.ShowClose;
                window.CanDismiss = previous.CanDismiss;
                // The expanded layout's size is its host's; the old one fits
                // its own (FittedWidth, possibly none) and passes on nothing.
                if (wasExpanded) window.DesignSize = previous.DesignSize;
            }
            FittedWidth = null;
            // The old layout's window is as wide as its columns at their
            // natural widths: whatever the columns leave over, it drops.
            if (!expandedLayout)
            {
                // The map in the card is square: its metal is 4px wider than tall (C3Metal's padding).
                VisualElement card = this.Q("preview-frame");
                VisualElement columns = this.Q("columns"), seatColumn = this.Q("seat-column"), settingsColumn = this.Q("settings-column");
                card.RegisterCallback<GeometryChangedEvent>(_ =>
                {
                    card.style.width = card.layout.height + 4;
                    settingsColumn.style.width = card.layout.height + 4;
                });
                void FitColumns()
                {
                    float slack = columns.layout.width - (settingsColumn.layout.xMax - seatColumn.layout.xMin);
                    if (Mathf.Abs(slack) < 0.5f) return;
                    FittedWidth = window.DesignSize.x - slack;
                    window.DesignSize = new Vector2(FittedWidth.Value, window.DesignSize.y);
                    WidthFitted?.Invoke();
                }
                columns.RegisterCallback<GeometryChangedEvent>(_ => FitColumns());
                // The settings column widens with its map card inside an
                // unchanged row, which raises no event on the row.
                settingsColumn.RegisterCallback<GeometryChangedEvent>(_ => FitColumns());
            }
            WidthFitted?.Invoke();
            // The original's room title, not the room's name; the expanded
            // layout is Custom Game's, titled for it.
            window.SetTitleKey("menu.multiplayerroom", "Multiplayer Room");
            window.DismissRequested += () => LeaveRequested?.Invoke();
            seats = this.Q<C3Table>(expandedLayout ? "players" : "seats");
            // A new room's open seats and the Closed row after them fit
            // without a scrollbar; the chat below gives up the height. The
            // metal's 2px padding above and below the table counts.
            if (expandedLayout)
                seats.GetFirstAncestorOfType<C3Metal>()!.style.height = seats.HeightFor(C3LobbyState.OpenSeatsAtStart + 1) + 4;
            BindSeatPointers(seats);
            seats.Scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            seats.Scroll.verticalScrollerVisibility = ScrollerVisibility.Auto;
            if (chatInput != this.Q<C3Input>("chat-input"))
            {
                chatInput = this.Q<C3Input>("chat-input");
                chatInput.RegisterCallback<KeyDownEvent>(OnChatKey, TrickleDown.TrickleDown);
            }

            settings = new C3MatchSettingsPanel(process, text, this.Q<VisualElement>("settings-column"), generateMap, createPreview,
                map.Randkey0, map.Randkey1, 1, seeds: seeds, includeLocalGenerators: ownsRoom);
            settings.Apply(map, rules);
            settings.EnableDrawing(() => room?.Player(self) is { } me && SeatColour(room.Seats[me.Seat]) is { } colour
                    ? colour : Color.white,
                () => room?.Player(self) is { } me && room.Seats[me.Seat].Plays ? (self, room.Seats[me.Seat].Team) : (self, 0));
            settings.MapDrawn += (stroke, sequence, offset, points) => Drawn?.Invoke(stroke, sequence, offset, points);
            settings.MapPinged += point => Pinged?.Invoke(point);
            C3PresetLoadNotice.ReplaceChoices(this.Q("columns"), text, settings);
            settings.ReadOnly = !controls;
            settings.ShowTransfer(transfer);
            if (!ownsRoom) settings.RestoreRoomMapRequested += map =>
            {
                mapRestore = (map, settings.Map, room?.Map ?? settings.Map);
                MapRestoreRequested?.Invoke(map, settings.Rules);
            };
            settings.Changed += SettingsEdited;
            settings.Proposed += (option, choice) => OptionProposed?.Invoke(option, choice);
            settings.ContentProposed += content => ContentProposed?.Invoke(content);
            settings.NationPoolProposed += pool => NationPoolProposed?.Invoke(pool);
            settings.Pointed += (option, choice) => OptionPointed?.Invoke(option, choice);
            settings.AssignmentsChanged += assignments => AssignmentsChanged?.Invoke(assignments);
            // The room's own host loads a file, or a hosted room's controller,
            // whose server receives it (Controls).
            savePicker = new C3SavePicker(process, text, this, ownsRoom);
            savePicker.Shown = ownsRoom || controls;
            savePicker.Picked += (path, tick, asNewMatch) => SaveRequested?.Invoke(path, tick, asNewMatch);
            savePicker.RoomMatchPicked += (name, tick) => RoomMatchRequested?.Invoke(name, tick);

            start = this.Q<C3Button>("start-game");
            settings.PresetFailureChanged += RefreshStartAvailability;
            settings.PresetFailureChanged += () =>
            {
                if (!settings.PresetsPending) schedule.Execute(() =>
                {
                    if (disposed) return;
                    RefreshNationChoices();
                    RedrawRulesProposals();
                    RefreshProposals();
                    PresetsChanged?.Invoke();
                });
            };
            downloadProgress = this.Q<Label>("download-progress");
            start.SetCaptionKey("customgame.btn.startgame", "Start Game");
            start.clicked += () =>
            {
                if (controls)
                {
                    // The host's settings become the saved ones at the start,
                    // as Custom Game's do; a save's are its own.
                    if (room?.Save == null)
                        C3LastGameSettings.Save(process, settings.Map, settings.Rules, settings.PresetOf(C3PresetKind.Map),
                            settings.PresetOf(C3PresetKind.Match));
                    StartRequested?.Invoke();
                }
                // Not ready, ready, fully ready, and round again.
                else if (room?.Player(self) is { } me) ReadyRequested?.Invoke(!me.FullyReady, me.Ready && !me.FullyReady);
            };
            C3Button leave = this.Q<C3Button>(expandedLayout ? "back" : "leave");
            if (ownsRoom && closesRoom) leave.SetCaptionKey("customgame.btn.closeroom", "Close Room");
            else leave.SetCaptionKey("customgame.btn.leaveroom", "Leave Room");
            leave.clicked += () => LeaveRequested?.Invoke();
            RefreshStartAvailability();
        }

        public event Action? StartRequested;
        // Ready, and fully ready: a host's setting change keeps it.
        public event Action<bool, bool>? ReadyRequested;
        public event Action<int, C3Nation?>? NationRequested;
        public event Action<int, int>? TeamRequested;

        // Seat, colour: the next free colour after a flag click.
        public event Action<int, int>? ColourRequested;

        // The host sets an empty seat's kind: Closed takes it off the table,
        // anything else on the last (Closed) row adds it.
        // An AI seat's request carries the bot type id.
        public event Action<int, C3LobbySeatKind, string?>? SeatRequested;

        // A seated player (the own seat) plays or spectates; the host turns
        // other seats through SeatRequested.
        public event Action<bool>? SpectateRequested;
        public event Action<int, bool>? KickRequested;

        // The host confirmed making this player the host.
        public event Action<int>? HostRequested;
        public event Action? SettingsChanged;
        internal event Action<C3LobbyMap, C3MatchRules>? MapRestoreRequested;
        public event Action<IReadOnlyList<int>>? AssignmentsChanged;

        // The host picked a save to continue, by path, or the generated map (null).
        // A save's path and checkpoint (null: the last saved), or none.
        public event Action<string?, ulong?, bool>? SaveRequested;

        // A hosted room's controller picked one of its server's own matches
        // by file name, from a checkpoint (null: the last saved).
        public event Action<string, ulong?>? RoomMatchRequested;

        // The player plays this empty seat of the room's save instead of its own.
        public event Action<int>? TakeSeatRequested;

        // The host gives this seat's saved country to a room player.
        public event Action<int, int>? AssignRequested;

        // A joiner picked something only the host may change: a seat
        // detail (setting, seat index, value), or a room option by key and
        // value name.
        public event Action<C3LobbySetting, int, int>? Proposed;
        public event Action<string, string>? OptionProposed;
        // A member's whole draft of the restrictions or the nation pool.
        public event Action<C3MatchContentRules>? ContentProposed;
        public event Action<C3NationPool>? NationPoolProposed;

        // A middle click on an option's row: its key and the value it holds.
        public event Action<string, string>? OptionPointed;

        // A chunk of a line this player draws on the room's map or the
        // loading screen's, its points 0..1 of the map from its bottom left.
        public event Action<uint, uint, uint, Vector2[]>? Drawn;

        // A chunk of a line of this player's team from the room's host, in
        // the drawer's colour; this player's own is drawn as it grows.
        public void ShowDraw(int sender, int team, uint strokeId, uint offset, IReadOnlyList<Vector2> points)
        {
            if (sender == self) return;
            settings.Drawings?.Add(sender, team, strokeId, offset, points, DrawerColour(sender));
        }

        // A point this player pings on the room's map or the loading
        // screen's, 0..1 of the map from its bottom left.
        public event Action<Vector2>? Pinged;

        // A teammate's ping from the room's host, with the match's ping
        // sound; this player's own shows as it clicks.
        public void ShowPing(int sender, int team, Vector2 point)
        {
            if (sender == self || settings.Drawings == null) return;
            settings.Drawings.AddPing(sender, team, point, DrawerColour(sender));
            C3ControlsRoot.SessionOf(this)?.Ui.Sounds.PingReceived();
        }

        private Color DrawerColour(int sender) =>
            room?.Player(sender) is { } drawer && SeatColour(room.Seats[drawer.Seat]) is { } seat ? seat : Color.white;

        // The player clicked the empty box of a player who is not ready.
        public event Action<int>? NudgeRequested;

        internal Func<C3LobbyPlayer, Action?>? BlockPlayer { get; set; }

        internal void ClearPlayerBlocks()
        {
            playerMenu.Close();
            BlockPlayer = null;
        }

        internal void AddChatNotice(Func<string> message) => chat.AddNotice(message);

        public event Action<string>? ChatSubmitted;
        public event Action? LeaveRequested;

        // The host's map for outgoing settings; see SettingsChanged.
        public C3LobbyMap Map => mapRestore?.Map ?? settings.Map;
        public string GameName => room?.GameName ?? string.Empty;
        public string HostName => room?.Players.Where(player => player.IsHost).Select(player => player.Name).FirstOrDefault() ?? string.Empty;

        // The player leaves the room, as with its Leave button.
        public void Leave() => LeaveRequested?.Invoke();
        public C3MatchRules Rules => settings.Rules;
        internal C3MatchSettingsPanel SettingsPanel => settings;

        internal void SetGameSpeed(string speed)
        {
            settings.ApplyRules(Rules.WithGameSpeed(speed));
            SettingsEdited();
        }

        private void SettingsEdited()
        {
            if (mapRestore is { } restore && !settings.Map.Equals(restore.Displayed)) mapRestore = null;
            if (controls && room != null)
            {
                C3MatchRules rules = Rules;
                if (pendingRules.Count == 0 && !rules.Equals(room.Rules)) pendingRules.Add(room.Rules);
                if (pendingRules.Count != 0 && !rules.Equals(pendingRules[^1])) pendingRules.Add(rules);
                ownSettings = (Map, rules, ownSettings?.WasMap ?? room.Map, ownSettings?.WasRules ?? room.Rules);
            }
            SettingsChanged?.Invoke();
            RefreshProposals();
        }

        private C3MatchRules RulesToShow(C3MatchRules received)
        {
            if (pendingRules.Count == 0) return received;
            int acknowledged = pendingRules.IndexOf(received);
            if (acknowledged < 0 || acknowledged == pendingRules.Count - 1)
            {
                pendingRules.Clear();
                return received;
            }
            pendingRules.RemoveRange(0, acknowledged);
            return pendingRules[^1];
        }

        // The player controls a hosted room (C3LobbySnapshot.Host); Show the
        // room again after a change.
        public bool Controls
        {
            get => controls;
            set
            {
                if (controls == value) return;
                controls = value;
                ownSettings = null;
                mapRestore = null;
                pendingRules.Clear();
                settings.ReadOnly = !value;
                savePicker.Shown = ownsRoom || value;
                if (!value) ShowStartHint(string.Empty);
                RefreshProposals();
            }
        }

        // The host's pick could not be continued: back to the generated map.
        public void ResetSavePick() => savePicker.Reset();

        // A hosted room's own matches, which its controller may continue.
        public void SetRoomMatches(IReadOnlyList<C3MatchListing> matches) => savePicker.SetRoomMatches(matches);

        // preview: the save's minimap terrain and what this seat sees of it.
        public void Show(C3LobbySnapshot snapshot, int player, C3LobbyStartBlock startBlock,
            C3SaveView? preview = null, C3PresetLoadException? presetFailure = null)
        {
            authorityPresetFailure = presetFailure;
            // The room's choices read in this player's language whatever addons it has on.
            text.UseRoomLabels(snapshot.Options.Labels);
            if (expandedLayout)
                foreach (C3LobbyPlayer participant in snapshot.Players)
                    if (!participant.IsHost && snapshot.Seats[participant.Seat].Plays && participant.Ready &&
                        room?.Player(participant.Id)?.Ready != true)
                    {
                        string name = SeatName(snapshot.Seats[participant.Seat],
                            text.StreamerNames.Display(participant.Name, process.Settings.Current));
                        chat.AddEvent(() => C3TextMarkup.Escape(text.Translate("@ui.custom_game.player_ready")).Replace("%name%", name));
                    }
            // One apply turns many addons in one change: one line names them all.
            if (room != null && AddonsTurned(process.Install.Addons, room.Addons, snapshot.Addons) is { Count: > 0 } turned)
            {
                string Names(bool on) => string.Join(", ", turned.Where(addon => addon.On == on)
                    .Select(addon => process.Install.Addons.Find(addon.Id)?.Name ?? addon.Id));
                string on = Names(true), off = Names(false);
                chat.AddEvent(() =>
                {
                    var parts = new List<string>();
                    if (on.Length > 0)
                        parts.Add(C3TextMarkup.Escape(text.Key("ui.custom_game.addon_on", "%addon% turned on"))
                            .Replace("%addon%", C3HudChat.ValueMarkup(on)));
                    if (off.Length > 0)
                        parts.Add(C3TextMarkup.Escape(text.Key("ui.custom_game.addon_off", "%addon% turned off"))
                            .Replace("%addon%", C3HudChat.ValueMarkup(off)));
                    return string.Join("; ", parts);
                });
            }
            C3LobbySnapshot? previous = room;
            int previousSelf = self;
            this.startBlock = startBlock;
            room = snapshot;
            bool rosterChanged = previous != null && !previous.Players.Select(p => (p.Id, p.Name))
                .SequenceEqual(snapshot.Players.Select(p => (p.Id, p.Name)));
            if (snapshot.Rules.HideNames || rosterChanged) playerMenu.Close();
            self = player;
            // Other addons or a save: a proposed restrictions or pool was
            // for the room before.
            if (previous != null && (!previous.Rules.Addons.SequenceEqual(snapshot.Rules.Addons) ||
                    (previous.Save == null) != (snapshot.Save == null)))
                foreach (var entry in proposals.Where(entry => entry.Proposal.Setting is C3LobbySetting.Content or C3LobbySetting.NationPool).ToList())
                    Retire(entry.Notice);
            // Lines drawn early for other addons' nations stay as they were.
            if (previous != null && !previous.Rules.Addons.SequenceEqual(snapshot.Rules.Addons)) earlyRulesLines.Clear();
            if (mapRestore is { } restore && (snapshot.Save != null || snapshot.Map.Equals(restore.Map) ||
                !snapshot.Map.Equals(restore.Before) && !snapshot.Map.Equals(restore.Displayed)))
                mapRestore = null;
            // The controller's own settings change shows until a room state
            // answers it: one that still holds the settings from before it
            // leaves the settings as shown, and their options with them.
            bool stale = ownSettings is { } own && !(snapshot.Map.Equals(own.Map) && snapshot.Rules.Equals(own.Rules)) &&
                snapshot.Map.Equals(own.WasMap) && snapshot.Rules.Equals(own.WasRules);
            if (!stale) ownSettings = null;
            UseRoomContent();
            bool previewChanged = previous != null && previous.PreviewRevision != snapshot.PreviewRevision &&
                previous.Map.SameTerrain(snapshot.Map);
            if (!stale)
            {
                if (roomRules != null) roomRules.Value = snapshot.Rules;
                settings.Options = snapshot.Options;
                settings.Apply(snapshot.Map, RulesToShow(snapshot.Rules), presetFailure, previewChanged);
            }
            else if (previewChanged) settings.RefreshRoomPreview();
            savePicker.Show(snapshot.Save?.Name);
            settings.ShowSave(snapshot.Save?.Name, snapshot.Save is { } save
                ? Convert.ToBase64String(save.Digest) + "@" + save.Tick?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null);
            saveView = preview;
            ShowSavePreview();
            int playing = 0;
            foreach (C3LobbySeat seat in snapshot.Seats) playing += seat.Plays ? 1 : 0;
            settings.Players = Math.Max(playing, 1);
            settings.SetRoster(snapshot.Seats.Select((seat, index) => (seat, index)).Where(row => row.seat.Plays)
                .Select(row => (row.index, row.seat.Team, row.seat.Color)).ToArray(), snapshot.Assignments);

            // The last row is a Closed seat whose kind select adds it; other
            // Closed seats are not shown. The table grows and shrinks with its
            // rows; the chat takes the rest.
            // A save shows every country, then its spectators. Otherwise the
            // playing seats show up to the last one that is not Closed and,
            // for the host, the Closed seat after it, which it may open.
            int fixedRows = snapshot.Save?.Countries.Count ?? C3LobbyState.MaximumPlaying;
            int firstClosed = snapshot.Save == null
                ? Enumerable.Range(fixedRows, C3LobbyState.MaximumPlayers - fixedRows)
                    .Where(index => snapshot.Seats[index].Kind == C3LobbySeatKind.Closed).DefaultIfEmpty(-1).First()
                : -1;
            int lastOpen = Enumerable.Range(0, fixedRows).LastOrDefault(index => snapshot.Seats[index].Kind != C3LobbySeatKind.Closed);
            int shownPlaying = snapshot.Save != null ? fixedRows : Math.Min(fixedRows, lastOpen + (controls ? 2 : 1));
            var rows = Enumerable.Range(0, shownPlaying).Concat(Enumerable.Range(fixedRows,
                C3LobbyState.MaximumPlayers - fixedRows).Where(index =>
                    snapshot.Save != null
                        ? snapshot.Seats[index].HasPlayer
                        : snapshot.Seats[index].Kind != C3LobbySeatKind.Closed ||
                          // One add row at a time: a seat past the playing ones once they are all open.
                          index == firstClosed && lastOpen == fixedRows - 1)).ToList();
            seats.style.height = expandedLayout ? StyleKeyword.Null : seats.HeightFor(Math.Min(rows.Count, 10));
            // Player and Nation share what the fixed columns leave, so the
            // columns fill the table in both layouts.
            var columns = new List<C3TableColumn<int>>
            {
                new(() => new C3LocalizedLabel("customgame.text.player", "Player"), expandedLayout ? 237 : 210, PlayerCell),
                new(settings.NationHeader, expandedLayout ? 237 : 210, NationCell),
                new(TeamColorHeader, C3CustomGamePlayerSlot.TeamColorWidth, TeamColorCell) { Stretch = false },
                // A row-high indicator with a tight gap to either rule.
                new(() => new VisualElement { tooltip = text.Key("customgame.text.ready", "Ready") },
                    C3Size.Row + (float)C3Space.Tight, ReadyCell) { Stretch = false, Inset = false }
            };
            // Detaching a selector closes its popup and loses focus and scroll.
            if (previous == null)
                seats.SetRows(Enumerable.Range(0, C3LobbyState.MaximumPlayers), columns.ToArray());
            else
            {
                // The room's addons, or this install's copy of them, bring the nations.
                string nations = string.Join(",", Nations.Select(nation => nation.Id));
                bool changedControls = shownControls != controls || previousSelf != self ||
                    previous.Map.CountriesLocked != snapshot.Map.CountriesLocked ||
                    previous.Map.TeamsLocked != snapshot.Map.TeamsLocked ||
                    !Equals(previous.Save, snapshot.Save) || !previous.BotTypes.SequenceEqual(snapshot.BotTypes) ||
                    !previous.MissingBotTypes.SequenceEqual(snapshot.MissingBotTypes) || nations != shownNations;
                shownNations = nations;
                for (int index = 0; index < snapshot.Seats.Count; index++)
                {
                    C3LobbySeat before = previous.Seats[index], seat = Seat(index);
                    bool changedSeat = changedControls || before.Kind != seat.Kind || before.Player != seat.Player ||
                        before.Bot != seat.Bot;
                    if (changedSeat || previous.Player(seat.Player)?.Name != snapshot.Player(seat.Player)?.Name ||
                        snapshot.Save != null && rosterChanged)
                        seats.SetCell(index, 0, PlayerCell(index));
                    if (changedSeat) seats.SetCell(index, 1, NationCell(index));
                    else if (snapshot.Save == null)
                    {
                        C3Select nation = seats.Q<C3Select>($"nation-{index + 1}");
                        nation.SetValueWithoutNotify(seat.Spectates ? SpectatorChoice
                            : seat.Nation is { } selected && nation.choices.Contains(selected.Id) ? selected.Id
                            : C3CustomGamePlayerSlot.RandomChoice);
                    }
                    if (changedSeat) seats.SetCell(index, 2, TeamColorCell(index));
                    else
                    {
                        C3Select team = seats.Q<C3Select>($"team-{index + 1}");
                        team.SetValueWithoutNotify(TeamChoices[seat.Team]);
                        C3Image flag = seats.Q<C3Image>($"color-{index + 1}");
                        flag.Tint = C3Objects.C3PlayerColors.FlagOf(process, seat.Color);
                        flag.tooltip = C3UiText.PlayerColorOf(text, process, seat.Color);
                        seats.Q<C3Select>($"colour-{index + 1}")?.SetValueWithoutNotify(
                            seat.Color.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    if (changedSeat || !Nullable.Equals(previous.Player(seat.Player), snapshot.Player(seat.Player)))
                        seats.SetCell(index, 3, ReadyCell(index));
                }
            }
            for (int index = 0; index < C3LobbyState.MaximumPlayers; index++)
                seats.SetRowVisible(index, rows.Contains(index));
            shownControls = controls;

            C3LobbyPlayer? me = snapshot.Player(player);
            start.style.display = controls || me is { } viewer && snapshot.Seats[viewer.Seat].Plays
                ? DisplayStyle.Flex : DisplayStyle.None;
            if (controls)
            {
                start.SetCaptionKey("customgame.btn.startgame", "Start Game");
                // A start players hold up has the chat say who.
            }
            else
            {
                // The caption names the state the player is in.
                if (me?.FullyReady == true) start.SetCaptionKey("ui.lobby.fully_ready", "Fully ready");
                else if (me?.Ready == true) start.SetCaptionKey("customgame.btn.ready", "Ready");
                else start.SetCaptionKey("ui.lobby.not_ready", "Not ready");
                start.Checked = me?.Ready == true;
                start.EnableInClassList("c3-lobby-fully-ready", me?.FullyReady == true);
            }
            RefreshStartAvailability();
            bool downloading = me is { Download: not C3LobbyDownload.None };
            downloadProgress.text = downloading ? DownloadText(me!.Value) : string.Empty;
            downloadProgress.style.display = downloading ? DisplayStyle.Flex : DisplayStyle.None;
            RefreshProposals();
        }

        internal C3MatchPresets Presets => settings.Presets;
        internal bool PresetsPending => settings.PresetsPending;
        internal Task PresetsLoaded => settings.PresetsLoaded;
        internal event Action? PresetsChanged;

        private void RefreshNationChoices()
        {
            if (room == null || settings.PresetsPending) return;
            string nations = string.Join(",", Nations.Select(nation => nation.Id));
            if (shownNations == nations) return;
            shownNations = nations;
            for (int index = 0; index < room.Seats.Count; index++)
                seats.SetCell(index, 1, NationCell(index));
        }

        private void RefreshStartAvailability()
        {
            if (settings.PresetFailure is { } failure)
            {
                start.SetEnabled(false);
                ShowStartHint(C3PresetLoadNotice.Message(text, failure));
                return;
            }
            if (settings.PresetsPending)
            {
                start.SetEnabled(false);
                ShowStartHint(text.Key("ui.loading.step.data", "Loading game settings..."));
                return;
            }
            start.SetEnabled(controls ? startBlock is C3LobbyStartBlock.None or C3LobbyStartBlock.NotReady : room?.Player(self) != null);
            ShowStartHint(controls ? C3CustomGameScreen.StartBlockText(text, startBlock) : string.Empty);
        }

        // Why Start is disabled, as the game tooltip over the button. A
        // disabled button gets no pointer events, so the tooltip binds to the
        // enabled wrapper around it.
        private void ShowStartHint(string text)
        {
            startHint = text;
            if (text.Length == 0)
            {
                startHintBinding?.Dispose();
                startHintBinding = null;
            }
            else startHintBinding ??= startTooltip.Bind(this.Q<VisualElement>("start-hint"),
                () => C3TooltipContent.Text(startHint));
        }

        public void ShowStatus(string text) => notice.Show(text);

        // A status of rich text whose Workshop mods link to their pages (C3WorkshopLinks).
        public void ShowLinkedStatus(string markup, Func<bool> steam) => notice.ShowLinks(markup, steam);

        // The controller's pick on its way to the room's server, or null.
        public void ShowTransfer(string? text)
        {
            transfer = text;
            settings.ShowTransfer(text);
        }

        private string? transfer;

        public void ShowProgress(string text) => notice.Show(text, progress: true);

        public void HideProgress() => notice.HideProgress();

        // C3CentralRoom.HandOverRefused.
        public void ShowHandOverRefused(string _) =>
            ShowStatus(text.Key("ui.lobby.hand_host.refused", "The host could not be changed."));

        public void AddChat(string sender, string text, long at = 0)
        {
            int id = room?.Players.FirstOrDefault(player => player.Name == sender).Id ?? -1;
            AddChat(new C3LobbyChat(id, text, sender, at));
        }

        public void AddChat(in C3LobbyChat message, bool notify = false)
        {
            if (message.Sender == C3LobbyChat.ServerSender)
            {
                string said = message.Text;
                chat.AddServerMessage(() => $"{text.Key("ui.chat.server", "Server")}: {said}");
                return;
            }

            (string time, string full) = message.At > 0 ? C3HudChat.ClockTime(message.At) : (string.Empty, string.Empty);
            // History can outlive a member and the next member can reuse its id.
            Color? colour = room?.Player(message.Sender) is { } player && player.Name == message.Name && player.Seat >= 0
                ? SeatColour(Seat(player.Seat))
                : null;
            chat.AddMessage(text.StreamerNames.Display(message.Name, process.Settings.Current), colour, message.Text,
                time: time, timeTooltip: full, notify: notify);
        }

        public void SetChat(IEnumerable<C3LobbyChat> messages)
        {
            chat.ClearMessages();
            foreach (C3LobbyChat message in messages) AddChat(message);
        }

        // The room's message of the day: a block apart, as the coordinator's
        // own; its addresses link and nothing else is markup.
        public void AddMotd(string motd) =>
            chat.AddAnnouncement(motd);

        // The room refused this member's chat line or pointer: it came too fast.
        public void ChatRateLimited() =>
            chat.AddNotice(() => text.Key("ui.chat.rate_limited", "Wait before sending another chat message."));

        // A joiner's proposal in this viewer's locale, with
        // the setting and value named as the selects name them.
        public void AddProposal(C3LobbyProposal proposal)
        {
            if (proposal.Setting == C3LobbySetting.Addon)
            {
                AddAddonAsk(proposal);
                return;
            }
            if (proposal.Setting == C3LobbySetting.Point)
            {
                AddPointer(proposal);
                return;
            }

            if (room == null) return;
            bool rules = proposal.Setting is C3LobbySetting.Content or C3LobbySetting.NationPool;
            // This member's own: its editor proposes that draft no more.
            if (rules && proposal.Sender == self) settings.Relayed(proposal);
            string name = MemberMarkup(proposal.Sender);
            PoolFacts? pool = proposal.Setting == C3LobbySetting.NationPool
                ? CountPool(proposal.ProposedPool, new PoolFacts { Shown = settings.Map.NationPool })
                : null;
            Func<(string Setting, string Value)?> described = Described(proposal);
            if (!rules && described() == null) return;
            Func<string?> line = AsThen(() => rules ? RulesLine(proposal, name, pool) : OptionLine(described(), name));
            // One it supersedes is settled for good: declining this one
            // never brings that one back.
            foreach (var older in proposals.Where(entry => Supersedes(proposal, entry.Proposal)).ToList()) Retire(older.Notice);
            C3HudChat.ActionNotice? notice = null;
            // Declining is the host's own: nothing is sent.
            notice = chat.AddActionNotice(line,
                "decline-proposal", () => text.Key("ui.lobby.proposal.decline", "Decline"), () =>
                {
                    proposals.RemoveAll(entry => entry.Notice == notice);
                    notice!.Resolve();
                },
                "apply-proposal", () => text.Key("ui.settings.apply", "Apply"), () => ApplyProposal(proposal, notice!), notify: false);
            if (rules)
            {
                if (settings.PresetsPending)
                {
                    // Only lines still in the chat's history are said again.
                    earlyRulesLines.RemoveAll(early => !early.Notice.InChat);
                    earlyRulesLines.Add((proposal, notice, name, pool));
                }
                _ = DescribeRulesAsync(proposal, notice, pool);
            }
            proposals.Add((proposal, notice, ProposalState(proposal)));
            RefreshProposals();
        }

        private string? OptionLine((string Setting, string Value)? described, string name) => described is { } named
            ? C3TextMarkup.Escape(text.Key("ui.lobby.proposal", "Player %name% proposes to change %setting% to %value%."))
                .Replace("%setting%", named.Setting)
                .Replace("%value%", named.Value)
                .Replace("%name%", name)
            : null;

        // A proposal's setting and value as line markup; a seat's against
        // the room the caller describes (AsThen).
        private Func<(string Setting, string Value)?> Described(C3LobbyProposal proposal)
        {
            if (proposal.Setting != C3LobbySetting.Option)
                return () => TryDescribe(proposal, out string setting, out string value) ? (setting, value) : null;
            Func<(string Setting, string Value)?> option = OptionText(proposal.Option, proposal.Choice);
            return () => option() is { } named ? (C3HudChat.OptionMarkup(named.Setting), C3HudChat.ValueMarkup(named.Value)) : null;
        }

        // What a proposed pool says beyond its words, as the room counted it
        // when the line came; counted again once the room's catalogs name its
        // nations (RedrawRulesProposals).
        private sealed class PoolFacts
        {
            public C3NationPool Shown;
            public string Count = string.Empty;
            public string Now = string.Empty;
            public IReadOnlyList<string> Allowed = Array.Empty<string>();
            public IReadOnlyList<string> LeftOut = Array.Empty<string>();
        }

        private PoolFacts CountPool(C3NationPool proposed, PoolFacts facts)
        {
            facts.Count = settings.PoolCount(proposed);
            facts.Now = settings.PoolCount(facts.Shown);
            facts.Allowed = settings.AllowedIds(proposed);
            facts.LeftOut = settings.LeftOutIds(proposed);
            return facts;
        }

        // A room line said again in another language describes the room as
        // it was when the line came: its members, seats and choices then,
        // not whatever holds those seats now.
        private Func<string?> AsThen(Func<string?> line)
        {
            C3LobbySnapshot? then = room;
            return () =>
            {
                C3LobbySnapshot? now = room;
                room = then;
                try { return line(); }
                finally { room = now; }
            };
        }

        // A proposed restrictions' or pool's line: its summary, the pool's
        // count over the nations the room's catalogs name.
        private string RulesLine(C3LobbyProposal proposal, string name, PoolFacts? pool) => (proposal.Setting == C3LobbySetting.Content
                ? C3TextMarkup.Escape(text.Key("ui.lobby.proposal.restrictions", "Player %name% proposes the match restrictions: %value%."))
                    .Replace("%value%", C3HudChat.ValueMarkup(C3RestrictionsWindow.Summary(text, proposal.ProposedContent)))
                : C3TextMarkup.Escape(text.Key("ui.lobby.proposal.nation_pool", "Player %name% proposes the Random nation pool: %value%."))
                    .Replace("%value%", C3HudChat.ValueMarkup(pool!.Count)))
            .Replace("%name%", name);

        // A proposal may arrive before the room's catalogs name its nations
        // and presets: once they do, its line and tooltip say it again, and
        // a line settled meanwhile too.
        private void RedrawRulesProposals()
        {
            if (settings.PresetsPending) return;
            foreach ((C3LobbyProposal proposal, C3HudChat.ActionNotice notice, string name, PoolFacts? pool) in earlyRulesLines)
            {
                if (!notice.InChat) continue;
                if (pool != null) CountPool(proposal.ProposedPool, pool);
                notice.Markup = RulesLine(proposal, name, pool);
                DescribeRules(proposal, notice, pool);
            }
            earlyRulesLines.Clear();
        }

        // A later proposal of the same setting: a whole restrictions or pool
        // any before it, another the same option's or seat's.
        private static bool Supersedes(C3LobbyProposal later, C3LobbyProposal earlier) =>
            later.Setting == earlier.Setting && later.Setting != C3LobbySetting.Addon &&
            (later.Setting is C3LobbySetting.Content or C3LobbySetting.NationPool ||
             later.Argument == earlier.Argument && later.Option == earlier.Option);

        // Settled without an answer: its actions go and it leaves the list.
        private void Retire(C3HudChat.ActionNotice notice)
        {
            proposals.RemoveAll(entry => entry.Notice == notice);
            notice.Actions.style.display = DisplayStyle.None;
            notice.Resolve();
        }

        // What a proposed restrictions or pool changes, in its line's
        // tooltip: the items by name once the restrictions' lists are built.
        private async Task DescribeRulesAsync(C3LobbyProposal proposal, C3HudChat.ActionNotice notice, PoolFacts? pool)
        {
            DescribeRules(proposal, notice, pool);
            IReadOnlyList<string>? addons = room?.Rules.Addons;
            if (proposal.Setting != C3LobbySetting.Content || !await settings.RestrictionNamesAsync()) return;
            // Names built for other addons would describe the room after it.
            if (disposed || addons == null || room?.Rules.Addons.SequenceEqual(addons) != true || !notice.InChat) return;
            DescribeRules(proposal, notice, pool);
        }

        // A pool's tooltip follows the language with the nations it named;
        // a restrictions' names its items as the room's lists name them.
        private void DescribeRules(C3LobbyProposal proposal, C3HudChat.ActionNotice notice, PoolFacts? pool)
        {
            if (pool != null)
                notice.SayTooltip(() => PoolDetails(text, pool.Now, C3MatchSettingsPanel.CountryNames(text, pool.Allowed).ToList(),
                    C3MatchSettingsPanel.CountryNames(text, pool.LeftOut).ToList()));
            else
                notice.Tooltip = RestrictionsDetails(text, settings.Content, proposal.ProposedContent, settings.ContentPresets,
                    settings.EntryName);
        }

        // Names a tooltip lists at most; past them, how many more.
        internal const int ListedNames = 8;

        internal static string Listed(C3UiText text, IReadOnlyCollection<string> names) =>
            string.Join(", ", names.Take(ListedNames)) + (names.Count > ListedNames
                ? " " + text.Key("ui.lobby.proposal.more", "+%count% more")
                    .Replace("%count%", (names.Count - ListedNames).ToString(System.Globalization.CultureInfo.CurrentCulture))
                : string.Empty);

        // The room's restrictions now; the presets the proposal holds; then
        // each ban, exception and limit those presets do not already say.
        internal static string RestrictionsDetails(C3UiText text, C3MatchContentRules now, C3MatchContentRules proposed,
            IReadOnlyList<C3MatchContentPreset> presets, Func<string, bool, string> name)
        {
            var lines = new List<string>
            {
                text.Key("ui.lobby.proposal.now", "Now: %value%").Replace("%value%", C3RestrictionsWindow.Summary(text, now))
            };
            void Add(string key, string fallback, IReadOnlyCollection<string> names)
            {
                if (names.Count != 0) lines.Add(text.Key(key, fallback).Replace("%list%", Listed(text, names)));
            }
            List<C3MatchContentPreset> held = presets.Where(proposed.Holds).ToList();
            Add("ui.lobby.proposal.presets", "Presets: %list%", held.Select(preset => text.Key(preset.Key, preset.Key)).ToList());
            var covered = new HashSet<(bool, string)>(held.SelectMany(preset => preset.Objects.Select(entry => (false, entry.ToLowerInvariant()))
                .Concat(preset.Research.Select(entry => (true, entry.ToLowerInvariant())))));
            List<(bool Research, string Entry)> all = proposed.BannedObjects.Select(entry => (false, entry))
                .Concat(proposed.BannedResearch.Select(entry => (true, entry))).ToList();
            Add("ui.lobby.proposal.banned", "Banned: %list%", all
                .Where(each => !each.Entry.StartsWith(C3MatchContentRules.Allowed, StringComparison.Ordinal) && !covered.Contains(each))
                .Select(each => name(each.Entry, each.Research)).Distinct().ToList());
            Add("ui.lobby.proposal.excepted", "Allowed: %list%", all
                .Where(each => each.Entry.StartsWith(C3MatchContentRules.Allowed, StringComparison.Ordinal))
                .Select(each => name(each.Entry[1..], each.Research)).Distinct().ToList());
            Add("ui.lobby.proposal.limits", "Limits: %list%", proposed.UnitLimits
                .Select(limit => name(limit.Key, false) + ": " + limit.Value.ToString(System.Globalization.CultureInfo.CurrentCulture)).ToList());
            return string.Join("\n", lines);
        }

        // The room's pool now, then the side the proposal names fewer of:
        // the nations it leaves out, or those it still draws.
        internal static string PoolDetails(C3UiText text, string now, IReadOnlyCollection<string> allowed, IReadOnlyCollection<string> leftOut)
        {
            string details = text.Key("ui.lobby.proposal.now", "Now: %value%").Replace("%value%", now);
            if (leftOut.Count == 0) return details;
            return details + "\n" + (leftOut.Count <= allowed.Count
                ? text.Key("ui.lobby.proposal.left_out", "Left out: %nations%").Replace("%nations%", Listed(text, leftOut))
                : text.Key("ui.lobby.proposal.allowed", "Only: %nations%").Replace("%nations%", Listed(text, allowed)));
        }

        // A member's pointer at an option, named as this viewer's own select
        // names it; an option this viewer does not show says nothing.
        private void AddPointer(C3LobbyProposal pointer)
        {
            if (room == null) return;
            Func<string?>? line = null;
            Func<(string Setting, string Value)?> option = OptionText(pointer.Option, pointer.Choice);
            // The pool and restrictions as the room held them when the line came.
            if (pointer.Option == C3MatchSettingsPanel.PoolPointer)
            {
                C3NationPool pool = settings.Map.NationPool;
                line = () => C3TextMarkup.Escape(text.Key("ui.lobby.pointer_nation_pool", "%name% points at the Random nation pool: %value%"))
                    .Replace("%value%", C3HudChat.ValueMarkup(settings.PoolCount(pool)));
            }
            else if (pointer.Option == C3MatchSettingsPanel.RestrictionsPointer)
            {
                C3MatchContentRules content = settings.Content;
                line = () => PointerLine(C3HudChat.OptionMarkup(text.Key("ui.match.restrictions", "Restrictions")),
                    C3HudChat.ValueMarkup(C3RestrictionsWindow.Summary(text, content)));
            }
            else if (TryDescribeSeat(pointer.Option, pointer.Choice, out _, out _))
                line = () => TryDescribeSeat(pointer.Option, pointer.Choice, out string setting, out string value)
                    ? PointerLine(setting, value) : null;
            else if (option() != null)
                line = () => option() is { } named
                    ? PointerLine(C3HudChat.OptionMarkup(named.Setting), C3HudChat.ValueMarkup(named.Value)) : null;
            if (line == null) return;
            string name = MemberMarkup(pointer.Sender);
            chat.AddEvent(AsThen(() => line()?.Replace("%name%", name)));
        }

        // An option and its value as this viewer's select named them when the
        // line came, with the labels the room sent then: the room may offer it
        // no more, and send no label for it, by the time the language changes.
        private Func<(string Setting, string Value)?> OptionText(string key, string choice)
        {
            if (settings.Option(key) is not { } then || then.Option.Find(choice) == null || room == null) return () => null;
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> labels = room.Options.Labels;
            return () => (text.Translate(then.Label, labels), C3MatchSettingsPanel.ValueText(text, then.Option, choice, labels));
        }

        private string PointerLine(string setting, string value) =>
            C3TextMarkup.Escape(text.Key("ui.lobby.pointer", "%name% points at %setting%: %value%"))
                .Replace("%setting%", setting)
                .Replace("%value%", value);

        private Color? SeatColour(C3LobbySeat seat) => seat.Plays ? C3Objects.C3PlayerColors.Of(process, seat.Color) : null;

        private string SeatName(C3LobbySeat seat, string name) => C3HudChat.PlayerMarkup(name, SeatColour(seat));

        private string SeatName(int seat, string name) =>
            seat >= 0 && seat < room!.Seats.Count ? SeatName(Seat(seat), name) : C3HudChat.PlayerMarkup(name);

        private string MemberMarkup(int id) => room?.Player(id) is { } member
            ? SeatName(member.Seat, text.StreamerNames.Display(member.Name, process.Settings.Current))
            : C3HudChat.PlayerMarkup("?");

        // A pointer at a seat's player, nation, team or colour: this prefix
        // and the column, with the seat's index. Each viewer names the value
        // its own room shows, so a hidden nation stays hidden.
        private const string SeatPointer = "@seat-";

        // The setting and value as pointer line markup.
        private bool TryDescribeSeat(string key, string choice, out string setting, out string value)
        {
            setting = value = string.Empty;
            if (!key.StartsWith(SeatPointer, StringComparison.Ordinal) ||
                !int.TryParse(choice, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture,
                    out int index) || index < 0 || index >= room!.Seats.Count || SeatValue(key, index) is not { } shown)
                return false;
            string column = key[SeatPointer.Length..];
            string header = column switch
            {
                "player" => text.Key("customgame.text.player", "Player"),
                "nation" => text.Key("customgame.text.nation", "Nation"),
                "team" => text.Key("customgame.text.team", "Team"),
                "ready" => text.Key("customgame.text.ready", "Ready"),
                _ => text.Key("customgame.text.color", "Color")
            };
            C3LobbySeat seat = Seat(index);
            setting = column == "player"
                ? C3HudChat.OptionMarkup($"{header} #{new List<int>(room.ShownSeats).IndexOf(index) + 1}")
                : SeatOption(header, index);
            value = column == "player" && (seat.HasPlayer || seat.Kind == C3LobbySeatKind.Ai)
                ? SeatName(index, shown)
                : C3HudChat.ValueMarkup(shown);
            return true;
        }

        private string SeatOption(string header, int seat) =>
            C3HudChat.OptionMarkup(header) +
            $" ({(Seat(seat).HasPlayer ? SeatName(seat, SeatWho(seat)) : C3TextMarkup.Escape(SeatWho(seat)))})";

        // What a seat's column shows this viewer, or null where it shows nothing.
        private string? SeatValue(string key, int index)
        {
            C3LobbySeat seat = Seat(index);
            bool saved = room!.Save is { } save && index < save.Countries.Count;
            switch (key[SeatPointer.Length..])
            {
                case "player":
                    if (seat.HasPlayer) return text.StreamerNames.Display(room.Player(seat.Player)?.Name, process.Settings.Current) ?? "?";
                    if (seat.Kind == C3LobbySeatKind.Ai)
                        return room.BotTypes.FirstOrDefault(bot => bot.Id == seat.Bot) is { } bot ? text.BotName(bot) : seat.Bot;
                    return text.Translate(seat.Kind == C3LobbySeatKind.Closed ? ClosedChoice : OpenChoice);
                case "nation":
                    if (saved) return text.SavedCountry(room.Save!.Countries[index], room.Save.Unplayed);
                    if (!seat.HasPlayer && seat.Kind != C3LobbySeatKind.Ai) return null;
                    if (seat.Spectates) return text.Translate(SpectatorChoice);
                    return NationText(seat.Nation?.Id ?? C3CustomGamePlayerSlot.RandomChoice);
                case "team":
                    return seat.Plays || saved ? TeamChoices[seat.Team] : null;
                case "colour":
                    return seat.Plays || saved ? C3UiText.PlayerColorOf(text, process, seat.Color) : null;
                case "ready":
                    C3LobbyPlayer? player = seat.HasPlayer ? room.Player(seat.Player) : null;
                    if (player is { IsHost: true }) return text.Key("ui.lobby.controller", "Room host");
                    if (seat.Kind == C3LobbySeatKind.Ai) return text.Key("ui.lobby.ai", "AI");
                    if (!seat.HasPlayer || seat.Spectates || player is not { } member) return null;
                    if (!member.Ready) return text.Key("ui.lobby.not_ready", "Not ready");
                    if (member.Download != C3LobbyDownload.None) return DownloadText(member);
                    return member.FullyReady ? text.Key("ui.lobby.fully_ready", "Fully ready")
                        : text.Key("customgame.text.ready", "Ready");
                default:
                    return null;
            }
        }

        // A seat by its player, else by its row.
        private string SeatWho(int index)
        {
            C3LobbySeat seat = Seat(index);
            return seat.HasPlayer
                ? text.StreamerNames.Display(room!.Player(seat.Player)?.Name, process.Settings.Current) ?? "?"
                : "#" + (new List<int>(room!.ShownSeats).IndexOf(index) + 1);
        }

        // The ping key and a left click on a seat's cell points the room at
        // what it shows, ahead of the cell's own click.
        private void BindSeatPointers(C3Table table)
        {
            if (table.ClassListContains("c3-lobby-seat-pointers")) return;
            table.AddToClassList("c3-lobby-seat-pointers");
            table.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (room == null || !settings.PointPressed(evt)) return;
                for (var element = evt.target as VisualElement; element != null && element != table; element = element.parent)
                {
                    System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(element.name ?? string.Empty,
                        @"^(player|player-index|nation|team|colou?r|colour-place|ready|ready-cell)-(\d+)$");
                    if (!match.Success) continue;
                    string column = match.Groups[1].Value switch
                    {
                        "player-index" => "player",
                        "ready-cell" => "ready",
                        "color" or "colour-place" => "colour",
                        var named => named
                    };
                    int index = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) - 1;
                    evt.StopPropagation();
                    if (index < room.Seats.Count && SeatValue(SeatPointer + column, index) != null)
                        OptionPointed?.Invoke(SeatPointer + column, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    return;
                }
            }, TrickleDown.TrickleDown);
        }

        // The host answers a joiner's ask for an addon as it answers a change
        // request: Send has the server send it, Refuse tells the joiner.
        public event Action<C3LobbyProposal, bool>? AddonAnswered;

        private void AddAddonAsk(C3LobbyProposal proposal)
        {
            string name = process.Install.Addons.Find(proposal.Option)?.Name ?? proposal.Option;
            string member = MemberMarkup(proposal.Sender);
            string Line() => C3TextMarkup.Escape(text.Key("ui.lobby.addon_request.asks", "Player %name% asks for the addon %addon%."))
                .Replace("%addon%", C3HudChat.ValueMarkup(name + " " + proposal.Choice))
                .Replace("%name%", member);
            C3HudChat.ActionNotice? notice = null;
            void Answer(bool send)
            {
                proposals.RemoveAll(entry => entry.Notice == notice);
                notice!.Resolve();
                AddonAnswered?.Invoke(proposal, send);
            }
            notice = chat.AddActionNotice(Line,
                "decline-proposal", () => text.Key("ui.lobby.addon_request.refuse", "Refuse"), () => Answer(false),
                "apply-proposal", () => text.Key("ui.lobby.addon_request.send", "Send"), () => Answer(true), notify: false);
            proposals.Add((proposal, notice, null));
            RefreshProposals();
        }

        // What a proposal would change now: the setting's value and the
        // seat's occupant, or null when the host cannot pick it.
        private (string Value, int Occupant)? ProposalState(C3LobbyProposal proposal)
        {
            // The room's restrictions or pool even while its catalogs load:
            // whether the host may take it now is RefreshProposals' (TakesNow).
            if (proposal.Setting == C3LobbySetting.Content)
                return (C3LobbyProposal.ForContent(0, settings.Content).Choice, 0);
            if (proposal.Setting == C3LobbySetting.NationPool)
                return (PoolValue(C3LobbyProposal.ForNationPool(0, settings.Map.NationPool)), 0);
            if (proposal.Setting is not (C3LobbySetting.SeatKind or C3LobbySetting.SeatNation or C3LobbySetting.SeatTeam))
                return settings.TryProposalCurrent(proposal.Option, proposal.Choice, out string current)
                    ? (current, 0) : null;
            if (room == null || room.Save != null || proposal.Argument >= room.Seats.Count) return null;
            C3LobbySeat seat = Seat(proposal.Argument);
            bool shown = proposal.Setting switch
            {
                C3LobbySetting.SeatKind => !seat.HasPlayer && proposal.Value <= room.BotTypes.Count + 1,
                C3LobbySetting.SeatNation => seat.HasPlayer || seat.Kind == C3LobbySeatKind.Ai,
                _ => seat.Plays
            };
            C3Select? select = ProposalSelect(proposal);
            if (!shown || select == null || select.BrowseOnly || !select.enabledInHierarchy ||
                proposal.Value >= select.choices.Count)
                return null;
            return (Text(select.index), seat.HasPlayer ? seat.Player : -1 - (int)seat.Kind);
        }

        // A restrictions or pool proposal waits for the room's catalogs and
        // presets, and a pool must leave a nation to draw.
        private bool TakesNow(C3LobbyProposal proposal) => proposal.Setting switch
        {
            C3LobbySetting.Content => settings.TakesRulesProposals,
            C3LobbySetting.NationPool => settings.TakesRulesProposals && settings.Draws(proposal.ProposedPool),
            _ => true
        };

        // The proposed value as ProposalState names it.
        private static string ProposedValue(C3LobbyProposal proposal) => proposal.Setting switch
        {
            C3LobbySetting.Option or C3LobbySetting.Content => proposal.Choice,
            C3LobbySetting.NationPool => PoolValue(proposal),
            _ => Text(proposal.Value)
        };

        private static string PoolValue(C3LobbyProposal pool) => pool.Option + ":" + pool.Choice;

        private static string Text(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        private C3Select? ProposalSelect(C3LobbyProposal proposal) => this.Q<C3Select>(proposal.Setting switch
        {
            C3LobbySetting.SeatKind => "player",
            C3LobbySetting.SeatNation => "nation",
            _ => "team"
        } + "-" + (proposal.Argument + 1));

        // As if the host picked the value in its own select. A whole
        // restrictions or pool applied is settled for good, as a declined
        // one: the setting going back never offers it again.
        private void ApplyProposal(C3LobbyProposal proposal, C3HudChat.ActionNotice notice)
        {
            if (proposal.Setting is C3LobbySetting.Content or C3LobbySetting.NationPool) Retire(notice);
            if (proposal.Setting is C3LobbySetting.SeatKind or C3LobbySetting.SeatNation or C3LobbySetting.SeatTeam)
                ProposalSelect(proposal)!.index = proposal.Value;
            else if (proposal.Setting == C3LobbySetting.Content) settings.Content = proposal.ProposedContent;
            else if (proposal.Setting == C3LobbySetting.NationPool) settings.NationPool = proposal.ProposedPool;
            else settings.ApplyProposal(proposal.Option, proposal.Choice);
            RefreshProposals();
        }

        // Only the controlling host sees Apply and Decline, and only on the
        // latest proposal for a setting while nothing else changed it since.
        private void RefreshProposals()
        {
            proposals.RemoveAll(entry => !chat.Contains(entry.Notice.Actions));
            for (int index = 0; index < proposals.Count; index++)
            {
                (C3LobbyProposal proposal, C3HudChat.ActionNotice notice, (string Value, int Occupant)? proposed) = proposals[index];
                VisualElement actions = notice.Actions;
                // An ask for an addon stays until its host answers it.
                if (proposal.Setting == C3LobbySetting.Addon)
                {
                    actions.style.display = controls ? DisplayStyle.Flex : DisplayStyle.None;
                    continue;
                }

                bool superseded = proposals.Skip(index + 1).Any(later => Supersedes(later.Proposal, proposal));
                (string Value, int Occupant)? now = !controls || superseded ? null : ProposalState(proposal);
                bool applies = now != null && now == proposed && now.Value.Value != ProposedValue(proposal) && TakesNow(proposal);
                actions.style.display = applies ? DisplayStyle.Flex : DisplayStyle.None;
            }
        }

        // Who waits for whom, in this viewer's language; a player waited for
        // hears it as a chat line.
        public void AddNudge(C3LobbyNudge nudge)
        {
            if (room == null) return;
            string players = string.Join(", ", nudge.Players.Select(MemberMarkup)), sender = MemberMarkup(nudge.Sender);
            bool start = nudge.Start;
            chat.AddEvent(() => (start
                    ? C3TextMarkup.Escape(text.Key("ui.lobby.not_ready_start", "%name% wants to start. Not ready yet: %players%."))
                    : C3TextMarkup.Escape(text.Key("ui.lobby.nudge", "%name% is waiting for %players% to get ready.")))
                .Replace("%players%", players)
                .Replace("%name%", sender));
            if (nudge.Players.Contains(self)) C3ControlsRoot.SessionOf(this)?.Ui.Sounds.ChatReceived();
        }

        // The names of the room's nations and choices come with the addons
        // that add them, before its settings and seats are drawn. A room may
        // name an addon this install lacks: its names are the base game's,
        // and the room's labels (C3RoomOptions.Labels).
        private void UseRoomContent()
        {
            try { text.UseRoomContent(C3MatchAddons.Set(process.Install.KnownAddons, room!.Rules)); }
            catch (System.IO.InvalidDataException) { text.UseRoomContent(C3Runtime.C3AddonSet.Empty); }
        }

        // The addons one snapshot has on that the one before had off or did
        // not list, and the other way round. An adapter goes with its item
        // and is never named on its own.
        internal static IReadOnlyList<(string Id, bool On)> AddonsTurned(C3AddonRegistry registry,
            IReadOnlyList<C3RoomAddon> before, IReadOnlyList<C3RoomAddon> after)
        {
            static bool On(IReadOnlyList<C3RoomAddon> room, string id) =>
                room.Any(addon => addon.Id == id && addon.State != C3RoomAddonState.Off);
            return before.Concat(after).Select(addon => addon.Id).Distinct()
                .Where(id => On(before, id) != On(after, id) && registry.Find(id)?.Manifest.Adapts == null)
                .Select(id => (id, On(after, id))).ToArray();
        }

        private bool TryDescribe(C3LobbyProposal proposal, out string setting, out string value)
        {
            setting = value = string.Empty;
            if (proposal.Argument >= room!.Seats.Count) return false;
            C3LobbySeat seat = Seat(proposal.Argument);
            (string header, List<string> choices) = proposal.Setting switch
            {
                C3LobbySetting.SeatKind => (text.Key("customgame.text.player", "Player"), SeatKindTexts()),
                C3LobbySetting.SeatNation => (text.Key("customgame.text.nation", "Nation"),
                    NationChoices(seat).ConvertAll(NationText)),
                _ => (text.Key("customgame.text.team", "Team"), new List<string>(TeamChoices))
            };
            if (proposal.Value >= choices.Count) return false;
            setting = SeatOption(header, proposal.Argument);
            value = C3HudChat.ValueMarkup(choices[proposal.Value]);
            return true;
        }

        private List<string> SeatChoices()
        {
            var choices = new List<string> { OpenChoice };
            foreach (C3BotType bot in room!.BotTypes) choices.Add(bot.Id);
            choices.Add(ClosedChoice);
            return choices;
        }

        private List<string> SeatKindTexts()
        {
            var texts = new List<string> { text.Translate(OpenChoice) };
            Dictionary<string, string>? prefixes = C3UiText.BotPrefixes(room!.BotTypes);
            foreach (C3BotType bot in room.BotTypes)
                texts.Add((prefixes != null && prefixes.TryGetValue(bot.Id, out string prefix) ? prefix : string.Empty) + text.BotName(bot));
            texts.Add(text.Translate(ClosedChoice));
            return texts;
        }

        // The room's started match on the loading screen: the k-th playing
        // seat plays the country of slot k. Other nations show when chosen
        // here, others' starts as the preview showed them.
        public void ShowIn(C3LoadingScreen loading, C3MatchSetup setup)
        {
            if (room == null) return;
            int[] seats = Enumerable.Range(0, room.Seats.Count).Where(seat => room.Seats[seat].Plays).ToArray();
            int local = room.Player(self) is { } player ? Array.IndexOf(seats, player.Seat) : -1;
            int[] teams = setup.Countries.Select(country => country.Team).ToArray();
            bool Ally(int index) => C3LoadingScreen.Allied(teams, local < 0 ? null : local, index);
            loading.ShowMatch(process, setup,
                slot => room.Players.Where(player => player.Seat == seats[slot]).Select(player => text.StreamerNames.Display(player.Name, process.Settings.Current)).FirstOrDefault()
                    ?? string.Empty,
                index => Ally(index) || room.Seats[seats[index]].Nation != null, settings.LoadingPreview(setup, seats, Ally),
                settings.PresetsPending ? null : settings.Presets);
        }

        public void ShowLaunching()
        {
            SetEnabled(false);
            settings.ShowLaunching();
        }

        public void ShowLaunchFailure(string message, string? details = null)
        {
            SetEnabled(true);
            settings.ShowLaunchCancelled();
            notice.Show(message, details);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            text.UseRoomLabels(null);
            notice.Show(string.Empty);
            HideConfirmation();
            startHintBinding?.Dispose();
            startTooltip.Hide();
            ClearSavePreview();
            C3GeneratedObject.Destroy(terrain);
            terrain = null;
            settings.Dispose();
        }

        // Hidden shows nothing; Terrain only and Full what this seat sees of
        // the save's minimap terrain, Full with the objects in its sight. A
        // seat sees nothing until the host sent its own view: the terrain
        // alone would show what it never saw.
        private void ShowSavePreview()
        {
            if (room?.Save == null || saveView == null || room.Map.Preview == C3MapPreview.Hidden)
            {
                ClearSavePreview();
                return;
            }

            if (terrainImage != saveView.Terrain)
            {
                ClearSavePreview();
                C3GeneratedObject.Destroy(terrain);
                terrain = null;
                terrainMeta = null;
                terrainImage = saveView.Terrain;
                LoadTerrain(saveView);
                if (terrain == null) return;
            }

            if (terrain == null || terrainMeta == null) return;
            C3SavePreview? seen = saveView.Seen;
            uint slot = room.Player(self) is { } me ? room.SaveSlot(me.Seat) : 0;
            if (seen == null || seen.Slot != slot)
            {
                ClearSavePreview();
                return;
            }

            if (savePreview != null && savePreviewShown == (seen, room.Map.Preview)) return;
            ClearSavePreview();
            savePreview = C3MatchMinimapPreview.Create(process, terrain, terrainMeta,
                room.Map.Preview == C3MapPreview.Full ? seen.Markers.ToArray() : Array.Empty<C3MatchMinimap.Marker>(),
                seen.Fog, seen.Slot, process.Install.ResolveGameRoot());
            savePreviewShown = (seen, room.Map.Preview);
            settings.ShowSavePreview(savePreview);
        }

        private void LoadTerrain(C3SaveView view)
        {
            var texture = C3GeneratedObject.Mark(new Texture2D(2, 2) { name = "C3 Saved Game Terrain" });
            if (!texture.LoadImage(view.Terrain))
            {
                Debug.LogWarning("C3 cannot preview the saved game: its minimap terrain is no image.");
                C3GeneratedObject.Destroy(texture);
                return;
            }

            terrain = texture;
            terrainMeta = view.Meta;
        }

        private void ClearSavePreview()
        {
            if (savePreview == null) return;
            settings.ShowSavePreview(null);
            savePreview.Dispose();
            savePreview = null;
        }

        private C3LobbySeat Seat(int index) => room!.Seats[index];

        // A seat or colour this player changes shows at once; the room state
        // that answers the request replaces it, and a refusal shows the room
        // as it was. The settings stay as shown: the host's own edits may not
        // have reached the room yet.
        private void ShowOwn(int index, C3LobbySeat seat)
        {
            C3LobbySnapshot predicted = room!.WithSeat(index, seat, settings.Map);
            var own = ownSettings;
            Show(predicted, self, controls ? predicted.StartBlock : startBlock, saveView, authorityPresetFailure);
            // The prediction answers no settings change.
            ownSettings = own;
        }

        // The room's server refused a request: Show the room as it holds it,
        // settings included.
        public void Refused()
        {
            ownSettings = null;
            mapRestore = null;
            pendingRules.Clear();
        }

        private VisualElement PlayerCell(int index)
        {
            VisualElement control = PlayerControl(index);
            bool takeable = room!.Save is { } save && index < save.Countries.Count && !Seat(index).HasPlayer;
            control.SetEnabled(controls || Seat(index).Player == self || takeable);
            VisualElement cell = settings.PlayerCell(control, index);
            cell.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != (int)MouseButton.RightMouse || room.Rules.HideNames) return;
                var seat = Seat(index);
                if (!seat.HasPlayer || seat.Player == self || room.Player(seat.Player) is not { } player ||
                    BlockPlayer?.Invoke(player) is not { } block) return;
                evt.StopPropagation();
                string sender = text.StreamerNames.Display(player.Name, process.Settings.Current);
                playerMenu.Open(this, evt.position, sender, 0, null, block: block);
            }, TrickleDown.TrickleDown);

            // A seat past the playing ones holds a spectator: a number past
            // the shown seats would read as a missing row.
            if (room!.Save == null && index >= C3LobbyState.MaximumPlaying && !Seat(index).Plays)
                cell.Q<Label>(className: "c3-player-index").text = string.Empty;
            return cell;
        }

        private VisualElement PlayerControl(int index)
        {
            C3LobbySeat seat = Seat(index);
            if (room!.Save is { } save && index < save.Countries.Count) return CountryControl(index);
            if (seat.HasPlayer)
            {
                string name = Named(seat.Player, text.StreamerNames.Display(room!.Player(seat.Player)?.Name ?? string.Empty, process.Settings.Current));
                bool kickable = controls && seat.Player != self;
                bool handable = handsHost && controls && seat.Player != self;
                // Kick empties the seat; Closed also closes it. Each action
                // asks first, as Make Host does.
                var choices = new List<string> { name };
                if (kickable) choices.AddRange(new[] { KickChoice, ClosedChoice });
                if (handable) choices.Add(MakeHostChoice);
                var player = new C3Select(string.Empty, choices)
                    { name = $"player-{index + 1}", Indicator = choices.Count > 1 };
                // Only the name: nothing to pick or propose.
                if (choices.Count == 1)
                {
                    Button trigger = player.Q<Button>(className: "c3-select-trigger");
                    trigger.pickingMode = PickingMode.Ignore;
                    trigger.focusable = false;
                }
                player.RegisterValueChangedCallback(_ =>
                {
                    if (player.index == 0) return;
                    if (player.value == MakeHostChoice)
                    {
                        player.SetValueWithoutNotify(name);
                        ConfirmHost(seat.Player, name);
                        return;
                    }

                    bool closeSeat = player.value == ClosedChoice;
                    player.SetValueWithoutNotify(name);
                    ConfirmPlayerAction(seat.Player, name, closeSeat ? PlayerAction.Close : PlayerAction.Kick);
                });
                return player;
            }

            IReadOnlyList<C3BotType> bots = room!.BotTypes;
            int closed = bots.Count + 1;
            List<string> kinds = SeatChoices();
            int current = seat.Kind switch
            {
                C3LobbySeatKind.Ai => 1 + IndexOfBot(bots, seat.Bot!),
                C3LobbySeatKind.Closed => closed,
                _ => 0
            };
            // A kept bot type only this seat may hold, last.
            if (current == 0 && seat.Kind == C3LobbySeatKind.Ai)
            {
                kinds.Add(seat.Bot!);
                current = kinds.Count - 1;
            }

            var kind = new C3Select(string.Empty, kinds, current)
                { name = $"player-{index + 1}", BrowseOnly = !controls, ChoiceLabels = BotLabels(), ChoicePrefixes = C3UiText.BotPrefixes(bots) };
            kind.Proposed += choice => Proposed?.Invoke(C3LobbySetting.SeatKind, index, kind.choices.IndexOf(choice));
            kind.RegisterValueChangedCallback(evt =>
            {
                // The shown label's own change bubbles here too.
                if (evt.target != kind || kind.index > closed) return;
                (C3LobbySeatKind picked, string? bot) = kind.index == 0 ? (C3LobbySeatKind.Open, (string?)null)
                    : kind.index == closed ? (C3LobbySeatKind.Closed, null)
                    : (C3LobbySeatKind.Ai, bots[kind.index - 1].Id);
                C3LobbySeat next = Seat(index).With(picked, bot);
                // A seat that comes to play takes a free colour, as the room gives it.
                if (next.Plays && room!.ColourTaken(index, next.Color))
                    next = next.WithDetails(next.Nation, next.Team, room.WithSeat(index, next).NextColour(index, forward: true));
                ShowOwn(index, next);
                SeatRequested?.Invoke(index, picked, bot);
            });
            return kind;
        }

        // A save's country: Open (idle), a bot, or a room player. The host
        // picks any, and kicks or hands the room to the player in it; anyone
        // else takes it while nobody plays it.
        private VisualElement CountryControl(int index)
        {
            C3LobbySeat seat = Seat(index);
            IReadOnlyList<C3BotType> bots = room!.BotTypes;
            string current = seat.HasPlayer ? PlayerChoice + seat.Player : seat.Bot ?? OpenChoice;
            var labels = BotLabels();
            foreach (C3LobbyPlayer player in room.Players)
                labels[PlayerChoice + player.Id] = (null, Named(player.Id, text.StreamerNames.Display(player.Name, process.Settings.Current)));
            var choices = new List<string>();
            if (controls)
            {
                choices.Add(OpenChoice);
                foreach (C3BotType bot in bots) choices.Add(bot.Id);
                foreach (C3LobbyPlayer player in room.Players) choices.Add(PlayerChoice + player.Id);
                if (!choices.Contains(current)) choices.Add(current);
                if (seat.HasPlayer && seat.Player != self)
                {
                    choices.Add(KickChoice);
                    if (handsHost) choices.Add(MakeHostChoice);
                }
            }
            else
            {
                choices.Add(current);
                if (!seat.HasPlayer) choices.Add(TakeChoice);
            }

            var select = new C3Select(string.Empty, choices, choices.IndexOf(current))
                { name = $"player-{index + 1}", ChoiceLabels = labels, ChoicePrefixes = C3UiText.BotPrefixes(bots), Indicator = choices.Count > 1 };
            select.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != select) return;
                string value = select.value;
                select.SetValueWithoutNotify(current);
                string name = seat.HasPlayer ? text.StreamerNames.Display(room.Player(seat.Player)?.Name, process.Settings.Current) ?? "?" : string.Empty;
                if (value == TakeChoice) TakeSeatRequested?.Invoke(index);
                else if (value == KickChoice) ConfirmPlayerAction(seat.Player, name, PlayerAction.Kick);
                else if (value == MakeHostChoice) ConfirmHost(seat.Player, name);
                else if (value == current) return;
                else if (value == OpenChoice) SeatRequested?.Invoke(index, C3LobbySeatKind.Open, null);
                else if (value.StartsWith(PlayerChoice, StringComparison.Ordinal))
                    AssignRequested?.Invoke(index, int.Parse(value[PlayerChoice.Length..]));
                else SeatRequested?.Invoke(index, C3LobbySeatKind.Ai, value);
            });
            return select;
        }

        // This player's own name says so.
        private string Named(int player, string name) => player == self
            ? text.Key("ui.room.player_you", "%name% (You)").Replace("%name%", name)
            : name;

        // -1 for a type the room only kept.
        private static int IndexOfBot(IReadOnlyList<C3BotType> bots, string id)
        {
            for (int index = 0; index < bots.Count; index++)
                if (bots[index].Id == id) return index;
            return -1;
        }

        // The offered bot types' names; a kept type says it is missing.
        private Dictionary<string, (string? Key, string Text)> BotLabels()
        {
            var labels = C3UiText.BotLabels(room!.BotTypes);
            foreach (C3BotType bot in room.MissingBotTypes)
                labels[bot.Id] = (null, text.Key("ui.lobby.bot_missing", "%name% (not installed)")
                    .Replace("%name%", text.BotName(bot)));
            return labels;
        }

        // Random and the nations for an AI; Spectator after Random for a seated
        // player. The host picks for any seat, a player for its own. An empty
        // Open seat is absent and shows nothing, like a Closed one.
        private VisualElement NationCell(int index)
        {
            C3LobbySeat seat = Seat(index);
            bool spectator = seat.Kind == C3LobbySeatKind.Spectator;
            if (room!.Save is { } save)
            {
                if (index < save.Countries.Count) return SavedNationCell(index, save.Countries[index]);
                var watching = new C3Select(string.Empty, new List<string> { SpectatorChoice }) { name = $"nation-{index + 1}" };
                watching.SetEnabled(false);
                return watching;
            }

            IReadOnlyList<C3Nation> nations = Nations;
            List<string> choices = NationChoices(seat);
            int choice = spectator ? 1
                : seat.Nation is { } nation && choices.Contains(nation.Id) ? choices.IndexOf(nation.Id)
                : 0;
            var select = new C3Select(string.Empty, choices, choice)
            {
                name = $"nation-{index + 1}", SortedFrom = choices.Count - nations.Count,
                ChoiceLabels = C3CustomGamePlayerSlot.NationLabels(text, nations)
            };
            bool editable = controls || seat.HasPlayer && seat.Player == self && !room!.Map.CountriesLocked;
            select.BrowseOnly = !editable;
            select.SetEnabled(editable);
            select.Proposed += choice =>
                Proposed?.Invoke(C3LobbySetting.SeatNation, index, choices.IndexOf(choice));
            select.style.visibility = seat.HasPlayer || seat.Kind == C3LobbySeatKind.Ai
                ? Visibility.Visible
                : Visibility.Hidden;
            select.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != select) return;
                C3LobbySeat current = Seat(index);
                bool spectate = current.HasPlayer && select.index == 1;
                if (spectate != current.Spectates)
                {
                    if (current.Player == self) SpectateRequested?.Invoke(spectate);
                    else SeatRequested?.Invoke(index, spectate ? C3LobbySeatKind.Spectator : C3LobbySeatKind.Open,
                        null);
                }

                if (!spectate)
                {
                    NationRequested?.Invoke(index,
                        select.index == 0 ? null : new C3Nation(select.value));
                }
            });
            if (!room.Map.CountriesLocked || controls || !seat.HasPlayer || seat.Player != self) return select;
            // A disabled select takes no pointer: its cell explains the lock.
            var locked = new VisualElement { name = "nation-locked", style = { flexGrow = 1 } };
            locked.Add(select);
            C3Tooltip.Prefer(locked, C3TooltipPlacement.Beside);
            startTooltip.Bind(locked, () => C3TooltipContent.Text(
                text.Key("ui.match.nations_locked", "Nations are locked by the host")));
            return locked;
        }

        // A save's seat keeps its saved nation; its player may only spectate.
        private VisualElement SavedNationCell(int index, C3SavedCountry country)
        {
            C3LobbySeat seat = Seat(index);
            bool own = seat.HasPlayer && seat.Player == self;
            var choices = new List<string> { SavedNationChoice };
            if (own || seat.Spectates) choices.Add(SpectatorChoice);
            var select = new C3Select(string.Empty, choices, seat.Spectates ? 1 : 0)
            {
                name = $"nation-{index + 1}",
                ChoiceLabels = new Dictionary<string, (string? Key, string Text)>
                    { [SavedNationChoice] = (null, text.SavedCountry(country, room!.Save!.Unplayed)) }
            };
            select.BrowseOnly = !own;
            select.SetEnabled(own);
            select.RegisterValueChangedCallback(evt =>
            {
                if (evt.target == select) SpectateRequested?.Invoke(select.index == 1);
            });
            return select;
        }

        private static VisualElement TeamColorHeader()
        {
            var header = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Justify = C3FlexJustify.SpaceBetween };
            header.AddToClassList("c3-custom-game-team-color-header");
            header.Add(new C3LocalizedLabel("customgame.text.team", "Team"));
            header.Add(new C3LocalizedLabel("customgame.text.color", "Color"));
            return header;
        }

        private VisualElement TeamColorCell(int index)
        {
            C3LobbySeat seat = Seat(index);
            var cell = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Justify = C3FlexJustify.SpaceBetween };
            cell.AddToClassList("c3-custom-game-team-color-cell");
            // A save's empty seat shows the country's saved team and colour.
            bool saved = room!.Save is { } save && index < save.Countries.Count;
            cell.style.visibility = seat.Plays || saved ? Visibility.Visible : Visibility.Hidden;
            var team = new C3Select(string.Empty, new List<string>(TeamChoices), seat.Team)
            {
                name = $"team-{index + 1}",
                Indicator = false,
                TextAlign = TextAnchor.MiddleCenter
            };
            bool fixedBySave = room!.Save != null;
            // A player picks its own team; locked, the pick is a proposal.
            bool own = seat.HasPlayer && seat.Player == self && !fixedBySave;
            team.BrowseOnly = !controls && !(own && !room.Map.TeamsLocked) || fixedBySave;
            team.SetEnabled(controls && !fixedBySave || own);
            team.Indicator = false;
            team.Proposed += choice => Proposed?.Invoke(C3LobbySetting.SeatTeam, index, team.choices.IndexOf(choice));
            team.RegisterValueChangedCallback(_ => TeamRequested?.Invoke(index, team.index));
            cell.Add(team);
            var flag = new C3Image
            {
                name = $"color-{index + 1}",
                Source = "hud-material://customgame.flag.2",
                BackgroundSize = C3BackgroundSize.Stretch,
                Tint = C3Objects.C3PlayerColors.FlagOf(process, seat.Color),
                tooltip = C3UiText.PlayerColorOf(text, process, seat.Color),
                pickingMode = PickingMode.Position
            };
            flag.AddToClassList("c3-custom-game-flag");
            settings.BindPlayerDrag(flag, index);
            var colours = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            colours.AddToClassList("c3-custom-game-colour");
            colours.Add(flag);
            // The host picks any seat's colour, a player its own, from a list
            // whose colours other playing seats have are disabled. The flag
            // stays the handle that drags the seat to a start point.
            bool recolourable = (controls || seat.HasPlayer && seat.Player == self) && !fixedBySave;
            if (recolourable)
            {
                var choices = Enumerable.Range(0, C3LobbyState.Colours)
                    .Select(colour => colour.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
                var colour = new C3Select(string.Empty, choices, seat.Color)
                {
                    name = $"colour-{index + 1}",
                    TranslateChoices = false,
                    ChoiceLabels = choices.ToDictionary(choice => choice,
                        choice => ((string?)null, C3UiText.PlayerColorOf(text, process, int.Parse(choice)))),
                    ChoiceFlag = choice => C3Objects.C3PlayerColors.FlagOf(process, int.Parse(choice)),
                    IsChoiceAvailable = choice => !room!.ColourTaken(index, int.Parse(choice))
                };
                colour.RegisterValueChangedCallback(evt =>
                {
                    if (evt.target != colour) return;
                    int picked = colour.index;
                    C3LobbySeat current = Seat(index);
                    if (picked < 0 || picked == current.Color) return;
                    ShowOwn(index, current.WithDetails(current.Nation, current.Team, picked));
                    ColourRequested?.Invoke(index, picked);
                });
                // As in the original, a click on the flag cycles to the next
                // free colour, left click forward, right click back; only the
                // chevron opens the list. On release, so a press can also
                // start a drag to a spawn point.
                int pressed = -1;
                flag.RegisterCallback<PointerDownEvent>(evt =>
                {
                    pressed = evt.button;
                    evt.StopPropagation();
                });
                flag.RegisterCallback<PointerUpEvent>(evt =>
                {
                    if (evt.button != pressed || evt.button is not (0 or 1)) return;
                    pressed = -1;
                    C3LobbySeat current = Seat(index);
                    int next = room!.NextColour(index, forward: evt.button == 0);
                    if (next != current.Color)
                    {
                        ShowOwn(index, current.WithDetails(current.Nation, current.Team, next));
                        ColourRequested?.Invoke(index, next);
                    }
                    evt.StopPropagation();
                });
                colours.Insert(0, C3CustomGamePlayerSlot.ColourField());
                colour.PopupAnchor = colours;
                colours.Add(colour);
            }
            else
            {
                // The chevron's place stays empty, so the flag lines up with
                // the rows that have one.
                var place = new C3Select(string.Empty, new List<string> { string.Empty }) { name = $"colour-place-{index + 1}" };
                place.style.visibility = Visibility.Hidden;
                colours.Add(place);
            }

            cell.Add(colours);
            cell.SetEnabled(controls || seat.HasPlayer && seat.Player == self);
            return cell;
        }

        private VisualElement ReadyCell(int index)
        {
            C3LobbySeat seat = Seat(index);
            var cell = new C3Flex { name = $"ready-cell-{index + 1}", Align = C3FlexAlign.Center, Justify = C3FlexJustify.Center };
            // Above, the hint would cover the row over it or the header.
            C3Tooltip.Prefer(cell, C3TooltipPlacement.Beside);
            C3LobbyPlayer? player = seat.HasPlayer ? room!.Player(seat.Player) : null;
            if (player is { IsHost: true } || seat.Kind == C3LobbySeatKind.Ai)
            {
                bool controller = player is { IsHost: true };
                var icon = new C3Image
                {
                    name = $"ready-{index + 1}",
                    Source = controller ? "hud-material://btn.waitingtosubmitaliance.normal" : "hud-material://icons.control.idlepeasants",
                    // The host material includes two transparent columns on the
                    // right and two rows at the bottom; its frame is 22x21.
                    SourceInsets = controller ? new Vector4(0, 0, 2, 2) : Vector4.zero,
                    BackgroundSize = C3BackgroundSize.Contain,
                    BackgroundPosition = new Vector2(0.5f, 0.5f)
                };
                // Match the checkbox's art inside its even-height control so
                // UI Toolkit rounds their vertical positions the same way.
                icon.style.width = 22;
                icon.style.height = 21;
                var iconControl = new C3Flex { Align = C3FlexAlign.Center, Justify = C3FlexJustify.Center };
                iconControl.style.height = C3Size.Row;
                iconControl.Add(icon);
                cell.Add(iconControl);
                cell.tooltip = controller ? text.Key("ui.lobby.controller", "Room host")
                    : text.Key("ui.lobby.ai", "AI");
                if (player is { IsHost: true } host) HostIconChats(cell, icon, host);
                return cell;
            }
            if (!seat.HasPlayer || seat.Spectates || player is not { } joiner) return cell;
            var mark = new C3Flex { Align = C3FlexAlign.Center, Justify = C3FlexJustify.Center };
            mark.style.height = C3Size.Row;
            // The whole column wide: an odd-width text box would round off centre.
            mark.style.alignSelf = Align.Stretch;
            if (!joiner.Ready)
            {
                // The room button is the player's own ready; another's empty
                // box nudges them.
                var waiting = new C3Checkbox { name = $"ready-{index + 1}", focusable = false };
                waiting.SetValueWithoutNotify(false);
                bool own = joiner.Id == self;
                waiting.SetEnabled(!own);
                waiting.RegisterValueChangedCallback(_ =>
                {
                    waiting.SetValueWithoutNotify(false);
                    NudgeRequested?.Invoke(joiner.Id);
                });
                mark.Add(waiting);
                cell.tooltip = own
                    ? text.Key("ui.lobby.not_ready", "Not ready")
                    : text.Key("ui.lobby.nudge_hint", "Not ready: click to hurry them");
            }
            else if (joiner.Download != C3LobbyDownload.None)
            {
                var ellipsis = new Label("…") { name = $"ready-{index + 1}" };
                ellipsis.AddToClassList("c3-lobby-ready-downloading");
                mark.Add(ellipsis);
                cell.tooltip = DownloadText(joiner);
            }
            else
            {
                var ready = new C3Checkbox { name = $"ready-{index + 1}", focusable = false };
                ready.SetValueWithoutNotify(true);
                ready.SetEnabled(false);
                // Fully ready: the same tick, its box lit gold.
                ready.EnableInClassList("c3-lobby-fully-ready", joiner.FullyReady);
                mark.Add(ready);
                cell.tooltip = joiner.FullyReady
                    ? text.Key("ui.lobby.fully_ready_hint", "Fully ready: kept when the host changes a setting")
                    : text.Key("ui.lobby.ready_hint", "Ready: resets when the host changes a setting");
            }
            // The enabled cell receives hover for the read-only mark.
            cell.Add(mark);
            return cell;
        }

        // A left press on the host's icon says a playful line in the room
        // chat: the host boasts, anyone else hurries the host to start. The
        // icon lights up under the pointer as the original's buttons do.
        private void HostIconChats(VisualElement cell, C3Image icon, C3LobbyPlayer host)
        {
            const string art = "hud-material://btn.waitingtosubmitaliance.";
            cell.RegisterCallback<PointerEnterEvent>(_ => icon.Source = art + "hover");
            cell.RegisterCallback<PointerLeaveEvent>(_ => icon.Source = art + "normal");
            cell.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (evt.button == (int)MouseButton.LeftMouse) icon.Source = art + "hover";
            });
            cell.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != (int)MouseButton.LeftMouse) return;
                icon.Source = art + "pressed";
                string line = host.Id == self
                    ? text.Key("ui.lobby.host_boast", "I'm the boss here")
                    : text.Key("ui.lobby.host_hurry", "%name%, start already")
                        .Replace("%name%", text.StreamerNames.Display(host.Name, process.Settings.Current) ?? host.Name);
                ChatSubmitted?.Invoke(line);
                evt.StopPropagation();
            });
        }

        // What the player still downloads for the room, and how far.
        private string DownloadText(C3LobbyPlayer player) => (player.Download switch
            {
                C3LobbyDownload.Save => text.Key("ui.lobby.downloading.save", "Downloading the save… %percent%%"),
                C3LobbyDownload.Addon => text.Key("ui.lobby.downloading.addon", "Downloading an addon… %percent%%"),
                _ => text.Key("ui.lobby.downloading.map", "Downloading the map… %percent%%")
            }).Replace("%percent%", player.DownloadPercent.ToString(System.Globalization.CultureInfo.CurrentCulture));

        private void ConfirmHost(int player, string name) => ConfirmPlayerAction(player, name, PlayerAction.MakeHost);

        private void ConfirmPlayerAction(int player, string name, PlayerAction action)
        {
            HideConfirmation();
            bool kick = action != PlayerAction.MakeHost;
            var dialog = new C3ConfirmDialog(kick ? "@customgame.kick" : "@ui.lobby.make_host.title",
                (kick ? text.Key("ui.lobby.kick.message", "Kick %name% from the room?") :
                    text.Key("ui.lobby.make_host.message", "%name% hosts the room from now on. You stay in it as a player."))
                    .Replace("%name%", name),
                kick ? KickChoice : MakeHostChoice, "@btn.cancel")
                { name = kick ? "kick-confirm" : "make-host-confirm", PrimaryControl = "confirm" };
            dialog.Confirmed += () =>
            {
                HideConfirmation();
                if (kick) KickRequested?.Invoke(player, action == PlayerAction.Close);
                else HostRequested?.Invoke(player);
            };
            dialog.Cancelled += HideConfirmation;
            confirmation = dialog;
            dialog.Open(this);
            dialog.schedule.Execute(() => dialog.ConfirmButton.Focus()).ExecuteLater(1);
        }

        private void HideConfirmation()
        {
            confirmation?.RemoveFromHierarchy();
            confirmation = null;
        }

        private void OnChatKey(KeyDownEvent evt)
        {
            if (evt.keyCode is KeyCode.Return or KeyCode.KeypadEnter)
            {
                chat.Submit();
                evt.StopPropagation();
            }
            // Enter's separate text event: a single-line TextField ends editing
            // on it, and the chat would lose the keyboard after each message.
            else if (evt.keyCode == KeyCode.None && evt.character is '\n' or '\r')
                evt.StopPropagation();
        }
    }
}
