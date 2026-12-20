// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using C3Lobby;
using C3Objects;
using C3Presentation;
using C3Runtime;
using C3UI.Screens.UnitControl;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Lobby;
using C3World;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // An original map file under the game root's data/maps, or one of
    // ours with its listing (C3MapFiles).
    public readonly struct C3MapFileEntry
    {
        public C3MapFileEntry(string path, string name, DateTime modified)
        {
            Path = path;
            Name = name;
            Modified = modified;
            Saved = null;
        }

        internal C3MapFileEntry(C3MatchListing saved) : this(saved.Path, saved.Name, saved.Date) => Saved = saved;

        public string Path { get; }
        public string Name { get; }
        public DateTime Modified { get; }
        internal C3MatchListing? Saved { get; }
    }

    /// <summary>
    /// Load Game: match files, one per match and tagged by the checkpoints
    /// it holds, grouped by day, with the selected one's preview, players and
    /// rules. The original shows saves and
    /// replays in one dialog too.
    /// </summary>
    // Load lists match files; Save lists the files to replace; PickSave lists
    // what a Custom Game or a room may start from: the files that continue,
    // the original's battles and maps, and our own maps, which it imports.
    // Edit: the editor's Open, the saves that continue, each opened as a new
    // map, then our own maps and the original .map files.
    // Missions: the Campaign / Missions picker listing only campaigns and their
    // missions with unlocks, difficulty choice and per-profile progress.
    public enum C3LoadGameMode { Load, Save, PickSave, Edit, Missions }

    public sealed class C3LoadGameScreen : C3Screen
    {
        private const string Text = "c3-load-game-text";
        private const long SearchDelayMs = 200;
        // More players than a custom game seats are listed by team.
        private const int UngroupedPlayers = 8;
        // The design's key widths per facts column.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly float[] KeyWidths = { 90 - (float)C3Space.Inset, 70 - (float)C3Space.Inset };
        private const C3Space CellGap = C3Space.Block;
        private const long UnfinishedPollMs = 2000;
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] SortChoices =
            { "@ui.load_game.sort_newest", "@ui.load_game.sort_oldest", "@ui.load_game.sort_name" };
        private enum FileKind { All, Saves, Replays, Maps, Battles, OriginalMaps }

        private static string KindKey(FileKind kind) => kind switch
        {
            FileKind.Saves => "@ui.load_game.kind_saves",
            FileKind.Replays => "@ui.load_game.kind_replays",
            FileKind.Maps => "@ui.load_game.maps",
            FileKind.Battles => "@ui.load_game.battles",
            FileKind.OriginalMaps => "@ui.load_game.original_maps",
            _ => "@ui.load_game.kind_all"
        };

        // A list row: a match file or an original map. Made off the main
        // thread; the texts that need the locale are translated once on it.
        private sealed class Entry
        {
            public Entry(C3MatchListing listing, C3MatchPresets presets)
            {
                Listing = listing;
                Path = listing.Path;
                Name = listing.Name;
                Title = Name;
                Date = listing.Date;
                Time = Date.ToString("HH:mm", CultureInfo.InvariantCulture);
                Day = Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                if (listing.Problem != null) return;
                C3MatchMeta meta = listing.Meta;
                Setup = SetupOf(meta.setup);
                HiddenNations = meta.HiddenNations();
                // A generated map is named as its file names it, in the
                // reader's locale (Localize).
                if (Setup is { } setup && C3MapLabels.ByPresets(presets, setup, meta.mapLabels))
                {
                    mapSource = C3MatchChoices.Label(presets, setup.Map, C3MatchChoices.TerrainType);
                    sizeSource = C3MatchChoices.Label(presets, setup.Map, C3MatchChoices.MapSize);
                }
                else if (Setup != null) mapLabels = meta.mapLabels;
                else
                {
                    Map = meta.map.name;
                    Size = meta.map.width > 0 && meta.map.height > 0 ? $"{meta.map.width}×{meta.map.height}" : string.Empty;
                }

                Mode = ModeOf(meta.players);
                Players = meta.players.Length > 0 ? meta.players.Length.ToString(CultureInfo.InvariantCulture) : string.Empty;
                // An undecided match shows the game time Continue starts at,
                // not the replay's length, which runs on past a save the match
                // moved away from; a decided one, which takes no autosave as
                // it ends, its whole length.
                bool undecided = meta.players.Length == 0 ||
                    meta.players.Any(player => player.result == C3PlayerResult.Playing);
                GameTime = GameTimeOf(undecided && listing.Latest is { } latest
                    ? TimeSpan.FromSeconds(latest.GameSeconds)
                    : listing.Duration);
            }

            public Entry(C3MapFileEntry map, string? title = null, string campaign = "")
            {
                Path = map.Path;
                Name = map.Name;
                Title = title ?? Name;
                Campaign = campaign;
                if (title != null) Map = System.IO.Path.GetFileName(map.Path);
                Date = map.Modified;
                Time = Date.ToString("HH:mm", CultureInfo.InvariantCulture);
                Day = Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                if (map.Saved is not { } saved) return;
                SavedMap = saved;
                C3MatchMeta meta = saved.Meta;
                Size = meta.map.width > 0 && meta.map.height > 0 ? $"{meta.map.width}×{meta.map.height}" : string.Empty;
                Mode = ModeOf(meta.players);
                Players = meta.players.Length.ToString(CultureInfo.InvariantCulture);
            }

            // Already in the locale it was read for, and not dated. A
            // campaign's mission tells its campaign under its own text, unless
            // its text already opens with it, as the tutorial's do.
            public Entry(C3MissionFile mission, C3CampaignFile? campaign = null)
            {
                Path = mission.Path;
                Name = mission.Name;
                Title = Name;
                Description = campaign == null || campaign.Description.Length == 0 ||
                              mission.Description.Contains(campaign.Description, StringComparison.Ordinal)
                    ? mission.Description
                    : mission.Description.Length == 0 ? campaign.Description
                    : mission.Description + "\n\n" + campaign.Description;
                Problem = mission.Problem;
                lockedBy = mission.LockedBy;
                Sides = mission.Sides;
                Original = true;
                MissionId = mission.Id;
                CampaignId = mission.CampaignId.Length > 0 ? mission.CampaignId : (campaign?.Id ?? string.Empty);
                Completed = mission.Completed;
                CompletedDifficulty = mission.CompletedDifficulty;
                Campaign = campaign?.Name ?? string.Empty;
                Time = string.Empty;
                Day = string.Empty;
            }

            private readonly string? mapLabels;
            private readonly string? mapSource;
            private readonly string? sizeSource;
            private readonly string? lockedBy;

            public C3MatchListing? Listing { get; }
            // One of our maps: its players are its sides with a start.
            public C3MatchListing? SavedMap { get; }
            // One of a hosted room's own matches, on its server: Path is its
            // file name there.
            public bool Room { get; set; }
            public string Path { get; }
            public string Name { get; }
            public string FileName => Listing == null && SavedMap == null && !Original
                ? Name + System.IO.Path.GetExtension(Path)
                : System.IO.Path.GetFileName(Path);
            // What the list and the details call it: the name Save Game gave
            // the match, else its nations.
            public string Title { get; private set; }
            public DateTime Date { get; }
            public string Time { get; }
            public string Day { get; }
            public C3MatchSetup? Setup { get; }
            // C3MatchMeta.HiddenNations.
            public IReadOnlyCollection<uint> HiddenNations { get; } = Array.Empty<uint>();
            public string Map { get; private set; } = string.Empty;
            public string Size { get; private set; } = string.Empty;
            public string Mode { get; } = string.Empty;
            public string Players { get; } = string.Empty;
            public string GameTime { get; } = string.Empty;
            // A historical battle or a campaign mission.
            public bool Original { get; }
            public string MissionId { get; } = string.Empty;
            public string CampaignId { get; } = string.Empty;
            public bool Completed { get; }
            public int CompletedDifficulty { get; } = -1;
            public string Campaign { get; } = string.Empty;
            public string Description { get; } = string.Empty;
            public IReadOnlyDictionary<string, string>? Sides { get; }
            // Why an original mission cannot start: found on listing, or
            // locked by the original.
            public string? Problem { get; private set; }
            public bool Locked => lockedBy != null && Problem != null;
            // One of our maps that no match may start from.
            public bool Unplayable { get; private set; }
            // The row's content, made once and moved between lists.
            public VisualElement? Row { get; set; }

            // On the main thread: translation reads the loaded catalogs.
            // playing: the map list starts a match, which a map needs two
            // players for; the editor opens any.
            public void Localize(C3UiText text, bool playing = false)
            {
                if (SavedMap?.Problem is { } problem) Problem = text.Refusal(problem);
                else if (playing && SavedMap != null && !C3MapFiles.Playable(SavedMap))
                {
                    Unplayable = true;
                    Problem = text.Key("ui.load_game.map_starts", "Place start markers for at least two players.");
                }
                if (mapSource != null) Map = text.Translate(mapSource);
                if (sizeSource != null) Size = text.Translate(sizeSource);
                if (mapLabels != null)
                {
                    Map = C3MapLabels.Read(text, mapLabels, C3MatchChoices.TerrainType)?.Value ?? "?";
                    Size = C3MapLabels.Read(text, mapLabels, C3MatchChoices.MapSize)?.Value ?? "?";
                }
                // Save Game suggests the time as the name: one kept is no name.
                if (Listing is { Problem: null } listing && (listing.Meta.name.Length == 0 ||
                        DateTime.TryParseExact(listing.Meta.name, "yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out _)))
                {
                    string nations = NationsOf(text, listing.Meta.players, HiddenNations);
                    // The Map column already names the map: only a match without players goes by it.
                    string built = nations.Length > 0 ? nations : Map;
                    if (built.Length > 0) Title = built;
                }
                if (lockedBy != null)
                {
                    Problem ??= text.Key("ui.load_game.locked_after",
                        "Opens after %mission% is won.").Replace("%mission%", lockedBy);
                }
            }
        }

        private List<Entry> files = new();
        private List<Entry> roomFiles = new();
        private List<Entry> maps = new();
        private List<Entry> battles = new();
        private List<(string Name, List<Entry> Missions)> campaigns = new();
        // Parallel to List's children; null for a heading.
        private readonly List<Entry?> rows = new();
        private readonly List<int> selectable = new();
        private readonly Label detailsTitle;
        private readonly Label detailsMeta;
        private readonly VisualElement detailsBody;
        private readonly Label description;
        private readonly VisualElement images;
        private readonly Image preview;
        private readonly Image minimap;
        private readonly VisualElement previewPlaceholder;
        private readonly VisualElement minimapPlaceholder;
        private readonly C3Flex facts;
        private readonly Label playersTitle;
        private readonly VisualElement playersSection;
        private readonly C3Flex players;
        private readonly VisualElement rulesSection;
        private readonly C3Flex rules;
        private readonly VisualElement addonsSection;
        private readonly C3Flex addons;
        // Facts stay paired in order, wide ones on their own row.
        private readonly List<GridCell> factCells = new();
        private float arrangedWidth = float.NaN;
        private readonly C3Tooltip valueTooltip = new();
        // The rows' status icons': their rows outlive a selection.
        private readonly C3Tooltip iconTooltip = new();
        private readonly List<IDisposable> valueTooltips = new();
        private readonly C3ScreenNotice notice;
        private readonly IVisualElementScheduledItem searchUpdate;
        private IVisualElementScheduledItem? unfinishedPoll;
        private bool relisting;
        // The screen's reads of match files and its checks whether a server
        // holds one take turns (InTurn): a preview's read holds its file
        // open, and a check meanwhile takes it for its server's.
        private Task fileTurn = Task.CompletedTask;
        private C3ConfirmDialog? confirmation;
        private Entry? selected;
        private bool populating;
        // The selection is the list's own, made on filling, until the
        // player picks a row.
        private bool chosenByList;
        private Texture2D? previewTexture;
        private Texture2D? minimapTexture;
        private C3MinimapElement? minimapPreview;
        private Func<C3MinimapElement>? loadingMinimap;
        // The slot whose sight the file's minimap keeps: the saving player's.
        private uint? minimapPlayer;
        private int previews;
        private readonly C3Process process;
        // The base game's: what a listed match's map settings are labelled by.
        private C3MatchPresets presets = C3MatchPresets.None;
        private CancellationTokenSource? presetCancellation;
        private bool presetsLoaded;

        private void LoadPresets()
        {
            if (presetsLoaded || presetCancellation != null || missionsOnly || savingMaps) return;
            var request = new CancellationTokenSource();
            presetCancellation = request;
            C3Background.Run("save browser presets", async () =>
            {
                try
                {
                    C3MatchPresets loaded = await C3WorldCatalogLoader.SummaryPresetsAsync(process.Install, C3MatchRules.Default,
                        cancellationToken: request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    presets = loaded;
                    presetsLoaded = true;
                    files = files.Select(entry => entry.Listing is { } file ? Translated(new Entry(file, loaded)) : entry).ToList();
                    roomFiles = roomFiles.Select(entry => entry.Listing is { } file
                        ? Translated(new Entry(file, loaded) { Room = true }) : entry).ToList();
                    Populate();
                }
                finally
                {
                    if (presetCancellation == request) presetCancellation = null;
                    request.Dispose();
                }
            }, request.Token);
        }
        private readonly C3UiText text;
        private readonly C3LoadGameMode mode;
        private readonly FileKind[] kinds;
        private FileKind ShownKind => kinds[Math.Max(0, KindSelect.index)];
        private readonly Label checkpointLabel;
        private readonly C3Flex checkpointRow;
        private readonly Label difficultyLabel;
        private readonly C3Flex difficultyRow;
        private readonly C3Flex detailsFooter;
        private readonly C3Table table;
        private readonly Label inProgressNote;
        private readonly Label replayNote;
        private List<C3MatchListingCheckpoint> shownCheckpoints = new();
        private string? checkpointsOf;
        private bool fillingCheckpoints;
        // Application paths are main-thread only.
        private string Folder => savingMaps ? process.UserData.Maps : process.UserData.Matches;
        private readonly bool savingMaps;
        private bool saving => mode == C3LoadGameMode.Save;
        private bool picking => mode == C3LoadGameMode.PickSave;
        private bool editing => mode == C3LoadGameMode.Edit;
        private bool missionsOnly => mode == C3LoadGameMode.Missions;

        // The mission (by id) or file (by path) the list opens on, before
        // any choice of the player's.
        public string? OpenOn { get; set; }
        // The list opens on the mission after OpenOn in its campaign, the
        // last one staying on itself.
        public bool OpenOnNext { get; set; }

        public C3LoadGameMode Mode => mode;

        // Lists the files and the game root's maps off the main thread.
        public C3LoadGameScreen(C3Process process, C3UiText text, string gameRoot, C3LoadGameMode mode = C3LoadGameMode.Load)
            : this(process, text, mode)
        {
            Loaded = LoadAsync(gameRoot);
        }

        internal static C3LoadGameScreen ForMapSave(C3Process process, C3UiText text)
        {
            var screen = new C3LoadGameScreen(process, text, C3LoadGameMode.Save, savingMaps: true);
            screen.Loaded = screen.LoadAsync(string.Empty);
            return screen;
        }

        internal C3LoadGameScreen(C3Process process, C3UiText text, IReadOnlyList<C3MapFileEntry> maps, C3LoadGameMode mode = C3LoadGameMode.Load,
            IReadOnlyList<C3MissionFile>? battles = null, IReadOnlyList<C3CampaignFile>? campaigns = null) : this(process, text, mode)
        {
            battles ??= Array.Empty<C3MissionFile>();
            campaigns ??= Array.Empty<C3CampaignFile>();
            this.maps = MapEntries(maps ?? throw new ArgumentNullException(nameof(maps)), battles, campaigns).Select(entry =>
            {
                entry.Localize(text, picking);
                return entry;
            }).ToList();
            ShowMissionFiles(editing ? Array.Empty<C3MissionFile>() : battles,
                editing || picking ? Array.Empty<C3CampaignFile>() : campaigns);
            Loaded = Task.CompletedTask;
        }

        private C3LoadGameScreen(C3Process process, C3UiText text, C3LoadGameMode mode, bool savingMaps = false)
        {
            this.process = process;
            this.text = text;
            this.mode = mode;
            this.savingMaps = savingMaps;
            // A screen's id: Campaign and Load Game are one screen to the code.
            name = mode == C3LoadGameMode.Missions ? "campaigns" : "load-game";
            AddToClassList("c3-load-game");
            styleSheets.Add(Resources.Load<StyleSheet>("C3LoadGameScreen")
                ?? throw new InvalidOperationException("C3LoadGameScreen.uss is missing."));
            (Resources.Load<VisualTreeAsset>("C3LoadGameScreen")
                ?? throw new InvalidOperationException("C3LoadGameScreen.uxml is missing.")).CloneTree(this);
            Modal = this.Q<C3Modal>("load-game-modal");
            Modal.SetTitleKey("loadgame.loadgame", "Load Game");
            // Escape and the close button; a launch in progress keeps the screen.
            Modal.DismissRequested += () =>
            {
                if (enabledSelf) BackRequested?.Invoke();
            };

            Search = this.Q<C3Input>("search");
            searchUpdate = schedule.Execute(Populate);
            searchUpdate.Pause();
            Search.RegisterValueChangedCallback(_ => searchUpdate.ExecuteLater(SearchDelayMs));
            SortSelect = this.Q<C3Select>("sort");
            SortSelect.choices = new List<string>(SortChoices);
            SortSelect.SetValueWithoutNotify(SortChoices[0]);
            SortSelect.RegisterValueChangedCallback(_ => Populate());
            KindSelect = this.Q<C3Select>("kind");
            // Load Game lists no maps, so offers no Maps kind; a pick starts a
            // match, which no replay does.
            kinds = mode switch
            {
                C3LoadGameMode.Load => new[] { FileKind.All, FileKind.Saves, FileKind.Replays },
                C3LoadGameMode.Edit => new[] { FileKind.All, FileKind.Maps, FileKind.Saves, FileKind.OriginalMaps },
                C3LoadGameMode.PickSave => new[] { FileKind.All, FileKind.Saves, FileKind.Maps, FileKind.Battles, FileKind.OriginalMaps },
                _ => new[] { FileKind.All }
            };
            KindSelect.choices = kinds.Select(KindKey).ToList();
            KindSelect.SetValueWithoutNotify(KindKey(FileKind.All));
            KindSelect.RegisterValueChangedCallback(_ => Populate());
            // Save lists only the files it may replace; Missions lists campaigns in order.
            this.Q("kind-bar").style.display = Shown(!saving && !missionsOnly);
            this.Q("sort-bar").style.display = Shown(!missionsOnly);
            if (editing) Modal.SetTitleKey("ui.editor.load", "Load");
            if (saving) Modal.SetTitleKey("loadgame.savegame", "Save Game");
            if (picking) Modal.SetTitleKey("ui.custom_game.load_save", "Load Save");
            if (missionsOnly)
            {
                Modal.SetTitleKey("ui.load_game.campaigns", "Campaign");
                // Missions list only campaign names and titles, without the wide saves metadata columns.
                Modal.DesignSize = new Vector2(1440f, 1000f);
            }

            // One skin under every column, no rules between them: a battle's
            // name takes the whole row.
            table = this.Q<C3Table>("files-table");
            table.Scroll.name = "files-scroll";
            table.Scroll.verticalScrollerVisibility = ScrollerVisibility.AlwaysVisible;
            // The status icons' column has no heading and insets its icons itself.
            (string? Key, string Fallback, float Width)[] columns = missionsOnly
                ? new[] { ((string?)"ui.load_game.name", "Name", 0f) }
                : new[]
                {
                    ((string?)null, "", 98f), ("ui.load_game.name", "Name", 0f), ("ui.load_game.map", "Map", 210f),
                    ("endgamestatistics.players", "Players", 84f), ("ui.load_game.game_time", "Game time", 100f),
                    ("ui.load_game.saved", "Saved", 158f)
                };
            table.SetColumns(columns.Select((column, index) =>
            {
                (string? key, string fallback, float width) = column;
                return new C3TableColumn(() => Cell(key == null ? string.Empty : text.Key(key, fallback), 0), width)
                    { Stretch = width == 0, Divider = false, JoinsSkin = index > 0, Inset = key != null };
            }).ToArray());
            List = table.Rows;
            List.name = "files-list";
            List.style.paddingTop = (float)C3Space.Inset;
            List.SelectionChanged += index =>
            {
                Entry? entry = index >= 0 ? rows[index] : null;
                if (entry == selected) return;
                Show(entry);
                chosenByList = populating;
                if (!populating) SelectionChanged?.Invoke();
            };
            // A click on the row the list chose makes it the player's.
            List.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button == 0) Pick();
            });
            List.Activated += _ => Activate();

            detailsTitle = this.Q<Label>("details-title");
            detailsMeta = this.Q<Label>("details-meta");
            detailsBody = this.Q("details-body");
            description = this.Q<Label>("description");
            description.enableRichText = false;
            images = this.Q("images");
            preview = this.Q<Image>("preview");
            minimap = this.Q<Image>("minimap");
            foreach (Image image in new[] { preview, minimap })
                image.parent.RegisterCallback<GeometryChangedEvent>(_ => Fit(image));
            C3ScrollView detailsScroll = this.Q<C3ScrollView>("details-scroll");
            detailsScroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            detailsScroll.verticalScrollerVisibility = ScrollerVisibility.Auto;
            // The rail goes with the scroller: only details that overflow have them.
            var detailsRail = new C3Rule { Orientation = C3RuleOrientation.Vertical, style = { width = 4 } };
            detailsScroll.VerticalRail.Add(detailsRail);
            void ShowRail(GeometryChangedEvent _) => detailsRail.style.display =
                Shown(detailsScroll.contentContainer.layout.height > detailsScroll.contentViewport.layout.height);
            detailsScroll.contentContainer.RegisterCallback<GeometryChangedEvent>(ShowRail);
            detailsScroll.contentViewport.RegisterCallback<GeometryChangedEvent>(ShowRail);
            previewPlaceholder = this.Q("preview-placeholder");
            minimapPlaceholder = this.Q("minimap-placeholder");
            facts = this.Q<C3Flex>("facts");
            // The scrollbar narrows the grid when the details overflow.
            facts.RegisterCallback<GeometryChangedEvent>(_ => Arrange());
            playersSection = this.Q("players-section");
            playersTitle = this.Q<Label>("players-title");
            players = this.Q<C3Flex>("players");
            rulesSection = this.Q("rules-section");
            rules = this.Q<C3Flex>("rules");
            addonsSection = this.Q("addons-section");
            addons = this.Q<C3Flex>("addons");
            foreach (string title in new[] { "details-title", "details-meta", "sort-label", "kind-label" })
                this.Q<Label>(title).AddToClassList(Text);
            C3UiText.ApplyKey(this.Q<Label>("rules-title"), "ui.load_game.rules", "Rules", text);
            C3UiText.ApplyKey(this.Q<Label>("addons-title"), "ui.load_game.addons", "Addons", text);
            C3UiText.ApplyKey(this.Q<Label>("sort-label"), "ui.load_game.sort", "Sort", text);
            C3UiText.ApplyKey(this.Q<Label>("kind-label"), "ui.load_game.kind", "Show", text);
            notice = new C3ScreenNotice(this);

            DeleteButton = this.Q<C3Button>("delete");
            DeleteButton.SetCaptionKey("loadgame.delete", "Delete");
            DeleteButton.clicked += ConfirmDelete;
            StatisticsButton = this.Q<C3Button>("statistics");
            StatisticsButton.SetCaptionKey("endgamestatistics.header", "Statistics");
            StatisticsButton.clicked += () => Request(StatisticsRequested);
            WatchButton = this.Q<C3Button>("watch");
            WatchButton.SetCaptionKey("ui.load_game.watch", "Watch");
            WatchButton.clicked += () => Request(WatchRequested);
            ContinueButton = this.Q<C3Button>("continue");
            ContinueButton.SetCaptionKey("menu.btn.continue", "Continue");
            ContinueButton.clicked += Continue;
            LoadButton = this.Q<C3Button>("load");
            LoadButton.SetCaptionKey("loadgame.load", "Load");
            LoadButton.clicked += TriggerLoad;
            C3Button openFolder = this.Q<C3Button>("open-folder");
            openFolder.SetCaptionKey("ui.folders.open", "Open folder");
            openFolder.style.display = Shown(!missionsOnly);
            if (missionsOnly)
            {
                this.Q("bottom-bar").style.justifyContent = Justify.FlexEnd;
            }
            openFolder.clicked += () =>
            {
                (string shown, string? file) = OpenFolderTarget;
                C3FileBrowser.Open(shown, file);
            };

            // Which checkpoint Continue takes, at the foot of the details: every save
            // and autosave in the file, the one written last first.
            CheckpointSelect = new C3Select { name = "checkpoint", TranslateChoices = false };
            CheckpointSelect.style.flexGrow = 1;
            CheckpointSelect.RegisterValueChangedCallback(_ =>
            {
                if (!fillingCheckpoints) Show(selected);
            });
            checkpointLabel = new Label { name = "checkpoint-label" };
            checkpointLabel.AddToClassList(Text);
            C3UiText.ApplyKey(checkpointLabel, "ui.load_game.checkpoint", "Checkpoint", text);
            checkpointRow = new C3Flex { name = "checkpoint-row", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Panel };
            checkpointRow.Add(checkpointLabel);
            checkpointRow.Add(CheckpointSelect);
            checkpointRow.style.flexShrink = 0;

            DifficultySelect = new C3Select { name = "difficulty", TranslateChoices = false };
            DifficultySelect.style.flexGrow = 1;
            DifficultySelect.choices = new List<string>
            {
                text.Key("ui.mission.difficulty.easy", "Easy"),
                text.Key("ui.mission.difficulty.normal", "Normal"),
                text.Key("ui.mission.difficulty.hard", "Hard"),
                text.Key("ui.mission.difficulty.very_hard", "Very Hard")
            };
            DifficultySelect.index = 1;
            difficultyLabel = new Label { name = "difficulty-label" };
            difficultyLabel.AddToClassList(Text);
            C3UiText.ApplyKey(difficultyLabel, "ui.mission.difficulty", "Difficulty", text);
            difficultyRow = new C3Flex { name = "difficulty-row", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Panel };
            difficultyRow.Add(difficultyLabel);
            difficultyRow.Add(DifficultySelect);
            difficultyRow.style.flexShrink = 0;
            difficultyRow.style.display = DisplayStyle.None;

            detailsFooter = this.Q<C3Flex>("details-footer");
            C3Flex footerBody = this.Q<C3Flex>("details-footer-body");
            footerBody.Add(checkpointRow);
            footerBody.Add(difficultyRow);
            // A file still held open says why it cannot be used in the
            // checkpoint's place.
            inProgressNote = new Label { name = "in-progress-note", enableRichText = false };
            inProgressNote.AddToClassList(Text);
            inProgressNote.AddToClassList("c3-load-game-in-progress-note");
            inProgressNote.style.flexShrink = 0;
            footerBody.Add(inProgressNote);
            // A save without the replay from the match's start says so where
            // it is picked: a match continued from it cannot have more.
            replayNote = new Label { name = "replay-note", enableRichText = false };
            replayNote.AddToClassList(Text);
            replayNote.AddToClassList("c3-load-game-in-progress-note");
            replayNote.style.flexShrink = 0;
            footerBody.Add(replayNote);

            Localize();
            Show(null);
            RegisterCallback<AttachToPanelEvent>(_ => LoadPresets());
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                presetCancellation?.Cancel();
                presetCancellation = null;
                ReleasePreview();
            });
        }

        public C3Modal Modal { get; }
        public C3Input Search { get; }
        public C3Select SortSelect { get; }
        public C3Select KindSelect { get; }
        public C3SelectableList List { get; }
        public C3Button DeleteButton { get; }
        public C3Button WatchButton { get; }
        public C3Button StatisticsButton { get; }
        public C3Button ContinueButton { get; }
        public C3Select CheckpointSelect { get; }
        public C3Select DifficultySelect { get; }
        public int SelectedDifficulty => Math.Clamp(DifficultySelect.index, 0, 3);

        // The checkpoint Continue, or the editor's Edit, takes: the selected
        // file's that the select shows; null for a file without one.
        public C3MatchListingCheckpoint? SelectedCheckpoint =>
            CheckpointSelect.index >= 0 && CheckpointSelect.index < shownCheckpoints.Count
                ? shownCheckpoints[CheckpointSelect.index]
                : null;
        public C3Button LoadButton { get; }
        public C3ConfirmDialog? Confirmation => confirmation;
        public string? SelectedPath => selected?.Path;
        // The selected row's Game time column.
        public string? SelectedGameTime => selected?.GameTime;
        // What Open folder shows: the selected file in its own folder (a
        // room's file is on its server), else the folder of the kind shown.
        internal (string Folder, string? File) OpenFolderTarget => selected is { Room: false } entry
            ? (System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(entry.Path))!, System.IO.Path.GetFullPath(entry.Path))
            : (ShownKind == FileKind.Maps ? process.UserData.Maps : Folder, null);
        public string? SelectedName => selected?.Name;
        internal string? SelectedSaveName => selected is { SavedMap: not null } entry
            ? System.IO.Path.GetFileNameWithoutExtension(entry.Path)
            : SelectedName;
        // The selected battle's side names by map player (C3MissionFile.Sides).
        public IReadOnlyDictionary<string, string>? SelectedSides => selected?.Sides;
        // A row the player picked; the list's own choice on filling is not one.
        public event Action? SelectionChanged;
        public event Action? SaveActivated;
        // The map editor coordinates deletion with its own autosave.
        internal Func<string, Task>? DeleteMapAsync { get; set; }

        // Done when the files and maps are listed.
        public Task Loaded { get; private set; } = Task.CompletedTask;

        // An original map's path.
        public event Action<string>? LoadRequested;
        // A campaign mission launch: map path, campaign ID, mission ID, difficulty (0..3).
        public event Action<string, string, string, int>? MissionRequested;
        // A match file's path.
        public event Action<string>? WatchRequested;
        // A match file and the checkpoint's tick; null takes the last saved.
        // A match file, its checkpoint, and whether it goes on in a cut copy
        // (C3MatchFiles.Fork) made when the match starts, not here.
        public event Action<string, ulong?, bool>? ContinueRequested;
        // Picking in a hosted room: one of the server's own matches
        // (SetRoomMatches) by file name, and the checkpoint's tick.
        public event Action<string, ulong?>? RoomContinueRequested;
        // A match file whose statistics to show.
        public event Action<string>? StatisticsRequested;
        // Off over a running match, whose content a file's statistics would replace.
        public bool OffersStatistics { get; set; } = true;
        // The file the match under the screen plays from, which stays
        // undeleted while it reads it.
        public string? HeldPath { get; set; }
        public event Action? BackRequested;

        public void Localize() =>
            Search.Q<TextField>().textEdition.placeholder = mode switch
            {
                C3LoadGameMode.Missions => text.Key("ui.mission.search", "Search missions…"),
                C3LoadGameMode.Edit or C3LoadGameMode.PickSave => text.Key("ui.load_game.search_files", "Search files…"),
                C3LoadGameMode.Save when savingMaps => text.Key("ui.load_game.search_maps", "Search maps…"),
                _ => text.Key("ui.load_game.search", "Search saves…")
            };

        // Filters at once, without the typing delay.
        public void SetSearchText(string value)
        {
            Search.SetValueWithoutNotify(value ?? string.Empty);
            Populate();
        }

        // index counts the listed files and maps, not the headings.
        public void Select(int index)
        {
            if (selectable[index] == List.selectedIndex) Pick();
            else List.Select(selectable[index]);
        }

        private void Pick()
        {
            if (!chosenByList || selected == null) return;
            chosenByList = false;
            SelectionChanged?.Invoke();
        }

        public void SetMatches(IReadOnlyList<C3MatchListing> matches)
        {
            LoadPresets();
            files = (matches ?? throw new ArgumentNullException(nameof(matches))).Where(Listed)
                .Select(listing => Translated(new Entry(listing, presets))).ToList();
            Populate();
        }

        // A hosted room's controller picks from its server's own matches too,
        // listed apart from this player's files.
        public void SetRoomMatches(IReadOnlyList<C3MatchListing> matches)
        {
            LoadPresets();
            roomFiles = (matches ?? throw new ArgumentNullException(nameof(matches))).Where(Listed)
                .Select(listing => Translated(new Entry(listing, presets) { Room = true })).ToList();
            Populate();
        }

        // The selected match on the loading screen: its players, settings
        // and minimap. A replay shows every nation; a continued match only
        // its player's side's, that player being the one the minimap keeps.
        public void ShowIn(C3LoadingScreen loading, bool replay)
        {
            if (selected is not { Listing: { Problem: null } listing } entry) return;
            C3MatchFilePlayer[] all = listing.Meta.players;
            int[] teams = all.Select(player => player.team).ToArray();
            int? local = replay ? null : Array.FindIndex(all, player => player.slot == minimapPlayer);
            IEnumerable<(string, string)> settings = entry.Setup is { } setup
                ? C3MatchSettingsPanel.LoadingSettings(text, presets, setup, listing.Meta.mapLabels)
                : new[]
                {
                    (text.Key("ui.load_game.map", "Map"), entry.Map),
                    (text.Key("ui.load_game.size", "Size"), entry.Size)
                };
            loading.ShowMatch(process, all.Select((player, index) => new C3LoadingPlayer(text.FilePlayerName(player, process.Settings.Current),
                    C3LoadingScreen.Allied(teams, local, index) ? CountryOf(text, player, entry.HiddenNations) : "?", player.team,
                    player.color, text.FileBotLabel(player))).ToList(), settings, loadingMinimap?.Invoke());
        }

        public void ShowLaunching()
        {
            SetEnabled(false);
            notice.Show(string.Empty);
        }

        public void ShowProgress(string message) => notice.Show(message, progress: true);

        public void UpdateProgress(string message) => notice.UpdateProgress(message);

        public void HideNotice() => notice.Hide();

        public void ShowLaunchFailure(string message, string? details = null)
        {
            SetEnabled(true);
            // The notice hands focus back to the list when it closes.
            List.Focus();
            notice.Show(message, details);
        }

        private async Task LoadAsync(string gameRoot)
        {
            LoadPresets();
            C3MatchPresets shownPresets = presets;
            string saved = Folder;
            string ours = process.UserData.Maps;
            string locale = process.Settings.Current.Locale;
            IReadOnlyDictionary<string, C3MissionProgressRecord>? missionProgress =
                missionsOnly ? process.CampaignProgress.ReadAll() : null;
            (List<Entry> Files, List<Entry> Maps, List<C3MissionFile> Battles, List<C3CampaignFile> Campaigns) read;
            try
            {
                read = await InTurn(() =>
                {
                    if (missionsOnly)
                    {
                        List<C3CampaignFile> missionCampaigns = new();
                        return (new List<Entry>(), new List<Entry>(), new List<C3MissionFile>(), missionCampaigns);
                    }

                    List<Entry> listed = savingMaps ? new() : C3MatchFiles.List(saved, quiet: picking || editing, cached: true)
                        .Where(Listed).Select(listing => new Entry(listing, shownPresets)).ToList();
                    var maps = new List<Entry>();
                    if (savingMaps || editing || picking)
                        maps.AddRange(C3MapFiles.List(ours, includeUnreadable: savingMaps || editing)
                            .Select(map => new Entry(new C3MapFileEntry(map))));
                    List<C3MissionFile> battles = new();
                    return (listed, maps, battles, new List<C3CampaignFile>());
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 cannot list the saved matches: {exception.Message}");
                read = (new List<Entry>(), new List<Entry>(), new List<C3MissionFile>(), new List<C3CampaignFile>());
            }

            files = read.Files.Select(entry => Translated(presets != shownPresets && entry.Listing is { } file
                ? new Entry(file, presets) : entry)).ToList();
            maps = read.Maps.Select(entry =>
            {
                entry.Localize(text, picking);
                return entry;
            }).ToList();
            ShowMissionFiles(read.Battles, read.Campaigns);
            Populate();
            WatchUnfinished();
        }

        // Picking lists only the files that continue, unreadable ones not at all.
        private bool Listed(C3MatchListing listing) => !C3MapFiles.IsMap(listing.Path) &&
            (!(picking || editing) || listing.HasWorldSnapshot);

        private IEnumerable<Entry> MapEntries(IReadOnlyList<C3MapFileEntry> maps,
            IReadOnlyList<C3MissionFile> battles, IReadOnlyList<C3CampaignFile> campaigns, string? gameRoot = null)
        {
            var catalog = new Dictionary<string, (string Title, string Campaign)>(StringComparer.OrdinalIgnoreCase);
            if (editing || picking)
            {
                foreach (C3MissionFile battle in battles)
                    catalog.TryAdd(C3MissionFiles.FullMapPath(battle.Path), (battle.Name, string.Empty));
                foreach (C3CampaignFile campaign in campaigns)
                    foreach (C3MissionFile mission in campaign.Missions)
                        catalog.TryAdd(C3MissionFiles.FullMapPath(mission.Path), (mission.Name, campaign.Name));
            }

            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (C3MapFileEntry map in maps)
            {
                if (map.Saved != null || catalog.Count == 0)
                {
                    yield return new Entry(map);
                    continue;
                }

                string path = C3MissionFiles.FullMapPath(map.Path);
                listed.Add(path);
                if (!catalog.TryGetValue(path, out var named)) yield return new Entry(map);
                else if (editing) yield return new Entry(map, named.Title, named.Campaign);
            }

            // A DLC's mission can live outside the base maps folder.
            if (!editing || gameRoot == null) yield break;
            foreach (var (path, named) in catalog)
            {
                if (listed.Contains(path) || !File.Exists(path)) continue;
                string name = System.IO.Path.ChangeExtension(System.IO.Path.GetRelativePath(gameRoot, path), null).Replace('\\', '/');
                yield return new Entry(new C3MapFileEntry(path, name, File.GetLastWriteTime(path)), named.Title, named.Campaign);
            }
        }

        private void ShowMissionFiles(IReadOnlyList<C3MissionFile> battles, IReadOnlyList<C3CampaignFile> campaigns)
        {
            this.battles = battles.Select(battle => Translated(new Entry(battle))).ToList();
            this.campaigns = campaigns.Select(campaign => (campaign.Name,
                campaign.Missions.Select(mission => Translated(new Entry(mission, campaign))).ToList())).ToList();
        }

        private Entry Translated(Entry entry)
        {
            entry.Localize(text);
            return entry;
        }

        // Load Game continues an undecided save of one human; a Custom Game or a room
        // continues any save with a world snapshot.
        private bool Continuable(C3MatchListing? listing) => listing is { Problem: null } && mode switch
        {
            C3LoadGameMode.Load => listing.CanContinue,
            C3LoadGameMode.PickSave => listing.HasWorldSnapshot,
            _ => false
        };

        private void Request(Action<string>? request)
        {
            if (selected != null) request?.Invoke(selected.Path);
        }

        private void TriggerLoad()
        {
            if (selected == null) return;
            if (missionsOnly && MissionRequested != null)
            {
                MissionRequested.Invoke(selected.Path, selected.CampaignId, selected.MissionId, SelectedDifficulty);
                return;
            }
            LoadRequested?.Invoke(selected.Path);
        }

        // Continue takes the checkpoint the select shows. From one with a
        // later checkpoint after it, a paper asks first: continuing here cuts
        // the file back to it, continuing as a new match keeps the file and
        // goes on in a copy. Destructive left, Cancel, the safe choice
        // rightmost.
        private void Continue()
        {
            if (selected is not { Listing: { } listing } entry || confirmation != null) return;
            // The room's server goes on in a new file whichever checkpoint it takes.
            if (entry.Room)
            {
                RoomContinueRequested?.Invoke(entry.Path, SelectedCheckpoint?.Tick);
                return;
            }

            if (SelectedCheckpoint is not { } checkpoint || !listing.Checkpoints.Any(each => each.Tick > checkpoint.Tick))
            {
                ContinueRequested?.Invoke(entry.Path, SelectedCheckpoint?.Tick, false);
                return;
            }

            TimeSpan time = TimeSpan.FromSeconds(checkpoint.GameSeconds);
            confirmation = new C3ConfirmDialog(text.Key("menu.btn.continue", "Continue"),
                text.Key("ui.load_game.continue_older",
                        "Continuing here from %time% drops everything after it in this match. A new match keeps it.")
                    .Replace("%time%", $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"),
                text.Key("ui.load_game.continue_new", "New match"), text.Key("btn.cancel", "Cancel"));
            confirmation.AddAction(text.Key("ui.load_game.continue_here", "Continue here"), () =>
            {
                CloseConfirmation();
                ContinueRequested?.Invoke(entry.Path, checkpoint.Tick, false);
            });
            confirmation.Confirmed += () =>
            {
                CloseConfirmation();
                ContinueRequested?.Invoke(entry.Path, checkpoint.Tick, true);
            };
            confirmation.Cancelled += CloseConfirmation;
            confirmation.Open(this);
        }

        // A file its server still holds open, this game's or one that plays
        // on without it, shows Watch, Continue and Delete disabled until the
        // server lets go. One left unfinished (its server crashed, or the
        // match was quit undecided) is used like any other: Watch plays it
        // to its last recorded tick.
        private bool Deletable(Entry? entry) =>
            !picking && entry is { Room: false } && (entry.SavedMap != null || entry.Listing != null);

        private bool Held(Entry? entry) => entry != null && HeldPath != null && string.Equals(
            System.IO.Path.GetFullPath(entry.Path), System.IO.Path.GetFullPath(HeldPath), StringComparison.OrdinalIgnoreCase);

        private void ShowActions(Entry? entry)
        {
            C3MatchListing? listing = entry?.Listing;
            bool free = listing is not { InProgress: true };
            DeleteButton.style.display = Shown(Deletable(entry));
            DeleteButton.SetEnabled(Deletable(entry) && free && !Held(entry));
            WatchButton.style.display = Shown(mode == C3LoadGameMode.Load && listing is { Problem: null, CanWatch: true });
            WatchButton.SetEnabled(free);
            ContinueButton.style.display = Shown(Continuable(listing));
            ContinueButton.SetEnabled(free);
        }

        // A file with no replay, or one that starts after the match's
        // start; null when its replay is whole or not read yet.
        private string? ReplayNote(C3MatchListing listing)
        {
            if (!listing.CanWatch)
                return text.Key("ui.load_game.no_replay_note",
                    "This save holds no replay. A match continued from it is recorded from its checkpoint on.");
            if (listing.Meta.replayStart <= 0) return null;
            TimeSpan time = TimeSpan.FromSeconds((double)listing.Meta.replayStart / Math.Max(1, listing.Meta.ticksPerSecond));
            return text.Key("ui.load_game.replay_from_note",
                    "This save holds the replay from %time% on. A match continued from it is recorded from there.")
                .Replace("%time%", $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}");
        }

        private string InProgressNote => text.Key("ui.load_game.in_progress_note",
            "The match is still running. Watch, Continue and Delete open once it ends.");

        // A server finishes or lets go of its file after the player left it,
        // while this screen is open: every UnfinishedPollMs the unfinished
        // files are checked off the main thread, whether a server holds them,
        // and listed again once one changed. Not on their writes: a relist
        // reloads the selected preview, and a running match autosaves.
        private void WatchUnfinished()
        {
            var watched = new List<(string Path, bool InProgress)>();
            foreach (Entry entry in files)
                if (entry.Listing is { Unfinished: true } listing) watched.Add((entry.Path, listing.InProgress));
            unfinishedPoll?.Pause();
            if (watched.Count == 0) return;
            bool checking = false;
            unfinishedPoll = schedule.Execute(async () =>
            {
                if (relisting || checking) return;
                checking = true;
                bool changed;
                try
                {
                    changed = await InTurn(() => watched.Any(file => C3MatchFiles.HeldOpen(file.Path) != file.InProgress));
                }
                finally { checking = false; }
                if (!changed || relisting || panel == null) return;
                unfinishedPoll!.Pause();
                _ = RelistAsync();
            }).Every(UnfinishedPollMs);
        }

        // Runs work off the main thread once the screen's earlier file work
        // has ended, failed or not.
        private Task<T> InTurn<T>(Func<T> work)
        {
            Task<T> next = fileTurn.ContinueWith(_ => work(), System.Threading.CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
            fileTurn = next;
            return next;
        }

        private async Task RelistAsync()
        {
            relisting = true;
            try
            {
                string saved = Folder;
                List<C3MatchListing> listed = await InTurn(() => C3MatchFiles.List(saved, quiet: picking, cached: true));
                if (panel != null) SetMatches(listed);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 cannot list the saved matches: {exception.Message}");
            }
            finally
            {
                relisting = false;
                if (panel != null) WatchUnfinished();
            }
        }

        // Enter or a double click: the row's first offered action.
        private void Activate()
        {
            if (!enabledInHierarchy || confirmation != null) return;
            if (saving)
            {
                SaveActivated?.Invoke();
                return;
            }
            foreach (C3Button button in new[] { ContinueButton, WatchButton, LoadButton })
            {
                if (button.style.display == DisplayStyle.None || !button.enabledInHierarchy) continue;
                if (button == ContinueButton) Continue();
                else if (button == WatchButton) Request(WatchRequested);
                else TriggerLoad();
                return;
            }
        }

        // Off the main thread. An install without maps still lists its files.
        internal static List<C3MapFileEntry> FindMaps(string gameRoot)
        {
            string mapsRoot = C3Assets.C3AssetSet.ForGameRoot(gameRoot).Data.MapsFolder;
            var entries = new List<C3MapFileEntry>();
            if (!Directory.Exists(mapsRoot))
            {
                Debug.LogWarning($"C3 lists no maps: {mapsRoot} was not found.");
                return entries;
            }

            try
            {
                foreach (string path in Directory.EnumerateFiles(mapsRoot, "*.map", SearchOption.AllDirectories))
                {
                    string relativePath = System.IO.Path.GetRelativePath(mapsRoot, path).Replace('\\', '/');
                    entries.Add(new C3MapFileEntry(System.IO.Path.GetFullPath(path),
                        relativePath[..^System.IO.Path.GetExtension(relativePath).Length], File.GetLastWriteTime(path)));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 cannot list the maps in {mapsRoot}: {exception.Message}");
            }

            return entries;
        }

        private void Populate() => Populate(null);

        private void Populate(int? deletedIndex)
        {
            searchUpdate.Pause();
            string? keep = selected?.Path;
            string query = Search.value.Trim();
            string fileQuery = C3FileResolver.Normalise(query);
            bool Matches(Entry entry) => query.Length == 0 || entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                         entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                         entry.FileName.Contains(fileQuery, StringComparison.OrdinalIgnoreCase);
            int sort = Math.Max(0, SortSelect.index);
            FileKind kind = ShownKind;
            bool Kind(Entry entry) => kind switch
            {
                FileKind.Saves => entry.Listing is { } listing &&
                    (mode == C3LoadGameMode.Load ? listing.Checkpoints.Count > 0 : listing.HasWorldSnapshot),
                FileKind.Replays => entry.Listing is { CanWatch: true },
                FileKind.Maps => entry.SavedMap != null,
                _ => kind == FileKind.All
            };
            IEnumerable<Entry> Sorted(IEnumerable<Entry> entries) => sort switch
            {
                1 => entries.OrderBy(entry => entry.Date),
                2 => entries.OrderBy(entry => entry.Title, StringComparer.OrdinalIgnoreCase),
                _ => entries.OrderByDescending(entry => entry.Date)
            };

            DateTime today = DateTime.Today;
            List<Entry> shown = files.Concat(maps.Where(entry => entry.SavedMap != null)).Where(Matches).Where(Kind).ToList();
            var groups = new List<(string Heading, List<Entry> Entries)>
            {
                ("@ui.load_game.today", Sorted(shown.Where(entry => entry.Date.Date == today)).ToList()),
                ("@ui.load_game.yesterday", Sorted(shown.Where(entry => entry.Date.Date == today.AddDays(-1))).ToList()),
                ("@ui.load_game.earlier", Sorted(shown.Where(entry => entry.Date.Date < today.AddDays(-1) ||
                    entry.Date.Date > today)).ToList())
            };
            if (sort == 1) groups.Reverse();

            List.Clear();
            rows.Clear();
            selectable.Clear();
            void Heading(Label title, string style)
            {
                title.AddToClassList(Text);
                title.AddToClassList(style);
                List.AddHeading(title);
                rows.Add(null);
            }
            void Add(List<Entry> entries)
            {
                foreach (Entry entry in entries)
                {
                    selectable.Add(rows.Count);
                    entry.Row ??= Row(entry);
                    List.AddRow(entry.Row);
                    rows.Add(entry);
                }
            }
            void Section(string heading)
            {
                var title = new C3LocalizedLabel(heading);
                // Groups are 12px apart.
                if (rows.Count > 0) title.style.marginTop = (float)C3Space.Gap;
                // Not the list's text class: its colour would win over the shared title's.
                title.AddToClassList("c3-load-game-heading");
                title.AddToClassList("c3-section-title");
                List.AddHeading(title);
                rows.Add(null);
            }
            void Group(string heading, List<Entry> entries)
            {
                if (entries.Count == 0) return;
                Section(heading);
                Add(entries);
            }

            Group("@ui.load_game.room_matches", Sorted(roomFiles.Where(Matches).Where(Kind)).ToList());
            foreach ((string heading, List<Entry> entries) in groups)
                Group(heading, entries);
            // Battles and campaigns keep the original's order, as its lists do.
            if (kind is FileKind.All or FileKind.Battles)
                Group(KindKey(FileKind.Battles), battles.Where(Matches).ToList());
            List<(string Name, List<Entry> Missions)> shownCampaigns = campaigns
                .Select(campaign => (campaign.Name, campaign.Missions.Where(Matches).Where(Kind).ToList()))
                .Where(campaign => campaign.Item2.Count > 0).ToList();
            if (shownCampaigns.Count > 0)
            {
                if (!missionsOnly)
                    Section("@ui.load_game.campaigns");
                foreach ((string name, List<Entry> missions) in shownCampaigns)
                {
                    var title = new Label { enableRichText = false };
                    C3UiText.Literal(title, name);
                    Heading(title, "c3-load-game-campaign");
                    Add(missions);
                }
            }
            if (kind is FileKind.All or FileKind.OriginalMaps)
                Group(KindKey(FileKind.OriginalMaps), Sorted(maps.Where(entry => entry.SavedMap == null).Where(Matches)).ToList());

            if (rows.Count == 0)
            {
                var empty = new C3LocalizedLabel("@ui.load_game.empty") { name = "empty" };
                empty.AddToClassList(Text);
                empty.AddToClassList("c3-load-game-empty");
                List.AddHeading(empty);
                rows.Add(null);
            }

            int index = rows.FindIndex(entry => entry != null && entry.Path == keep);
            if (index < 0 && keep == null && !string.IsNullOrEmpty(OpenOn))
            {
                index = rows.FindIndex(entry => entry != null && (entry.Path == OpenOn ||
                    entry.MissionId.Length > 0 && entry.MissionId.Equals(OpenOn, StringComparison.OrdinalIgnoreCase)));
                if (OpenOnNext && index >= 0 && index + 1 < rows.Count && rows[index + 1] is { } next &&
                    next.CampaignId.Length > 0 && next.CampaignId == rows[index]!.CampaignId)
                    index++;
            }
            if (index < 0 && selectable.Count > 0)
                index = selectable[Math.Min(deletedIndex ?? 0, selectable.Count - 1)];
            populating = true;
            List.Select(index);
            populating = false;
        }

        private VisualElement Row(Entry entry)
        {
            if (entry.Original)
            {
                var row = new C3Flex
                {
                    Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Gap, Padding = new C3Insets(C3Space.None, C3Space.Inset)
                };
                row.AddToClassList("c3-load-game-row");
                // A mission's name is long and its other columns empty: it takes the row.
                Label battle = Cell(entry.Name, 0);
                // A campaign's missions sit under its name.
                if (entry.Campaign.Length > 0) row.style.paddingLeft = (float)C3Space.Inset + (float)C3Space.Gap;
                row.Add(battle);
                if (entry.Problem == null)
                {
                    if (entry.Completed)
                    {
                        battle.style.flexGrow = 0;
                        Label done = Cell("(" + text.Key("ui.mission.completed", "completed") + ")", 0);
                        done.style.flexGrow = 0;
                        done.AddToClassList("c3-load-game-good");
                        KeepWhole(done, battle);
                        row.Add(done);
                    }
                    return row;
                }
                row.AddToClassList("c3-load-game-row-unusable");
                battle.style.flexGrow = 0;
                Label reason = Cell("(" + (entry.Locked
                    ? text.Key("ui.load_game.locked", "locked")
                    : text.Key("ui.load_game.unavailable", "unavailable")) + ")", 0);
                reason.style.flexGrow = 0;
                reason.AddToClassList("c3-load-game-unusable");
                KeepWhole(reason, battle);
                row.Add(reason);
                return row;
            }
            var name = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            Label title = Cell(entry.Title, 0);
            title.style.flexGrow = 0;
            name.Add(title);
            VisualElement cells = table.Row(Icons(entry), name, Cell(entry.Map, 0),
                Cell(entry.Players, 0), Cell(entry.GameTime, 0), Cell(SavedOf(entry), 0));
            cells.AddToClassList("c3-load-game-row");
            bool unreadable = (entry.Listing ?? entry.SavedMap)?.Problem != null;
            if (unreadable || (entry.Listing ?? entry.SavedMap) is { Compatible: false })
            {
                if (unreadable) cells.AddToClassList("c3-load-game-row-unusable");
                string reason = unreadable
                    ? text.Key("ui.load_game.unreadable", "unreadable")
                    : text.Key("ui.load_game.incompatible", "incompatible");
                Label suffix = Cell("(" + reason + ")", 0);
                suffix.AddToClassList("c3-load-game-unusable");
                name.Add(suffix);
            }
            else if (entry.Unplayable)
            {
                cells.AddToClassList("c3-load-game-row-unusable");
                Label suffix = Cell("(" + text.Key("ui.load_game.unplayable", "not playable") + ")", 0);
                suffix.AddToClassList("c3-load-game-unusable");
                name.Add(suffix);
            }
            else if (entry.Listing is { Unfinished: true } unfinished)
            {
                Label suffix = Cell("(" + (unfinished.InProgress
                    ? text.Key("ui.load_game.in_progress", "in progress")
                    : text.Key("ui.load_game.unfinished", "unfinished")) + ")", 0);
                suffix.AddToClassList("c3-load-game-unfinished");
                name.Add(suffix);
            }
            return cells;
        }

        // Fixed slots, so one meaning always lines up in one place: how the
        // file goes on (a save, autosaves only or a replay only), online,
        // cheats, finished.
        private VisualElement Icons(Entry entry)
        {
            var icons = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            icons.style.paddingLeft = (float)C3Space.Inset;
            C3MatchListing? listing = entry.Listing;
            if (listing?.Problem != null) return icons;
            (string Icon, string Key, string Fallback)? kind = entry.SavedMap != null ? ("saved-map", "ui.load_game.icon_saved_map", "Saved map")
                : listing == null ? ("original-map", "ui.load_game.icon_original_map", "Original map")
                : listing.Save != null ? ("save", "ui.load_game.icon_save", "Saved by hand")
                : listing.Auto != null ? ("auto", "ui.load_game.icon_auto", "Autosaves only")
                : listing.CanWatch ? ("replay", "ui.load_game.icon_replay", "Replay only")
                : null;
            foreach ((string Icon, string Key, string Fallback)? slot in new[]
                     {
                         kind,
                         listing?.Meta.humans > 1 ? ("online", "ui.load_game.icon_online", "Online match") : null,
                         listing?.Cheats == true ? ("cheats", "ui.load_game.icon_cheats", "Cheats on") : null,
                         listing?.Meta.finished == true ? ("finished", "ui.load_game.icon_finished", "Match finished") : null
                     })
            {
                var icon = new VisualElement { pickingMode = PickingMode.Ignore };
                icon.AddToClassList("c3-load-game-icon");
                if (slot is { } shown)
                {
                    icon.AddToClassList("c3-load-game-icon-" + shown.Icon);
                    icon.pickingMode = PickingMode.Position;
                    string tip = text.Key(shown.Key, shown.Fallback);
                    iconTooltip.Bind(icon, () => C3TooltipContent.Text(tip));
                }
                icons.Add(icon);
            }
            return icons;
        }

        // width 0 takes the rest of the row.
        private static Label Cell(string text, float width)
        {
            var label = new Label(text) { enableRichText = false, pickingMode = PickingMode.Ignore };
            label.AddToClassList(Text);
            if (width > 0) label.style.width = width;
            else
            {
                label.style.flexGrow = 1;
                label.style.flexShrink = 1;
                label.style.minWidth = 0;
            }
            return label;
        }

        private void Show(Entry? entry)
        {
            selected = entry;
            C3MatchListing? listing = entry?.Listing;
            bool usable = listing is { Problem: null };
            bool loading = mode == C3LoadGameMode.Load;
            StatisticsButton.style.display = Shown(OffersStatistics && loading && usable && listing!.Meta.players.Any(player => player.statistics));
            ShowActions(entry);
            LoadButton.style.display = Shown(entry != null && (editing || missionsOnly || (loading || picking) && listing == null));
            if (editing) LoadButton.SetCaptionKey("ui.load_game.edit", "Edit");
            // The original's own label, in every language it ships.
            else if (missionsOnly) LoadButton.SetCaptionKey("campaignmenu.startmission", "Start Mission");
            else LoadButton.SetCaptionKey("loadgame.load", "Load");
            LoadButton.SetEnabled(entry?.Problem == null && listing is not { InProgress: true });
            ShowCheckpoints(entry);

            ReleasePreview();
            facts.Clear();
            rules.Clear();
            addons.Clear();
            factCells.Clear();
            arrangedWidth = float.NaN;
            foreach (IDisposable binding in valueTooltips) binding.Dispose();
            valueTooltips.Clear();
            valueTooltip.Hide();
            players.Clear();
            // A file name is not translated.
            C3UiText.Literal(detailsTitle, entry?.Title ?? string.Empty);
            // An original mission's campaign is a fact of its own: its name
            // leaves the heading to the mission's title.
            C3UiText.Literal(detailsMeta, entry is { Original: true } ? string.Empty : entry?.Campaign ?? string.Empty);
            detailsBody.style.display = Shown(entry != null);
            bool importedOriginalMap = entry != null && (entry.Original || (listing == null && entry.SavedMap == null));
            images.style.display = Shown(!importedOriginalMap);
            playersSection.style.display = Shown(listing is { Problem: null } && listing.Meta.players.Length > 0 ||
                entry?.SavedMap is { Meta: { players: { Length: > 0 } } });
            rulesSection.style.display = DisplayStyle.None;
            addonsSection.style.display = DisplayStyle.None;
            C3UiText.Literal(description, entry?.Description ?? string.Empty);
            description.style.display = Shown(entry is { Description: { Length: > 0 } });
            if (entry == null) return;
            factCells.Add(Cell(text.Key("ui.load_game.file", "File"), entry.FileName,
                "c3-load-game-secondary", wide: true));
            if (entry.Original)
            {
                // A mission's facts are whole rows whose values wrap: none is
                // shortened, in any language.
                var origFacts = new List<(string, string, string?)>
                {
                    (text.Key("ui.mission.campaign", "Campaign"), entry.Campaign ?? string.Empty, null)
                };
                if (entry.Completed)
                {
                    string diffName = entry.CompletedDifficulty >= 0 && entry.CompletedDifficulty < DifficultySelect.choices.Count
                        ? DifficultySelect.choices[entry.CompletedDifficulty]
                        : string.Empty;
                    string statusText = diffName.Length > 0
                        ? $"{text.Key("ui.mission.completed", "Completed")} ({diffName})"
                        : text.Key("ui.mission.completed", "Completed");
                    origFacts.Add((text.Key("ui.mission.progress", "Progress"), statusText, "c3-load-game-good"));
                }
                origFacts.Add((text.Key("ui.load_game.problem", "Problem"), entry.Problem ?? string.Empty, "c3-load-game-bad"));
                foreach ((string key, string value, string? valueClass) in origFacts)
                    if (value.Length > 0) factCells.Add(Cell(key, value, valueClass, wide: true, wrap: true));
                ShowGrids();
                return;
            }

            if (listing == null)
            {
                var mapFacts = new List<(string, string, string?)>
                {
                    (text.Key("ui.load_game.modified", "Modified"), entry.Day + " " + entry.Time, null)
                };
                if (entry.SavedMap is not { } map)
                {
                    AddFacts(mapFacts);
                    ShowGrids();
                    return;
                }

                mapFacts.Add((text.Key("ui.load_game.map", "Map"), entry.Name, null));
                mapFacts.Add((text.Key("ui.load_game.mode", "Mode"), entry.Mode, null));
                mapFacts.Add((text.Key("ui.load_game.size", "Size"), entry.Size, null));
                if (entry.Problem != null)
                    mapFacts.Add((text.Key("ui.load_game.problem", "Problem"), entry.Problem, "c3-load-game-bad"));
                AddFacts(mapFacts);
                ShowPlayers(map.Meta.players, Array.Empty<uint>(), played: false);
                ShowAddons(map.Meta.addons);
                ShowGrids();
                if (map.Problem == null) ShowPreview(map, null);
                return;
            }

            if (listing.Problem != null)
            {
                AddFacts(new[]
                {
                    (text.Key("ui.load_game.saved", "Saved"), SavedOf(entry), null),
                    (text.Key("ui.load_game.problem", "Problem"), text.Refusal(listing.Problem), (string?)"c3-load-game-bad")
                });
                ShowGrids();
                return;
            }

            C3MatchMeta meta = listing.Meta;
            string build = meta.build.Length > 7 ? meta.build[..7] : meta.build;
            string compatibility = listing.Compatible
                ? text.Key("ui.load_game.compatible", "compatible")
                : text.Key("ui.load_game.incompatible", "incompatible");
            var cells = new List<(string, string, string?)>
            {
                (text.Key("ui.load_game.saved", "Saved"), SavedOf(entry), null),
                (text.Key("ui.load_game.map", "Map"), entry.Map, null),
                (text.Key("ui.load_game.version", "Version"),
                    build.Length == 0 ? compatibility : build + " · " + compatibility,
                    listing.Compatible ? "c3-load-game-good" : "c3-load-game-bad"),
                (text.Key("ui.load_game.game_time", "Game time"), SelectedCheckpoint is { } checkpoint
                    ? GameTimeOf(TimeSpan.FromSeconds(checkpoint.GameSeconds))
                    : entry.GameTime, null),
                (text.Key("ui.load_game.mode", "Mode"), entry.Mode, null),
                (text.Key("ui.load_game.size", "Size"), entry.Size, null)
            };
            if (entry.Setup is { } setup)
            {
                foreach ((string setting, string value) in C3MatchSettingsPanel.MainSettings(text, presets, setup, meta.mapLabels))
                    cells.Add((setting, value, null));
            }

            AddFacts(cells);
            ShowPlayers(meta.players, entry.HiddenNations);
            // Only additional options that differ from their default are
            // rules: the picked checkpoint's, else the match's.
            C3MatchRules? shownRules = SelectedCheckpoint?.Rules ?? entry.Setup?.Rules;
            List<(string Option, string Value)> options = shownRules is { } changed
                ? C3MatchSettingsPanel.ChangedOptions(text, presets, changed)
                : new List<(string Option, string Value)>();
            foreach ((string option, string value) in options)
            {
                GridCell rule = Cell(option, value, null);
                Fill(rule.Key);
                Fill(rule.Value);
                Row(rules, rule, null, null);
            }
            rulesSection.style.display = Shown(options.Count > 0);
            ShowAddons(meta.addons);
            ShowGrids();

            // A room's match lives on its server: no images to read here.
            if (!entry.Room) ShowPreview(listing, SelectedCheckpoint?.Tick);
        }

        // The select lists a continuable file's checkpoints, each as kind,
        // game time and the time it was written, the last written first and
        // chosen; another file starts over at its own last.
        private void ShowCheckpoints(Entry? entry)
        {
            C3MatchListing? listing = entry?.Listing;
            bool inProgress = listing is { Problem: null, InProgress: true };
            inProgressNote.style.display = Shown(inProgress);
            if (inProgress) C3UiText.Literal(inProgressNote, InProgressNote);
            bool showDifficulty = missionsOnly && entry != null && entry.Problem == null;
            difficultyRow.style.display = Shown(showDifficulty);
            // The editor opens a match file at the checkpoint the select shows.
            bool continued = Continuable(listing);
            bool shown = !inProgress && (continued || editing && listing is { Problem: null, HasWorldSnapshot: true }) &&
                listing!.Checkpoints.Count > 0;
            checkpointRow.style.display = Shown(shown);
            string? replay = shown && continued ? ReplayNote(listing!) : null;
            replayNote.style.display = Shown(replay != null);
            if (replay != null) C3UiText.Literal(replayNote, replay);
            detailsFooter.style.display = Shown(shown || inProgress || showDifficulty);
            if (!shown)
            {
                shownCheckpoints = new List<C3MatchListingCheckpoint>();
                checkpointsOf = null;
                return;
            }
            if (checkpointsOf == entry!.Path) return;
            checkpointsOf = entry.Path;
            shownCheckpoints = listing!.Checkpoints.GroupBy(each => each.Tick).Select(same => same.First())
                .OrderByDescending(each => each.SavedAt).ToList();
            fillingCheckpoints = true;
            try
            {
                CheckpointSelect.choices = shownCheckpoints.Select(CheckpointText).ToList();
                CheckpointSelect.index = 0;
            }
            finally { fillingCheckpoints = false; }
        }

        private string CheckpointText(C3MatchListingCheckpoint checkpoint)
        {
            TimeSpan time = TimeSpan.FromSeconds(checkpoint.GameSeconds);
            DateTime written = checkpoint.SavedAt;
            // As the list's Saved column: a time today or yesterday, else a day.
            string when = written.Date >= DateTime.Today.AddDays(-1) && written.Date <= DateTime.Today
                ? written.ToString("HH:mm", CultureInfo.InvariantCulture)
                : written.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
            string kind = checkpoint.Auto
                ? text.Key("ui.load_game.checkpoint_autosave", "Autosave")
                : text.Key("ui.load_game.checkpoint_saved", "Save");
            return $"{kind} · {(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00} · {when}";
        }

        private static DisplayStyle Shown(bool shown) => shown ? DisplayStyle.Flex : DisplayStyle.None;

        private sealed class GridCell
        {
            public GridCell(VisualElement element, Label key, Label value, bool wide)
            {
                Element = element;
                Key = key;
                Value = value;
                Wide = wide;
            }

            public VisualElement Element { get; }
            public Label Key { get; }
            public Label Value { get; }
            public bool Wide { get; }
        }

        // The common addons the file records, each by name and recorded
        // version, marked where the player has no version that opens it; a legacy addon has no version to show.
        private void ShowAddons(C3MatchAddon[] recorded)
        {
            foreach (C3AddonNeed need in C3MatchAddons.Needs(recorded))
            {
                bool missing = C3AddonNeeds.Copy(process.Install, need) == null;
                string version = C3AddonPrompt.Legacy(need) ? string.Empty : need.Version;
                string marker = missing ? text.Key("ui.addons.needed.missing", "missing") : string.Empty;
                string value = version.Length > 0 && marker.Length > 0 ? version + " · " + marker : version + marker;
                GridCell addon = Cell(C3AddonPrompt.NameOf(process.Install, need), value, missing ? "c3-load-game-bad" : null);
                Fill(addon.Key);
                addon.Value.style.flexGrow = 0;
                addon.Value.style.flexShrink = 0;
                addon.Value.AddToClassList("c3-load-game-addon-version");
                Row(addons, addon, null, null);
            }

            addonsSection.style.display = Shown(addons.childCount > 0);
        }

        // Values long in some locale take a whole row.
        private string[] WideFacts => new[]
        {
            text.Key("ui.load_game.saved", "Saved"),
            text.Key("ui.load_game.modified", "Modified"),
            text.Key("ui.load_game.version", "Version"),
            text.Key("ui.load_game.map", "Map"),
            text.Key("ui.load_game.problem", "Problem")
        };

        // Empty values are left out.
        private void AddFacts(IEnumerable<(string Key, string Value, string? ValueClass)> cells)
        {
            string[] wide = WideFacts;
            foreach ((string key, string value, string? valueClass) in cells)
            {
                if (value.Length > 0) factCells.Add(Cell(key, value, valueClass, wide.Contains(key)));
            }
        }

        // A shortened label shows itself whole on hover. Long prose can wrap.
        private GridCell Cell(string key, string value, string? valueClass, bool wide = false, bool wrap = false)
        {
            var cell = new C3Flex
            {
                Direction = C3FlexDirection.Row, Align = wrap ? C3FlexAlign.Start : C3FlexAlign.Center, Gap = C3Space.Inset
            };
            Fill(cell);
            Label title = FactLabel(key, wrap: false);
            title.AddToClassList("c3-load-game-secondary");
            cell.Add(title);
            Label detail = FactLabel(value, wrap);
            detail.style.flexGrow = 1;
            detail.style.flexShrink = 1;
            detail.style.minWidth = 0;
            if (valueClass != null) detail.AddToClassList(valueClass);
            cell.Add(detail);
            return new GridCell(cell, title, detail, wide);
        }

        private static void Fill(VisualElement element)
        {
            element.style.flexGrow = 1;
            element.style.flexShrink = 1;
            element.style.flexBasis = 0;
            element.style.minWidth = 0;
        }

        // Facts keep their two equal columns regardless of value length.
        private void ShowGrids()
        {
            Put(Pair(), KeyWidths);
            if (facts.panel != null) schedule.Execute(Arrange);
        }

        private void Arrange()
        {
            float width = facts.contentRect.width;
            if (facts.panel == null || !(width > 0) || Mathf.Abs(width - arrangedWidth) < .5f) return;
            arrangedWidth = width;
            var rows = Pair();
            Put(rows, KeyWidthsOf(rows));
        }

        private List<(GridCell First, GridCell? Second)> Pair()
        {
            var rows = new List<(GridCell First, GridCell? Second)>();
            GridCell? pending = null;
            foreach (GridCell cell in factCells)
            {
                if (cell.Wide)
                {
                    if (pending != null) rows.Add((pending, null));
                    pending = null;
                    rows.Add((cell, null));
                }
                else if (pending == null) pending = cell;
                else
                {
                    rows.Add((pending, cell));
                    pending = null;
                }
            }

            if (pending != null) rows.Add((pending, null));
            return rows;
        }

        private float[] KeyWidthsOf(List<(GridCell First, GridCell? Second)> rows)
        {
            float Need(GridCell cell) => Mathf.Ceil(TextWidth(cell.Key));
            var widths = new[] { KeyWidths[0], KeyWidths[1] };
            foreach ((GridCell first, GridCell? second) in rows)
            {
                widths[0] = Mathf.Max(widths[0], Need(first));
                if (second != null) widths[1] = Mathf.Max(widths[1], Need(second));
            }

            return widths;
        }

        private void Put(List<(GridCell First, GridCell? Second)> rows, float[] keys)
        {
            facts.Clear();
            foreach ((GridCell first, GridCell? second) in rows) Row(facts, first, second, keys);
        }

        private static void Row(C3Flex grid, GridCell first, GridCell? second, float[]? keys)
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = CellGap };
            row.AddToClassList("c3-load-game-fact");
            // A wrapping value's row grows with its lines.
            if (first.Value.ClassListContains("c3-load-game-fact-wrapped"))
            {
                row.AddToClassList("c3-load-game-fact-wrapped");
                row.Align = C3FlexAlign.Start;
            }
            row.Add(first.Element);
            if (keys != null) first.Key.style.width = keys[0];
            if (second != null)
            {
                row.Add(second.Element);
                second.Key.style.width = keys![1];
            }

            if (grid.name == "facts" && second == null && !first.Wide)
                row.Add(new VisualElement { style = { flexGrow = 1, flexBasis = 0, minWidth = 0 } });
            grid.Add(row);
        }

        private static float TextWidth(Label label) => label.MeasureTextSize(label.text, 0,
            MeasureMode.Undefined, 0, MeasureMode.Undefined).x;

        internal static bool Shortened(Label label) => TextWidth(label) > label.contentRect.width + 0.5f;

        private Label FactLabel(string text, bool wrap)
        {
            var label = new Label(text) { enableRichText = false, pickingMode = PickingMode.Position };
            label.AddToClassList(Text);
            label.AddToClassList("c3-load-game-fact");
            if (wrap) label.AddToClassList("c3-load-game-fact-wrapped");
            valueTooltips.Add(valueTooltip.Bind(label, () => !wrap && Shortened(label) ? C3TooltipContent.Text(label.text) : null));
            return label;
        }

        // A large match lists its players by team, each team with its
        // survivors; a smaller one lists them in archive order.
        // played: a match's players, with their scores and results; a map's
        // go by their nations alone.
        private void ShowPlayers(C3MatchFilePlayer[] all, IReadOnlyCollection<uint> hidden, bool played = true)
        {
            string title = text.Key("endgamestatistics.players", "Players");
            bool grouped = all.Length > UngroupedPlayers;
            players.Gap = grouped ? C3Space.Gap : C3Space.Tight;
            players.Padding = new C3Insets(grouped ? C3Space.Inset : C3Space.Tight, C3Space.None, C3Space.None);
            if (!grouped)
            {
                C3UiText.Literal(playersTitle, title);
                foreach (C3MatchFilePlayer player in all) players.Add(PlayerRow(player, dimDefeated: false, played, hidden));
                return;
            }

            C3UiText.Literal(playersTitle, title + "  ·  " + all.Length);
            var teams = all.GroupBy(player => player.team).OrderBy(team => team.Key == 0).ThenBy(team => team.Key)
                .ToList();
            int teamCount = teams.Count(team => team.Key != 0);
            string meta = Count("ui.load_game.player_count", "%count% players", all.Length);
            if (teamCount > 0) meta += "  ·  " + Count("ui.load_game.team_count", "%count% teams", teamCount);
            C3UiText.Literal(detailsMeta, meta);
            foreach (IGrouping<int, C3MatchFilePlayer> team in teams)
            {
                var block = new C3Flex { Gap = C3Space.Hairline };
                // Players without a team close the list without a heading.
                if (team.Key != 0)
                {
                    var heading = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center };
                    heading.style.height = C3Size.Line;
                    Label name = Cell(text.Key("customgame.text.team", "Team") + " " + team.Key, 0);
                    name.AddToClassList("c3-load-game-small");
                    name.AddToClassList("c3-load-game-team");
                    heading.Add(name);
                    string alive = text.Key("ui.load_game.team_alive", "%alive% of %total% alive")
                        .Replace("%alive%", team.Count(player => !Defeated(player)).ToString(CultureInfo.CurrentCulture))
                        .Replace("%total%", team.Count().ToString(CultureInfo.CurrentCulture));
                    Label survivors = Cell(alive, 0);
                    survivors.AddToClassList("c3-load-game-small");
                    survivors.AddToClassList("c3-load-game-secondary");
                    heading.Add(survivors);
                    KeepWhole(survivors, name);
                    block.Add(heading);
                }

                foreach (C3MatchFilePlayer player in team) block.Add(PlayerRow(player, dimDefeated: true, played, hidden));
                players.Add(block);
            }
        }

        // A status is never cut: the column before it narrows instead, when
        // the details scroll or a language words it longer.
        private static void KeepWhole(Label whole, params Label[] narrowing)
        {
            whole.style.flexShrink = 0;
            whole.style.minWidth = StyleKeyword.Auto;
            foreach (Label label in narrowing)
            {
                label.style.flexShrink = 1;
                label.style.minWidth = 0;
            }
        }

        private string Count(string key, string fallback, int count) =>
            text.Key(key, fallback).Replace("%count%", count.ToString(CultureInfo.CurrentCulture));

        private static bool Defeated(C3MatchFilePlayer player) =>
            player.result is C3PlayerResult.Defeated or C3PlayerResult.Surrendered;

        private VisualElement PlayerRow(C3MatchFilePlayer player, bool dimDefeated, bool played,
            IReadOnlyCollection<uint> hidden)
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            row.AddToClassList("c3-load-game-player");
            var flag = new C3Image
            {
                Source = "hud-material://customgame.flag.2",
                Tint = C3PlayerColors.FlagOf(process, player.color),
                pickingMode = PickingMode.Ignore
            };
            flag.AddToClassList("c3-load-game-flag");
            row.Add(flag);
            Label name = Cell(played ? text.FilePlayerName(player, process.Settings.Current) : text.Country(player.country), 0);
            name.style.flexBasis = 0;
            name.style.flexShrink = 1;
            if (dimDefeated && Defeated(player)) name.AddToClassList("c3-load-game-secondary");
            var labels = new List<Label> { name };
            if (text.FileBotLabel(player) is { } botLabel)
            {
                // Under the name, smaller: the row grows to two lines.
                var named = new C3Flex();
                named.style.flexGrow = 1;
                named.style.flexBasis = 0;
                named.style.flexShrink = 1;
                named.style.minWidth = 0;
                Label bot = Cell(botLabel, 0);
                bot.name = "c3-load-game-bot";
                bot.AddToClassList("c3-load-game-secondary");
                bot.AddToClassList("c3-load-game-small");
                foreach (Label line in new[] { name, bot })
                {
                    line.style.flexGrow = 0;
                    line.style.flexShrink = 0;
                    line.style.flexBasis = StyleKeyword.Auto;
                    named.Add(line);
                }
                row.style.height = StyleKeyword.Auto;
                row.Add(named);
                labels.Add(bot);
            }
            else row.Add(name);
            if (played) AddResult(row, player, labels, hidden);
            foreach (Label label in labels)
            {
                label.pickingMode = PickingMode.Position;
                valueTooltips.Add(valueTooltip.Bind(label, () => Shortened(label) ? C3TooltipContent.Text(label.text) : null));
            }
            return row;
        }

        // A match player's nation, score and result.
        private void AddResult(VisualElement row, C3MatchFilePlayer player, List<Label> labels,
            IReadOnlyCollection<uint> hidden)
        {
            Label nation = Cell(CountryOf(text, player, hidden), 100);
            nation.AddToClassList("c3-load-game-secondary");
            row.Add(nation);
            Label score = Cell(C3UI.Controls.Hud.C3HudScore.Format(player.score), 90);
            score.name = "c3-load-game-score";
            score.style.unityTextAlign = TextAnchor.MiddleRight;
            row.Add(score);
            Label status = Cell(player.result switch
            {
                C3PlayerResult.Victorious => text.Key("ui.load_game.victorious", "Victorious"),
                C3PlayerResult.Defeated or C3PlayerResult.Surrendered => text.Key("ui.load_game.defeated", "Defeated"),
                _ => text.Key("ui.load_game.alive", "Alive")
            }, 105);
            status.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                float width = 105;
                foreach (string text in new[]
                         {
                             this.text.Key("ui.load_game.victorious", "Victorious"),
                             this.text.Key("ui.load_game.defeated", "Defeated"),
                             this.text.Key("ui.load_game.alive", "Alive")
                         })
                    width = Mathf.Max(width, Mathf.Ceil(status.MeasureTextSize(text, 0,
                        MeasureMode.Undefined, 0, MeasureMode.Undefined).x));
                status.style.width = width;
            });
            status.AddToClassList(Defeated(player) ? "c3-load-game-bad" : "c3-load-game-good");
            row.Add(status);
            labels.AddRange(new[] { nation, score, status });
        }

        // Screenshots and minimaps have separate places in the details.
        private void ShowPreview(C3MatchListing listing, ulong? checkpoint) =>
            C3Background.Run("load game preview", () => ShowPreviewAsync(listing, checkpoint), CancellationToken.None);

        private async Task ShowPreviewAsync(C3MatchListing listing, ulong? checkpoint)
        {
            if (listing.DetailsLoaded && listing.Meta.screenshot.Length == 0 && listing.Meta.minimap.Length == 0) return;
            int shown = ++previews;
            (C3MatchMeta Meta, byte[]? Screenshot, byte[]? Minimap,
                C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog? Fog, uint Player) images;
            try
            {
                images = await InTurn(() => C3MatchFiles.ReadDetails(listing, checkpoint));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or
                UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 cannot read the preview of {listing.Path}: {exception.Message}");
                return;
            }

            if (shown != previews) return;
            listing.ApplyDetails(images.Meta);
            ShowActions(selected);
            if (images.Screenshot != null)
            {
                previewTexture = C3GeneratedObject.Mark(new Texture2D(2, 2) { name = "C3 Match Preview" });
                if (previewTexture.LoadImage(images.Screenshot))
                {
                    preview.image = previewTexture;
                    previewPlaceholder.style.display = DisplayStyle.None;
                    Fit(preview);
                }
            }
            if (images.Minimap != null)
            {
                minimapTexture = C3GeneratedObject.Mark(new Texture2D(2, 2) { name = "C3 Match Minimap" });
                if (minimapTexture.LoadImage(images.Minimap))
                {
                    Texture2D terrain = minimapTexture;
                    loadingMinimap = () => C3MatchMinimapPreview.Create(process, terrain, images.Meta, images.Markers, images.Fog, images.Player,
                        process.Install.ResolveGameRoot());
                    minimapPreview = loadingMinimap();
                    minimapPlayer = images.Player;
                    minimap.tintColor = Color.clear;
                    minimap.Add(minimapPreview);
                    minimap.image = minimapTexture;
                    minimapPlaceholder.style.display = DisplayStyle.None;
                    Fit(minimap);
                }
            }
        }

        // Centred in its paper at the picture's aspect ratio, so the border
        // lies on the picture's edge.
        private static void Fit(Image image)
        {
            if (image.image is not { } texture) return;
            image.style.display = DisplayStyle.Flex;
            Rect area = image.parent.contentRect;
            float scale = Mathf.Min(area.width / texture.width, area.height / texture.height);
            float width = texture.width * scale;
            float height = texture.height * scale;
            image.style.left = (area.width - width) / 2;
            image.style.top = (area.height - height) / 2;
            image.style.width = width;
            image.style.height = height;
        }

        private void ReleasePreview()
        {
            ++previews;
            minimapPreview?.Dispose();
            minimapPreview?.RemoveFromHierarchy();
            minimapPreview = null;
            loadingMinimap = null;
            minimapPlayer = null;
            foreach (Image image in new[] { preview, minimap })
            {
                image.image = null;
                image.style.display = DisplayStyle.None;
            }
            previewPlaceholder.style.display = DisplayStyle.Flex;
            minimapPlaceholder.style.display = DisplayStyle.Flex;
            C3GeneratedObject.Destroy(previewTexture);
            previewTexture = null;
            C3GeneratedObject.Destroy(minimapTexture);
            minimapTexture = null;
        }

        private void ConfirmDelete()
        {
            if (selected is not { } entry || !Deletable(entry) || entry.Listing is { InProgress: true } || Held(entry) ||
                confirmation != null) return;
            confirmation = new C3ConfirmDialog("@loadgame.deletegameapproveheader", "@loadgame.deletesaveapprove",
                "@btn.approve.yes", "@btn.approve.no");
            bool deleting = false;
            async Task DeleteAsync()
            {
                if (deleting) return;
                deleting = true;
                try
                {
                    // A preview can still have the file open when Delete is confirmed.
                    while (!fileTurn.IsCompleted) await Task.WhenAny(fileTurn);
                    if (entry.Listing is { Unfinished: true } && File.Exists(entry.Path) && C3MatchFiles.HeldOpen(entry.Path))
                    {
                        CloseConfirmation();
                        notice.Show(InProgressNote);
                        return;
                    }
                    if (entry.SavedMap != null && DeleteMapAsync is { } deleteMap) await deleteMap(entry.Path);
                    else C3MatchFiles.Delete(entry.Path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    CloseConfirmation();
                    Debug.LogWarning($"C3 could not delete {entry.Path}: {exception.Message}");
                    notice.Show(exception.Message);
                    return;
                }

                CloseConfirmation();
                int index = selectable.FindIndex(row => rows[row] == entry);
                bool picked = !chosenByList;
                if (entry.SavedMap != null) maps.Remove(entry);
                else files.Remove(entry);
                Populate(Math.Max(0, index));
                if (saving && picked) Pick();
            }
            confirmation.Confirmed += () => C3Background.Run("delete file", DeleteAsync, CancellationToken.None);
            confirmation.Cancelled += () =>
            {
                if (!deleting) CloseConfirmation();
            };
            confirmation.Open(this);
        }

        private void CloseConfirmation()
        {
            confirmation?.RemoveFromHierarchy();
            confirmation = null;
            List.Focus();
        }

        private static C3MatchSetup? SetupOf(string[] argument)
        {
            if (argument.Length == 0) return null;
            try
            {
                return C3MatchSetup.FromArguments(argument);
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                return null;
            }
        }

        // Team sizes, such as 2v2; players without a team play alone.
        private static string ModeOf(C3MatchFilePlayer[] all)
        {
            if (all.Length < 2) return string.Empty;
            IEnumerable<int> sizes = all.Where(player => player.team != 0).GroupBy(player => player.team)
                .OrderBy(team => team.Key).Select(team => team.Count())
                .Concat(all.Where(player => player.team == 0).Select(_ => 1));
            return string.Join("v", sizes);
        }

        // A match's nations by side, the saving player's first: allies
        // joined by a comma, sides by a dash. A large match names the saving
        // player's nation and counts the rest.
        private static string NationsOf(C3UiText text, C3MatchFilePlayer[] all, IReadOnlyCollection<uint> hidden)
        {
            if (all.Length == 0) return string.Empty;
            C3MatchFilePlayer saving = all.FirstOrDefault(player => player.bot.Length == 0) ?? all[0];
            if (all.Length > 4)
            {
                return text.Key("ui.load_game.more_nations", "%nation% and %count% more")
                    .Replace("%nation%", CountryOf(text, saving, hidden))
                    .Replace("%count%", (all.Length - 1).ToString(CultureInfo.CurrentCulture));
            }
            // Players without a team are a side each.
            IEnumerable<List<C3MatchFilePlayer>> sides = all.Select((player, index) => (player, index))
                .GroupBy(each => each.player.team == 0 ? -1 - each.index : each.player.team)
                .Select(side => side.Select(each => each.player).OrderBy(player => player != saving).ToList())
                .OrderBy(side => !side.Contains(saving));
            return string.Join(" – ", sides.Select(side => string.Join(", ", side.Select(player => CountryOf(text, player, hidden)))));
        }

        // A player's nation, Random for one the file hides.
        private static string CountryOf(C3UiText text, C3MatchFilePlayer player, IReadOnlyCollection<uint> hidden) =>
            hidden.Contains((uint)player.slot) ? text.RandomCountry : text.Country(player.country);

        // Hours only when there are any: 47:12, 1:12:40.
        private static string GameTimeOf(TimeSpan duration) => duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes}:{duration.Seconds:00}";

        private string SavedOf(Entry entry)
        {
            if (entry.Time.Length == 0) return string.Empty;
            if (entry.Date.Date == DateTime.Today)
                return text.Key("ui.load_game.saved_today", "today %time%").Replace("%time%", entry.Time);
            if (entry.Date.Date == DateTime.Today.AddDays(-1))
                return text.Key("ui.load_game.saved_yesterday", "yesterday %time%").Replace("%time%", entry.Time);
            return entry.Day;
        }

    }
}
