// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Bot;
using C3UI.Screens.UnitControl;
using C3UI.Localization;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3MapGenerator;
using C3Presentation;
using C3Runtime;
using C3UI.Controls;
using C3UI.Screens.Lobby;
using C3UI.Screens.Menu;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    public sealed class C3CustomGameScreen : C3Screen, IDisposable
    {
        private readonly System.Random seedGenerator = new();
        private readonly System.Random nameRandom = new();
        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly List<C3CustomGamePlayerSlot> slots = new();
        private readonly C3MatchSettingsPanel settings;
        private readonly C3ScreenNotice notice;
        private readonly C3Table players;
        private readonly C3SavePicker savePicker;
        private readonly C3Button startButton;
        private readonly C3Tooltip startTooltip = new();
        // Why Start is disabled, shown over it; empty when it is enabled.
        private string startHint = string.Empty;
        private Action refreshPlayers = () => { };
        // The save Custom Game continues, its file, and who plays each of
        // its countries; null for a generated map.
        private (string Path, ulong? Tick, bool AsNewMatch, List<SavedRow> Rows)? saved;
        // The generated map's rules while a save's show in their place.
        private C3MatchRules? generatedRules;
        // The save's minimap terrain and latest sample (null: none), which
        // the preview shows as the local player's country sees it.
        private (Texture2D Terrain, C3MatchMeta Meta,
            (C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size)? Sample)? saveMinimap;
        private C3MinimapElement? savePreview;
        private int savePick;
        private bool disposed;

        public GeneratedMap? GeneratedMap => settings.GeneratedMap;
        internal C3MatchSettingsPanel SettingsPanel => settings;
        public event Action<C3MatchSetup>? StartRequested;

        // A save to continue: its path, its checkpoint (null: the last
        // saved), whether it goes on as a new match, the countries as the
        // rows seat them and the rules chosen for it (C3MatchRules.Continued).
        public event Action<string, ulong?, bool, IReadOnlyList<C3RosterCountry>, C3MatchRules>? ContinueRequested;
        public event Action? BackRequested;
        // The players, nations, colours or map settings changed.
        public event Action? ChoiceChanged;

        public C3CustomGameScreen(C3Process process, C3UiText text, string gameRoot) : this(process, text,
            parameters => Task.Run(() => C3MapGeneration.Generate(process.Install, C3MatchSettingsPanel.AddonRules(process), parameters)),
            // The preview draws with the match's addons, their seasons' palettes among them.
            (map, token) => C3GeneratedMapPreview.CreateAsync(process, gameRoot, map, token,
                C3MatchAddons.Set(process.Install, C3MatchSettingsPanel.AddonRules(process))),
            installedTerrainTypes: C3MapGeneration.InstalledTerrainTypesAsync(gameRoot)) { }

        internal C3CustomGameScreen(
            C3Process process,
            C3UiText text,
            Func<MapParameters, Task<GeneratedMap>> generateMap,
            Func<GeneratedMap, CancellationToken, Task<Texture2D>> createPreview,
            int? terrainTypes = null, Task<int>? installedTerrainTypes = null)
        {
            this.process = process;
            this.text = text;
            AddToClassList("c3-custom-game");
            styleSheets.Add(Resources.Load<StyleSheet>("C3CustomGameScreen")
                ?? throw new InvalidOperationException("C3CustomGameScreen.uss is missing."));

            string layout = process.Settings.Current.NewUI ? "C3CustomGameV2" : "C3CustomGameScreen";
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>(layout)
                ?? throw new InvalidOperationException(layout + ".uxml is missing.");
            template.CloneTree(this);
            notice = new C3ScreenNotice(this);
            C3Modal window = this.Q<C3Modal>("window");
            window.SetTitleKey("menu.customgame", "Custom Game");
            // The remake mark in the screen's top-left corner and the build line
            // in its bottom-right, overlays at the 1920x1080 design's scale that
            // leave the window's size alone.
            var mark = new C3RemakeMark();
            mark.AddToClassList("c3-custom-game-mark");
            Add(mark);
            var buildLine = new C3BuildLine();
            buildLine.AddToClassList("c3-build-line-overlay");
            Add(buildLine);
            C3UiScale.KeepFitted(this, () =>
            {
                float scale = process.UiScale.Fit(contentRect.width, contentRect.height, 1920, 1080);
                if (scale <= 0) return;
                float inset = (float)C3Space.Inset * scale;
                mark.style.left = inset;
                mark.style.top = inset;
                mark.style.scale = new Scale(new Vector2(scale, scale));
                buildLine.style.scale = new Scale(new Vector2(scale, scale));
            });
            // Escape and the close button; a launch in progress keeps the screen.
            window.DismissRequested += () =>
            {
                if (enabledSelf) BackRequested?.Invoke();
            };

            players = this.Q<C3Table>("players");
            players.Scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            players.Scroll.verticalScrollerVisibility = ScrollerVisibility.Auto;
            IReadOnlyList<C3Nation> nations = OfferedNations();
            for (int i = 0; i <= C3LobbyState.MaximumPlaying; i++) slots.Add(new C3CustomGamePlayerSlot(i, process, text, nations));
            process.Settings.Changed += RefreshNations;
            if (C3LastGameSettings.Seats(process) is { } seats)
                for (int i = 0; i < Math.Min(slots.Count, seats.Length); i++)
                    if (seats[i] is { } seat) slots[i].RestoreSeat(seat);
            // The local seat starts at the Settings colour, as a room's does,
            // and a seat that had it moves on.
            slots[0].SetColor(process.Settings.Current.PlayerColor);
            foreach (C3CustomGamePlayerSlot slot in slots.Skip(1)) TakeFreeColour(slot);
            C3LobbyMap fresh = C3LobbyMap.Fresh(seedGenerator);
            settings = new C3MatchSettingsPanel(process, text, this.Q<VisualElement>("settings-column"), generateMap, createPreview,
                fresh.Randkey0, fresh.Randkey1, Math.Max(ActivePlayers(), 1), terrainTypes ?? C3RoomOptions.AllTerrainTypes, seedGenerator,
                installedTerrainTypes: installedTerrainTypes);
            settings.PresetFailureChanged += RefreshNations;
            restoreNations = nations.Count == 0;
            RefreshNations();
            settings.RestoreLastGame();
            C3PresetLoadNotice.ReplaceChoices(this.Q("columns"), text, settings);
            ShowSlots();
            savePicker = new C3SavePicker(process, text, this, host: true);
            savePicker.Picked += (path, tick, asNewMatch) => _ = PickSaveAsync(path, tick, asNewMatch);

            startButton = this.Q<C3Button>("start-game");
            // On the button's wrapper: a disabled button takes no hover.
            startTooltip.Bind(this.Q<VisualElement>("start-hint"),
                () => startHint.Length == 0 ? null : C3TooltipContent.Text(startHint));
            PrimaryControl = "start-game";
            startButton.clicked += () =>
            {
                if (settings.PresetFailure != null || !startButton.enabledSelf) return;
                SaveLastGame();
                if (saved is { } continued)
                    ContinueRequested?.Invoke(continued.Path, continued.Tick, continued.AsNewMatch, Countries(continued.Rows),
                        settings.Rules);
                else StartRequested?.Invoke(GetSetup());
            };
            // The sidebar beside Custom Game goes back and opens Addons; the
            // new layout's Back is a room's Leave.
            this.Q("back")?.RemoveFromHierarchy();
            void RefreshPlayers()
            {
                if (saved != null) return;
                C3CustomGamePlayerSlot extra = slots[C3LobbyState.MaximumPlaying];
                if (slots[0].Plays && extra.HasBot)
                {
                    C3CustomGamePlayerSlot empty = slots.Skip(1).First(slot => !slot.IsActive);
                    empty.RestoreSeat(extra.CaptureSeat());
                    empty.SetColor(extra.Color);
                    empty.NameKey = extra.NameKey;
                    extra.RestoreSeat(new C3LastGameSettings.Seat { Player = ((C3Select)extra.Player).choices[0] });
                    slots[0].SetColor(Enumerable.Range(0, C3LobbyState.Colours)
                        .First(color => !slots.Skip(1).Any(slot => slot.Plays && slot.Color == color)));
                }
                NameBots();
                int players = ActivePlayers();
                settings.Players = Math.Max(players, 1);
                settings.SetRoster(slots.Where(slot => slot.Plays).Select(slot => (slots.IndexOf(slot), slot.Team.index, slot.Color)).ToArray());
                ShowSlotRows();
                RefreshStart();
                ChoiceChanged?.Invoke();
            }
            settings.GenerationChanged += RefreshStart;
            foreach (C3CustomGamePlayerSlot slot in slots)
            {
                slot.ActivityChanged += () => TakeFreeColour(slot);
                slot.ActivityChanged += RefreshPlayers;
            }
            slots[0].Nation.IsChoiceAvailable = choice => choice == C3CustomGamePlayerSlot.SpectatorChoice ||
                slots[0].Plays || ActivePlayers() < C3LobbyState.MaximumPlaying;
            foreach (C3CustomGamePlayerSlot slot in slots.Skip(1))
                ((C3Select)slot.Player).IsChoiceAvailable = choice => choice == ((C3Select)slot.Player).choices[0] ||
                    slot.Plays || ActivePlayers() < C3LobbyState.MaximumPlaying;
            foreach (C3CustomGamePlayerSlot slot in slots) slot.Player.RegisterCallback<ChangeEvent<string>>(_ => ShowSlotRows());
            foreach (C3CustomGamePlayerSlot slot in slots) slot.Team.RegisterValueChangedCallback(_ => RefreshPlayers());
            settings.Changed += RefreshPlayers;
            settings.Changed += ShowSavePreview;
            settings.AssignmentsChanged += _ => RefreshPlayers();
            refreshPlayers = RefreshPlayers;
            RefreshPlayers();
            // Another playing row's colour is disabled in a row's list.
            foreach (C3CustomGamePlayerSlot slot in slots)
            {
                slot.Colour.IsChoiceAvailable = choice => !slots.Exists(other => other != slot && other.Plays &&
                    other.Color == int.Parse(choice, System.Globalization.CultureInfo.InvariantCulture));
                slot.ColorChanged += RefreshPlayers;
                slot.ColorCycleRequested += forward =>
                {
                    slot.SetColor(NextFreeColour(slot, forward));
                    RefreshPlayers();
                };
            }
        }

        // The next colour no other playing row has, forward or back; the
        // row's own when every other is taken.
        private int NextFreeColour(C3CustomGamePlayerSlot slot, bool forward)
        {
            for (int step = 1; step < C3SettingsValues.PlayerColors; step++)
            {
                int next = (slot.Color + (forward ? step : C3SettingsValues.PlayerColors - step)) % C3SettingsValues.PlayerColors;
                if (!ColourTaken(slot, next)) return next;
            }
            return slot.Color;
        }

        private bool ColourTaken(C3CustomGamePlayerSlot slot, int colour) =>
            slots.Exists(other => other != slot && other.Plays && other.Color == colour);

        // A row that starts playing keeps its colour unless another playing
        // row has it, as a room's seat does.
        private void TakeFreeColour(C3CustomGamePlayerSlot slot)
        {
            if (slot.Plays && ColourTaken(slot, slot.Color)) slot.SetColor(NextFreeColour(slot, forward: true));
        }

        // Each bot row keeps or draws a name of its nation's pool that no
        // other row has and that is not the local player's (C3BotPlayerNames).
        private void NameBots()
        {
            var bots = new List<C3CustomGamePlayerSlot>();
            foreach (C3CustomGamePlayerSlot slot in slots)
            {
                if (slot.HasBot) bots.Add(slot);
                else slot.NameKey = null;
            }

            string?[] keys = C3BotPlayerNames.Assign(bots.ConvertAll(slot => (slot.NameKey, slot.NationSid)),
                new[] { process.Settings.Current.EffectivePlayerName }, nameRandom);
            for (int index = 0; index < bots.Count; index++)
                if (bots[index].NameKey != keys[index]) bots[index].NameKey = keys[index];
        }

        private void ShowSlots()
        {
            players.SetRows(slots,
                new C3TableColumn<C3CustomGamePlayerSlot>(() => new C3LocalizedLabel("customgame.text.player", "Player"), 237, slot => settings.PlayerCell(slot.Player, slots.IndexOf(slot))),
                new C3TableColumn<C3CustomGamePlayerSlot>(settings.NationHeader, 237, slot => slot.Nation),
                new C3TableColumn<C3CustomGamePlayerSlot>(TeamColorHeader, C3CustomGamePlayerSlot.TeamColorWidth, TeamColorCell) { Stretch = false });
            ShowSlotRows();
        }

        private void ShowSlotRows()
        {
            if (saved != null) return;
            int shown = C3CustomGamePlayerSlot.ShownRows(slots.ConvertAll(slot => slot.InUse));
            if (!slots[0].IsSpectator) shown = Math.Min(shown, C3LobbyState.MaximumPlaying);
            for (int index = 0; index < slots.Count; index++) players.SetRowVisible(index, index < shown);
        }

        // A saved country's row: its saved nation, team and colour only
        // show; the Player select says whether the local player or which
        // bot plays it.
        private sealed class SavedRow
        {
            // nameKey: the bot's name, should a bot play the country.
            public SavedRow(C3UiText text, int index, C3SavedCountry country, IReadOnlyList<C3BotType> bots, bool local, bool unplayed,
                string? nameKey, C3SettingsValues settings)
            {
                Country = country;
                Bots = bots;
                NameKey = nameKey;
                var choices = new List<string> { "local" };
                var labels = C3UiText.BotLabels(bots);
                labels["local"] = (null, text.StreamerNames.Display(settings.EffectivePlayerName, settings));
                foreach (C3BotType bot in bots) choices.Add(bot.Id);
                int chosen = local ? 0 : 1 + Math.Max(0, IndexOf(bots, country.Bot?.Id));
                Player = new C3Select(string.Empty, choices, chosen)
                    { name = $"player-{index + 1}", ChoiceLabels = labels, ChoicePrefixes = C3UiText.BotPrefixes(bots) };
                Nation = new C3Select(string.Empty, new List<string> { "nation" }, 0)
                {
                    name = $"nation-{index + 1}",
                    ChoiceLabels = new Dictionary<string, (string? Key, string Text)>
                        { ["nation"] = (null, text.SavedCountry(country, unplayed)) }
                };
                Nation.SetEnabled(false);
            }

            public C3SavedCountry Country { get; }
            public IReadOnlyList<C3BotType> Bots { get; }
            public string? NameKey { get; }
            public C3Select Player { get; }
            public C3Select Nation { get; }
            public C3BotType? Bot => Player.index == 0 ? null : Bots[Player.index - 1];

            private static int IndexOf(IReadOnlyList<C3BotType> bots, string? id)
            {
                for (int index = 0; index < bots.Count; index++)
                    if (bots[index].Id == id) return index;
                return -1;
            }
        }

        // Reads the picked save off the main thread; its countries replace
        // the player rows. The local player plays the first country a human
        // played; bots play the rest, a saved one where this build has it.
        internal async Task PickSaveAsync(string? path, ulong? tick = null, bool asNewMatch = false)
        {
            int pick = ++savePick;
            if (path == null)
            {
                saved = null;
                ClearSaveMinimap();
                savePicker.Show(null);
                Task loading = settings.UseSavePresets(null);
                if (generatedRules is { } rules) settings.ApplyRules(rules);
                generatedRules = null;
                settings.ShowSave(null, null);
                ShowSlots();
                refreshPlayers();
                await loading;
                return;
            }

            IReadOnlyList<C3SavedCountry> countries;
            C3MatchRules checkpointRules;
            string name;
            bool unplayed, played;
            C3SaveTerrain? terrain;
            IReadOnlyList<C3AddonNeed> addons;
            (C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size)? sample;
            try
            {
                (countries, checkpointRules, name, unplayed, terrain, addons) =
                    await C3SavedGame.ReadCheckpointAsync(path, CancellationToken.None, tick);
                played = await Task.Run(() => C3MatchContainer.ReadMeta(path, out _).played);
                sample = await Task.Run(() => C3SavePreview.ReadLatest(path));
            }
            catch (Exception exception) when (exception is System.IO.IOException or System.IO.InvalidDataException
                                                   or UnauthorizedAccessException)
            {
                if (pick != savePick || disposed) return;
                savePicker.Reset();
                notice.Show(exception.Message);
                return;
            }

            if (pick != savePick || disposed) return;
            var rows = new List<SavedRow>();
            bool local = false;
            // Every country gets a name for a bot that may play it; a saved
            // bot's keeps its own.
            string?[] names = C3BotPlayerNames.Assign(
                countries.Select(country => (country.NameKey, country.Nation.Length == 0 ? null : (string?)country.Nation)).ToList(),
                new[] { process.Settings.Current.EffectivePlayerName }, nameRandom);
            foreach (C3SavedCountry country in countries)
            {
                List<C3BotType> bots = new(process.OfferedBots);
                if (country.Bot is { } bot && C3BotTypes.Find(bots, bot.Id) == null) bots.Add(bot);
                bool plays = !local && country.Bot == null;
                local |= plays;
                rows.Add(new SavedRow(text, rows.Count, country, bots, plays, unplayed, names[rows.Count], process.Settings.Current));
            }

            saved = (path, tick, asNewMatch, rows);
            savePicker.Show(name);
            generatedRules ??= settings.Rules;
            Task pending = settings.UseSavePresets(addons, checkpointRules);
            settings.ShowSave(name, path + "@" + tick?.ToString(System.Globalization.CultureInfo.InvariantCulture), !played);
            players.SetRows(rows,
                new C3TableColumn<SavedRow>(() => new C3LocalizedLabel("customgame.text.player", "Player"), 237, row => row.Player),
                new C3TableColumn<SavedRow>(() => new C3LocalizedLabel("customgame.text.nation", "Nation"), 237, row => row.Nation),
                new C3TableColumn<SavedRow>(TeamColorHeader, 96, SavedTeamColorCell) { Stretch = false });
            RefreshStart();

            ClearSaveMinimap();
            var texture = C3GeneratedObject.Mark(new Texture2D(2, 2) { name = "C3 Saved Game Terrain" });
            if (terrain is { } shown && texture.LoadImage(shown.Image))
                saveMinimap = (texture, new C3SaveView(shown, countries, null).Meta, sample);
            else C3GeneratedObject.Destroy(texture);
            foreach (SavedRow row in rows) row.Player.RegisterValueChangedCallback(_ => ShowSavePreview());
            ShowSavePreview();
            await pending;
        }

        private void RefreshStart()
        {
            if (settings.PresetFailure is { } failure)
            {
                startHint = C3PresetLoadNotice.Message(text, failure);
                startButton.SetEnabled(false);
                return;
            }
            if (settings.PresetsPending)
            {
                startHint = string.Empty;
                startButton.SetEnabled(false);
                return;
            }
            if (saved != null)
            {
                startHint = string.Empty;
                startButton.SetEnabled(true);
                return;
            }
            // A match needs an opponent; the spectating local player is no player.
            C3LobbyStartBlock block = C3LobbySnapshot.RosterBlock(slots.Where(slot => slot.Plays).Select(slot => slot.Team.index));
            startHint = StartBlockText(text, block);
            startButton.SetEnabled(block == C3LobbyStartBlock.None && settings.CanStart);
        }

        // Hidden shows nothing; Terrain only the save's minimap terrain as
        // the local player's country sees it, Full with the objects in its
        // sight. Without a local player it sees everything.
        private void ShowSavePreview()
        {
            ClearSavePreview();
            C3MapPreview mode = settings.Map.Preview;
            if (saved is not { } continued || saveMinimap is not { } minimap || mode == C3MapPreview.Hidden) return;
            uint slot = continued.Rows.Find(row => row.Bot == null)?.Country.Slot.Value ?? 0;
            C3SavePreview? seen = minimap.Sample is { } sample ? C3SavePreview.For(sample, slot, mode == C3MapPreview.Full) : null;
            savePreview = C3MatchMinimapPreview.Create(process, minimap.Terrain, minimap.Meta,
                seen?.Markers.ToArray() ?? Array.Empty<C3MatchMinimap.Marker>(), seen?.Fog, slot,
                process.Install.ResolveGameRoot());
            settings.ShowSavePreview(savePreview);
        }

        private void ClearSavePreview()
        {
            if (savePreview == null) return;
            settings.ShowSavePreview(null);
            savePreview.Dispose();
            savePreview = null;
        }

        private void ClearSaveMinimap()
        {
            ClearSavePreview();
            if (saveMinimap is { } minimap) C3GeneratedObject.Destroy(minimap.Terrain);
            saveMinimap = null;
        }

        // Why Start is disabled; empty when it is not.
        internal static string StartBlockText(C3UiText text, C3LobbyStartBlock block) => block switch
        {
            C3LobbyStartBlock.NotReady => text.Key("ui.lobby.block.not_ready", "Waiting for players to get ready."),
            C3LobbyStartBlock.TooFewPlayers => text.Key("ui.lobby.block.too_few", "At least two players or AI are needed."),
            C3LobbyStartBlock.OneTeam => text.Key("ui.lobby.block.one_team", "All players are on one team."),
            C3LobbyStartBlock.SavePending => text.Key("ui.lobby.block.save_pending",
                "The server is still receiving the saved game."),
            C3LobbyStartBlock.MissingAddon => text.Key("ui.lobby.block.missing_addon",
                "The server does not have one of the room's addons."),
            C3LobbyStartBlock.MapFailed => text.Key("ui.lobby.block.map_failed", "These map settings cannot be generated."),
            C3LobbyStartBlock.TooFewPoints => text.Key("ui.lobby.block.too_few_points",
                "The map has fewer start points than the start positions need."),
            _ => string.Empty
        };

        private static IReadOnlyList<C3RosterCountry> Countries(List<SavedRow> rows) =>
            rows.ConvertAll(row => new C3RosterCountry(row.Country.Slot, row.Bot, row.Bot != null ? row.NameKey : null));

        private VisualElement SavedTeamColorCell(SavedRow row)
        {
            var cell = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Justify = C3FlexJustify.SpaceBetween };
            cell.AddToClassList("c3-custom-game-team-color-cell");
            var team = new C3Select(string.Empty, new List<string> { row.Country.Team == 0 ? "-" : row.Country.Team.ToString() })
            {
                Indicator = false,
                TextAlign = TextAnchor.MiddleCenter
            };
            team.SetEnabled(false);
            cell.Add(team);
            var flag = new C3Image
            {
                Source = "hud-material://customgame.flag.2",
                BackgroundSize = C3BackgroundSize.Stretch,
                Tint = C3Objects.C3PlayerColors.FlagOf(process, row.Country.Color)
            };
            flag.AddToClassList("c3-custom-game-flag");
            cell.Add(flag);
            return cell;
        }

        // The started match's settings become the last game's; a continued
        // save's rules are its own, so the generated map's are kept.
        private void SaveLastGame()
        {
            C3LastGameSettings.Save(process, settings.Map, generatedRules ?? settings.Rules, settings.PresetOf(C3PresetKind.Map),
                generatedRules == null ? settings.PresetOf(C3PresetKind.Match) : null);
            C3LastGameSettings.SaveSeats(process, slots.ConvertAll(slot => slot.CaptureSeat()));
        }

        public C3MatchSetup GetSetup()
        {
            if (settings.PresetFailure is { } failure) throw failure;
            var countries = new List<C3MatchCountry>();
            var random = new System.Random();
            foreach (C3CustomGamePlayerSlot slot in slots)
                if (slot.Plays) countries.Add(slot.GetCountry(random, settings.Map.NationPool, slots[0].IsSpectator));
            return new C3MatchSetup(settings.Parameters, countries.AsReadOnly(), settings.Presets.Drawn(settings.Rules, random), settings.SpawnPoints(random),
                settings.PreviewMode);
        }

        // What a match of the current choice would need, known before Start
        // Game: the countries with a chosen nation and the map's season.
        internal (IReadOnlyList<C3MatchCountry> Countries, int Season, bool Cheats) Choice()
        {
            var random = new System.Random();
            var countries = new List<C3MatchCountry>();
            if (saved == null)
                foreach (C3CustomGamePlayerSlot slot in slots)
                    if (slot.Plays && slot.NationChosen) countries.Add(slot.GetCountry(random, default, slots[0].IsSpectator));
            return (countries, settings.GeneratedMap?.Season ?? 0, settings.Rules.Cheats);
        }

        // The started match on the loading screen: the local player plays
        // the first row's country, unless watching. Other nations show when
        // chosen here, others' starts as the preview showed them.
        public void ShowIn(C3LoadingScreen loading, C3MatchSetup setup)
        {
            int[] seats = setup.Countries.Select(country => country.Slot + (slots[0].IsSpectator ? 1 : 0)).ToArray();
            int local = slots[0].IsSpectator ? -1 : Array.IndexOf(seats, 0);
            int[] teams = setup.Countries.Select(country => country.Team).ToArray();
            bool Ally(int index) => C3LoadingScreen.Allied(teams, local < 0 ? null : local, index);
            loading.ShowMatch(process, setup, _ => text.StreamerNames.Display(process.Settings.Current.EffectivePlayerName, process.Settings.Current),
                index => Ally(index) || slots[seats[index]].NationChosen, settings.LoadingPreview(setup, seats, Ally), settings.Presets);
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

        public Task<GeneratedMap> GetGeneratedMapAsync()
        {
            if (disposed) throw new ObjectDisposedException(nameof(C3CustomGameScreen));
            return settings.GetGeneratedMapAsync();
        }

        // The nations of the addons turned on now, their names with them.
        private IReadOnlyList<C3Nation> OfferedNations()
        {
            C3MatchRules addons = new C3MatchRules().WithAddons(C3MatchRules.Fitting(
                C3MatchRules.EnabledAddons(process.Install.Addons, process.Settings.Current), process.Install.Addons));
            try { text.UseRoomContent(C3MatchAddons.Set(process.Install.KnownAddons, addons)); }
            catch (System.IO.InvalidDataException) { text.UseRoomContent(C3Runtime.C3AddonSet.Empty); }
            return C3PlayableNations.Of(process.Install, addons);
        }

        private IReadOnlyList<C3Nation> offeredNations = Array.Empty<C3Nation>();
        private bool restoreNations;

        // The Addons window turns addons on and off while the screen stays open.
        private void RefreshNations()
        {
            IReadOnlyList<C3Nation> nations = OfferedNations();
            if (nations.Count == 0 || nations.SequenceEqual(offeredNations)) return;
            offeredNations = nations;
            foreach (C3CustomGamePlayerSlot slot in slots)
            {
                slot.SetNations(nations);
                slot.SetColor(slot.Color);
            }
            if (restoreNations && C3LastGameSettings.Seats(process) is { } seats)
                for (int index = 0; index < Math.Min(slots.Count, seats.Length); index++)
                    if (seats[index] is { } seat)
                        C3LastGameSettings.ApplyChoice(slots[index].Nation, seat.Nation);
            restoreNations = false;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            process.Settings.Changed -= RefreshNations;
            notice.Show(string.Empty);
            startTooltip.Hide();
            ClearSaveMinimap();
            settings.Dispose();
        }

        private int ActivePlayers()
        {
            int players = 0;
            foreach (C3CustomGamePlayerSlot slot in slots) if (slot.Plays) players++;
            return players;
        }

        private static VisualElement TeamColorHeader()
        {
            var header = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Justify = C3FlexJustify.SpaceBetween };
            header.AddToClassList("c3-custom-game-team-color-header");
            header.Add(new C3LocalizedLabel("customgame.text.team", "Team"));
            header.Add(new C3LocalizedLabel("customgame.text.color", "Color"));
            return header;
        }

        private VisualElement TeamColorCell(C3CustomGamePlayerSlot slot)
        {
            settings.BindPlayerDrag(slot.Flag, slots.IndexOf(slot));
            var cell = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Justify = C3FlexJustify.SpaceBetween };
            cell.AddToClassList("c3-custom-game-team-color-cell");
            cell.Add(slot.Team);
            cell.Add(slot.ColourCell);
            return cell;
        }
    }
}
