// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3World;
using C3MapGenerator;
using C3Runtime;

namespace C3Lobby
{
    // Why the host cannot start yet.
    public enum C3LobbyStartBlock : byte
    {
        None,
        // A joiner is not ready.
        NotReady,
        // Fewer than two seats play: humans in Open seats and AIs count,
        // spectators do not.
        TooFewPlayers,
        // Every playing seat is on one team: nobody to fight.
        OneTeam,
        // A hosted room's server is still receiving or reading the save its
        // controller picked.
        SavePending,
        // The room's server does not hold one of the room's addons.
        MissingAddon,
        // The room's map settings cannot be generated.
        MapFailed,
        // The map has fewer start points than the start positions need.
        TooFewPoints
    }

    // The LAN room and its rules. The host owns the only writable instance;
    // joiner requests reach it through C3LobbyHost and every change raises
    // Changed, which the host broadcasts. A hosted room's server owns it
    // instead: no player hosts, and its controller (SetController) has the
    // host's say. Plain C#: no Unity, no sockets.
    public sealed class C3LobbyState
    {
        // Room seat capacity: up to 16 playing seats and 4 spectator seats.
        public const int MaximumPlayers = 20;
        public const int MaximumPlaying = 16;
        // Seat colours; matches the 16 playable seats.
        public const int Colours = 16;
        // The game name input takes 26 characters.
        public const int MaximumGameNameLength = 26;
        public const int MaximumNameLength = 32;
        public const int MaximumPasswordLength = 32;
        public const int HostPlayer = 0;
        // A new room's Open playing seats, the host's own counted.
        public const int OpenSeatsAtStart = 8;

        private C3LobbySeat[] seats = new C3LobbySeat[MaximumPlayers];
        private C3LobbyPlayer?[] players = new C3LobbyPlayer?[MaximumPlayers];
        // Kept apart from players: a player's other changes leave it be.
        private readonly (C3LobbyDownload Kind, int Percent)[] downloads = new (C3LobbyDownload, int)[MaximumPlayers];
        // A promoted host's room: the seats the other players had, kept for
        // them when they join again by name.
        private List<(string Name, int Seat, bool Spectating, int Order)> reserved = new();
        private int nextOrder = 1;
        private int[] assignments = new int[MaximumPlayers];
        private readonly Func<MapParameters, C3MatchRules, IReadOnlyList<GeneratorVector2>>? readSpawnPoints;
        private string assignmentRoster = string.Empty;
        private int assignmentSpawnCount;

        // OpenSeatsAtStart Open seats, the host in seat 0, and the rest Closed:
        // the host opens more (or presets a seat to Spectator) as players come. An
        // empty password leaves the room open. botTypes: what this server
        // offers for AI seats; install: the installation it runs from.
        public C3LobbyState(IReadOnlyList<C3BotType> botTypes, C3Runtime.C3GameInstallation install, string gameName,
            string hostName, C3LobbyMap map, C3MatchRules rules, string password = "",
            Func<MapParameters, C3MatchRules, IReadOnlyList<GeneratorVector2>>? readSpawnPoints = null)
        {
            this.readSpawnPoints = readSpawnPoints;
            Install = install;
            Array.Fill(assignments, -1);
            BotTypes = botTypes;
            GameName = Clip(gameName, MaximumGameNameLength, "Game");
            Password = password.Length <= MaximumPasswordLength
                ? password
                : throw new ArgumentOutOfRangeException(nameof(password));
            Map = map;
            Rules = (!HasPassword && rules.Spectators == C3SpectatorsRule.Password
                ? rules.WithSpectators(C3SpectatorsRule.Off)
                : rules).OnGeneratedMap();
            for (int index = 0; index < seats.Length; index++)
            {
                seats[index] = new C3LobbySeat(index < MaximumPlaying ? C3LobbySeatKind.Open : C3LobbySeatKind.Closed,
                    null, index == 0 ? HostPlayer : -1, null, 0, index % Colours);
            }

            CloseSpareSeats();
            Stamp(0); // the host's seat
            players[HostPlayer] = new C3LobbyPlayer(HostPlayer, ClipName(hostName), true, true, 0);
            RefreshAssignments();
        }

        // An online room whose host left or handed it over before the start,
        // from the last state the new host received: it hosts in its own seat,
        // and every other player's seat, with its nation, team and colour,
        // waits for that player's next Hello. The old host's seat empties
        // unless it handed the room over and stays. Nobody is ready. The new
        // host offers its own bot types; an AI seat of a type it lacks keeps
        // it, idle in the match.
        // A save goes on only when the old host handed the room over with it
        // (keepSave); otherwise the room goes back to a generated map.
        public C3LobbyState(IReadOnlyList<C3BotType> botTypes, C3Runtime.C3GameInstallation install, C3LobbySnapshot last,
            int promoted, string password, bool handedOver,
            Func<MapParameters, C3MatchRules, IReadOnlyList<GeneratorVector2>>? readSpawnPoints = null, bool keepSave = false)
        {
            this.readSpawnPoints = readSpawnPoints;
            Install = install;
            Array.Fill(assignments, -1);
            for (int i = 0; i < last.Assignments.Count; i++) assignments[i] = last.Assignments[i];
            C3LobbyPlayer self = last.Player(promoted) ??
                throw new ArgumentException($"Player {promoted} is not in the room.", nameof(promoted));
            BotTypes = botTypes;
            GameName = last.GameName;
            previewRevision = last.PreviewRevision;
            Password = password;
            Map = last.Map;
            assignmentSpawnCount = Map.Parameters(Math.Max(1, C3SpawnAssignment.Starts(
                last.Seats.Where(seat => seat.Plays).Select(seat => seat.Team).ToArray(), last.Map.StartPositions))).Players;
            Rules = !HasPassword && last.Rules.Spectators == C3SpectatorsRule.Password
                ? last.Rules.WithSpectators(C3SpectatorsRule.Off)
                : last.Rules;
            for (int index = 0; index < seats.Length; index++)
            {
                C3LobbySeat seat = last.Seats[index];
                nextOrder = Math.Max(nextOrder, seat.Order + 1);
                if (seat.Bot is { } bot && C3BotTypes.Find(botTypes, bot) == null)
                {
                    if (last.BotType(bot) is { } type) Keep(type);
                    else
                    {
                        seats[index] = seat.With(C3LobbySeatKind.Open);
                        Stamp(index);
                        continue;
                    }
                }

                if (!seat.HasPlayer || seat.Player == promoted)
                {
                    seats[index] = seat.WithPlayer(seat.HasPlayer ? HostPlayer : -1);
                    continue;
                }

                seats[index] = seat.WithPlayer(-1).With(C3LobbySeatKind.Open);
                Stamp(index);
                if (last.Player(seat.Player) is { } player && (!player.IsHost || handedOver))
                    reserved.Add((player.Name, index, seat.Kind == C3LobbySeatKind.Spectator, seat.Order));
            }

            players[HostPlayer] = new C3LobbyPlayer(HostPlayer, self.Name, true, true, self.Seat);
            Save = last.Save;
            if (Save != null && !keepSave) SetSave(null);
        }

        // A hosted room: OpenSeatsAtStart empty Open seats, one of them its
        // controller's to come, the rest Closed, no password.
        public C3LobbyState(IReadOnlyList<C3BotType> botTypes, C3Runtime.C3GameInstallation install, string gameName,
            C3LobbyMap map, C3MatchRules rules, Func<MapParameters, C3MatchRules, IReadOnlyList<GeneratorVector2>>? readSpawnPoints = null)
        {
            this.readSpawnPoints = readSpawnPoints;
            Install = install;
            Array.Fill(assignments, -1);
            BotTypes = botTypes;
            GameName = Clip(gameName, MaximumGameNameLength, "Game");
            Password = string.Empty;
            Map = map;
            Rules = (rules.Spectators == C3SpectatorsRule.Password
                ? rules.WithSpectators(C3SpectatorsRule.Off)
                : rules).OnGeneratedMap();
            Hosted = true;
            for (int index = 0; index < seats.Length; index++)
            {
                seats[index] = new C3LobbySeat(index < MaximumPlaying ? C3LobbySeatKind.Open : C3LobbySeatKind.Closed,
                    null, -1, null, 0, index % Colours);
            }
            CloseSpareSeats();
        }

        // Raised after every change; the host broadcasts the new snapshot.
        public event Action? Changed;

        public string GameName { get; private set; }
        // Fitted to its generator's schema under the room's addons
        // (C3RoomOptions.Fit), so every field is named and offered.
        public C3LobbyMap Map
        {
            get => FittedMap(out _);
            private set => map = value;
        }

        private C3LobbyMap map;

        private C3LobbyMap FittedMap(out C3PresetLoadException? failure)
        {
            var loaded = LoadPresets(rules);
            failure = loaded.Failure;
            if (loaded.Pending || failure != null) return map;
            try { return C3RoomOptions.Fit(loaded.Presets, map); }
            catch (C3PresetLoadException exception)
            {
                failure = exception;
                return map;
            }
        }
        // The rules with every preset named, the defaults of Presets included.
        public C3MatchRules Rules
        {
            get => PresetsFor(rules).Complete(rules);
            private set => rules = value;
        }

        private C3MatchRules rules;

        // The presets the rules choose from: those of the gameplay data their
        // addons load (C3WorldCatalogLoader.Presets).
        public C3MatchPresets Presets => PresetsFor(rules);

        private C3MatchPresets PresetsFor(C3MatchRules of) => LoadPresets(of).Presets;

        private PresetResult LoadPresets(C3MatchRules of)
        {
            PresetRequest request = RequestPresets(of);
            if (!of.Addons.SequenceEqual(rules.Addons)) request.Settle();
            return request.Result;
        }

        private PresetRequest RequestPresets(C3MatchRules of)
        {
            C3AddonRegistry registry = Install.KnownAddons;
            C3SettingsValues values = Install.Settings?.Invoke() ?? default;
            var selection = (registry, values.Addons, values.AddonOrder);
            if (selection != presetSelection)
            {
                // A staged change must leave the live room's requests running until it commits.
                if (stagedFrom == null || presetCancellation != stagedFrom.presetCancellation) CancelPresets();
                presetCancellation = new CancellationTokenSource();
                presetSelection = selection;
                presetLoads = new();
            }
            string addons = string.Join(",", of.Addons);
            if (!presetLoads.TryGetValue(addons, out PresetRequest? request))
            {
                CancellationToken cancellation = presetCancellation?.Token ?? new CancellationToken(true);
                Task<PresetResult> loading = LoadAsync(Install, of, cancellation);
                request = new PresetRequest(loading);
                presetLoads.Add(addons, request);
                C3Background.Run("lobby presets", () => loading, cancellation);
            }
            return request;
        }

        private readonly struct PresetResult
        {
            public PresetResult(C3MatchPresets presets, C3PresetLoadException? failure, bool pending = false,
                IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? labels = null)
            {
                Presets = presets;
                Failure = failure;
                Pending = pending;
                Labels = labels;
            }

            public C3MatchPresets Presets { get; }
            public C3PresetLoadException? Failure { get; }
            public bool Pending { get; }
            public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Labels { get; }
        }

        private sealed class PresetRequest
        {
            public PresetRequest(Task<PresetResult> loading)
            {
                Loading = loading;
                Settle();
            }

            public Task<PresetResult> Loading { get; }
            public PresetResult Result { get; private set; } = new(C3MatchPresets.None, null, pending: true);

            public void Settle()
            {
                if (!Result.Pending || !Loading.IsCompletedSuccessfully) return;
                Result = Loading.Result;
            }
        }

        private static async Task<PresetResult> LoadAsync(C3GameInstallation install,
            C3MatchRules rules, CancellationToken cancellation)
        {
            var readLabels = C3RoomOptions.LabelReader(install, rules, cancellation);
            try
            {
                C3MatchPresets presets = await C3WorldCatalogLoader.PresetsAsync(install, rules, cancellationToken: cancellation)
                    .ConfigureAwait(false);
                return new PresetResult(presets, null, labels: await readLabels().ConfigureAwait(false));
            }
            catch (C3PresetLoadException failure)
            {
                return new PresetResult(await C3WorldCatalogLoader.FallbackPresetsAsync(install, failure, cancellation)
                    .ConfigureAwait(false), failure);
            }
        }

        private CancellationTokenSource? presetCancellation;
        private (C3AddonRegistry? Registry, string? Enabled, string? Order) presetSelection;
        private Dictionary<string, PresetRequest> presetLoads = new();
        private C3LobbyState? stagedFrom;
        private PresetRequest? publishedPresets;
        private PresetRequest? raisedPresets;
        private Task<IReadOnlyList<GeneratorVector2>>? layout;

        private Task<int>? terrainLoading;
        internal bool PresetsPending => LoadPresets(rules).Pending || terrainLoading != null;
        private (PresetRequest? Presets, string? Map) previewSelection;
        private uint previewRevision;

        internal (uint Revision, string? Key) PreviewSelection =>
            PreviewSelectionOf(PresetFailure?.InnerException is C3WireFormatException ? map : Map);

        private (uint Revision, string? Key) PreviewSelectionOf(C3LobbyMap fitted)
        {
            string? key = Save == null ? C3RoomPreview.Key(C3RoomPreview.Parameters(fitted, Starts(fitted))) : null;
            var selection = (RequestPresets(rules), key);
            if (previewSelection != selection)
            {
                previewSelection = selection;
                previewRevision++;
            }
            return (previewRevision, key);
        }

        internal Task PreparePresetsAsync() => Task.WhenAll(RequestPresets(rules).Loading, terrainLoading ?? Task.CompletedTask);

        internal async Task PrepareSettingsAsync(C3MatchRules? offered = null, CancellationToken cancellation = default)
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                PresetRequest current = RequestPresets(rules);
                PresetRequest requested = RequestPresets(Policy != null ? rules : offered ?? rules);
                try
                {
                    await WaitForRoomWork(Task.WhenAll(current.Loading, requested.Loading, terrainLoading ?? Task.CompletedTask),
                        cancellation);
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested &&
                    current != RequestPresets(rules))
                {
                    continue;
                }
                cancellation.ThrowIfCancellationRequested();
                if (current != RequestPresets(rules) || requested != RequestPresets(Policy != null ? rules : offered ?? rules))
                    continue;
                UpdatePresets();
                return;
            }
        }

        internal async Task PrepareLobbyAsync(CancellationToken cancellation = default)
        {
            await PrepareSettingsAsync(cancellation: cancellation);
            while (layout is { } pending)
            {
                try { await WaitForRoomWork(pending, cancellation); }
                catch (Exception exception) when (exception is GeneratorRefusal or C3PresetLoadException) { }
                cancellation.ThrowIfCancellationRequested();
                await PrepareSettingsAsync(cancellation: cancellation);
            }
        }

        private static async Task WaitForRoomWork(Task work, CancellationToken cancellation)
        {
            if (cancellation.CanBeCanceled && !work.IsCompleted)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = cancellation.Register(() => cancelled.TrySetResult(true));
                if (await Task.WhenAny(work, cancelled.Task).ConfigureAwait(false) != work)
                {
                    _ = work.ContinueWith(ended => ended.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    cancellation.ThrowIfCancellationRequested();
                }
            }
            await work.ConfigureAwait(false);
        }

        internal void ReadTerrainTypes(string root)
        {
            Task<int> loading = C3MapGeneration.InstalledTerrainTypesAsync(root);
            if (loading.IsCompletedSuccessfully) TerrainTypes = loading.Result;
            else terrainLoading = loading;
        }

        internal void CancelPresets()
        {
            presetCancellation?.Cancel();
            presetCancellation?.Dispose();
            presetCancellation = null;
        }

        // The host consumes results on its update loop, where it can publish a
        // new snapshot without a worker touching the room or its connections.
        internal void UpdatePresets()
        {
            if (terrainLoading is { IsCompleted: true } terrain)
            {
                terrainLoading = null;
                TerrainTypes = terrain.GetAwaiter().GetResult();
                publishedPresets = null;
            }
            PresetRequest current = RequestPresets(rules);
            current.Settle();
            var loaded = current.Result;
            if (!loaded.Pending && publishedPresets != current)
            {
                publishedPresets = current;
                assignmentRoster = string.Empty;
                layout = null;
                FitTerrainType();
                if (Save == null && loaded.Failure == null) DropUnofferedNations();
                Raise();
            }
            else if (current != raisedPresets || layout?.IsCompleted == true) Raise();
        }

        internal C3LobbyRequestRejectReason? UseLocalAddons(IReadOnlyList<string> addons, string? gameName = null)
        {
            if (Save != null || rules.Addons.SequenceEqual(addons)) return null;
            C3LobbyState next = Stage();
            if (gameName != null) next.GameName = Clip(gameName, MaximumGameNameLength, "Game");
            next.rules = rules.WithAddons(addons);
            next.assignmentRoster = string.Empty;
            return Publish(next, C3LobbyRequestRejectReason.OptionUnavailable);
        }

        // The nations a seat may take under the room's rules.
        public IReadOnlyList<C3Nation> Nations => C3PlayableNations.Of(Install, Rules);
        public string Password { get; }
        public bool Hosted { get; }

        // The save the room continues (SetSave), or null for a generated map.
        public C3SavedGame? Save { get; private set; }
        public IReadOnlyList<C3BotType> BotTypes { get; private set; }
        // The installation this server runs from: the addons it holds.
        public C3Runtime.C3GameInstallation Install { get; }
        // The types of AI seats that a save or the previous host gave the
        // room and BotTypes lacks: the seats keep them and stay idle.
        private Dictionary<string, C3BotType> kept = new();
        private readonly Random nameRandom = new();
        public bool HasPassword => Password.Length != 0;

        public int PlayerCount
        {
            get
            {
                int count = 0;
                foreach (C3LobbyPlayer? player in players) count += player.HasValue ? 1 : 0;
                return count;
            }
        }

        public int PlayingCount
        {
            get
            {
                int count = 0;
                foreach (C3LobbySeat seat in seats) count += seat.Plays ? 1 : 0;
                return count;
            }
        }

        // The start points the playing seats take under these rules: one
        // each, or one a team when teams share starts.
        public int StartPoints => Starts(Map);

        private int Starts(C3LobbyMap map) => Math.Max(1, C3SpawnAssignment.Starts(PlayingTeams, map.StartPositions));
        private int Least(C3LobbyMap map) => Math.Max(1, C3SpawnAssignment.Least(PlayingTeams, map.StartPositions));

        private int[] PlayingTeams => seats.Where(seat => seat.Plays).Select(seat => seat.Team).ToArray();

        // What room browsers list.
        public C3LobbySummary Summary
        {
            get
            {
                C3LobbyPlayer? host = players.FirstOrDefault(player => player?.IsHost == true);
                int hostColor = host is { } seated ? seats[seated.Seat].Color : 0;
                C3MatchRules fitted = Rules;
                C3LobbyRosterSeat[] roster = seats.Select(seat =>
                    C3LobbyRosterSeat.Of(seat, seat.HasPlayer ? players[seat.Player] : null, fitted.HideNames, Install)).ToArray();
                return new C3LobbySummary(GameName, host?.Name ?? string.Empty, hostColor, PlayingCount,
                    seats.Count(seat => seat.Kind is C3LobbySeatKind.Open or C3LobbySeatKind.Ai), HasPassword, Map, fitted,
                    roster);
            }
        }

        public C3LobbySnapshot Snapshot()
        {
            List<C3LobbyPlayer> present = new();
            foreach (C3LobbyPlayer? player in players)
                if (player is { } value) present.Add(value.WithDownload(downloads[value.Id].Kind, downloads[value.Id].Percent));
            // A hidden preview keeps the assignment server-side until Finalize.
            int[] shown = (int[])assignments.Clone();
            C3LobbyMap fitted = FittedMap(out C3PresetLoadException? failure);
            C3MatchRules currentRules = Rules;
            List<C3BotType> missing = new();
            foreach (C3LobbySeat seat in seats)
                if (seat.Bot is { } bot && kept.TryGetValue(bot, out C3BotType type) &&
                    C3BotTypes.Find(BotTypes, bot) == null && !missing.Contains(type))
                    missing.Add(type);
            C3RoomOptions offered = Options(fitted, currentRules, ref failure);
            if (failure?.InnerException is C3WireFormatException) fitted = map;
            if (fitted.Preview != C3MapPreview.Full) Array.Fill(shown, -1);
            PresetFailure = failure;
            return new C3LobbySnapshot(GameName, fitted, currentRules, (C3LobbySeat[])seats.Clone(), present, BotTypes, shown, Save,
                missing, SavePending, offered, RoomAddons(), MapFailed || failure != null || PresetsPending || layout != null,
                AddonSharing, PreviewSelectionOf(fitted).Revision);
        }

        // The local host can show the diagnostic behind the snapshot's map failure.
        internal C3PresetLoadException? PresetFailure { get; private set; }

        private C3LobbyState Stage()
        {
            var next = (C3LobbyState)MemberwiseClone();
            next.seats = (C3LobbySeat[])seats.Clone();
            next.players = (C3LobbyPlayer?[])players.Clone();
            next.reserved = new(reserved);
            next.assignments = (int[])assignments.Clone();
            next.kept = new(kept);
            next.Changed = null;
            next.stagedFrom = this;
            return next;
        }

        private C3LobbyRequestRejectReason? Publish(C3LobbyState next, C3LobbyRequestRejectReason refusal,
            Action? beforeCommit = null)
        {
            try
            {
                if (!FitsOnWire(next)) return refusal;
                beforeCommit?.Invoke();
                if (presetCancellation != next.presetCancellation) CancelPresets();
                presetCancellation = next.presetCancellation;
                presetSelection = next.presetSelection;
                presetLoads = next.presetLoads;
            }
            finally
            {
                if (next.presetCancellation != presetCancellation) next.CancelPresets();
            }
            seats = next.seats;
            players = next.players;
            reserved = next.reserved;
            assignments = next.assignments;
            kept = next.kept;
            nextOrder = next.nextOrder;
            assignmentRoster = next.assignmentRoster;
            GameName = next.GameName;
            map = next.map;
            rules = next.rules;
            Save = next.Save;
            BotTypes = next.BotTypes;
            optionalOn = next.optionalOn;
            PolicySettings = next.PolicySettings;
            options = next.options;
            RefreshAssignments();
            raisedPresets = RequestPresets(rules);
            Changed?.Invoke();
            return null;
        }

        private bool FitsOnWire(C3LobbyState next)
        {
            C3SettingsValues previous = PolicySettings;
            // Generator-only addons are resolved through the installation's settings.
            PolicySettings = next.PolicySettings;
            try
            {
                if (next.Save == null && !rules.Addons.SequenceEqual(next.rules.Addons)) next.DropUnofferedNations();
                next.NameBots();
                C3LobbySnapshot snapshot = next.Snapshot();
                if (next.PresetFailure?.InnerException is C3WireFormatException) return false;
                C3LobbyStateCodec.CheckState(snapshot);
                return true;
            }
            catch (Exception exception) when (exception is C3WireFormatException or ArgumentException or OverflowException)
            {
                return false;
            }
            finally { PolicySettings = previous; }
        }

        // How many terrain types this server generates (C3RoomOptions); a
        // room on a shape it does not make falls back to the first it does,
        // the base game's Land.
        public int TerrainTypes
        {
            get => terrainTypes;
            set
            {
                terrainTypes = value;
                if (FitTerrainType()) Raise();
            }
        }

        private bool FitTerrainType()
        {
            C3LobbyMap current = Map;
            Dictionary<string, string> settings = current.ToMap();
            const string key = C3MatchPresets.ShapeField;
            if (Save != null || !settings.TryGetValue(key, out string shape) ||
                Options(current).Find(key) is not { } option || option.Find(shape) is { Available: true }) return false;
            if (option.Values.FirstOrDefault(value => value.Name != C3SettingField.Random && value.Available) is not { } first) return false;
            settings[key] = first.Name;
            Map = C3LobbyMap.FromMap(settings);
            Array.Fill(assignments, -1);
            assignmentRoster = string.Empty;
            return true;
        }

        private int terrainTypes = C3RoomOptions.AllTerrainTypes;

        // The last options built, kept while what they depend on stays the
        // same: the host sends them again only once they change. The rules
        // choose only the presets; the rest of them is checked against the
        // wire's bound without building the options again.
        private ((PresetResult Loaded, C3LobbyMap Map, int Playing, int Terrains, bool Continuing, bool FromMap,
            bool Unplayed, bool Password) Key, C3RoomOptions Built, C3MatchRules? Checked, C3RoomOptions Options,
            C3PresetLoadException? Failure)? options;

        private C3RoomOptions Options(C3LobbyMap map)
        {
            C3PresetLoadException? failure = LoadPresets(rules).Failure;
            return Options(map, Rules, ref failure);
        }

        private C3RoomOptions Options(C3LobbyMap map, C3MatchRules rules, ref C3PresetLoadException? failure)
        {
            if (failure != null) return Options(map, rules, default, ref failure);
            try { return Options(map, rules, LoadPresets(rules), ref failure); }
            catch (C3PresetLoadException exception)
            {
                failure = exception;
                return Options(map, rules, default, ref failure);
            }
        }

        private C3RoomOptions Options(C3LobbyMap map, C3MatchRules rules, PresetResult loaded,
            ref C3PresetLoadException? failure)
        {
            C3MatchPresets presets = loaded.Presets ?? C3MatchPresets.None;
            var key = (Loaded: loaded, Map: map, Playing: Least(map), Terrains: terrainTypes, Continuing: Save != null,
                FromMap: Save != null && presets.IsFromMap(Save.Rules), Unplayed: Save is { Played: false }, Password: HasPassword);
            if (options is not { } cached || !cached.Key.Equals(key))
            {
                C3RoomOptions built = C3RoomOptions.Build(presets, key.Map, key.Playing, key.Terrains, key.Continuing,
                    fromMap: key.FromMap, hasPassword: key.Password, unplayed: key.Unplayed).WithLabels(loaded.Labels);
                cached = (key, built, null, built, null);
            }
            if (cached.Checked is not { } checkedRules || !checkedRules.Equals(rules))
            {
                C3PresetLoadException? wireFailure = null;
                try { C3LobbyStateCodec.CheckForm(map, rules, cached.Built); }
                catch (C3WireFormatException exception)
                {
                    wireFailure = new C3PresetLoadException(string.Join(", ", rules.Addons), exception.Message, exception);
                }
                C3RoomOptions shown = wireFailure == null ? cached.Built
                    : cached.Failure != null ? cached.Options : new C3RoomOptions(Array.Empty<C3RoomOption>());
                cached = (cached.Key, cached.Built, rules, shown, wireFailure);
            }
            options = cached;
            failure = cached.Failure ?? failure;
            return cached.Options;
        }

        private static Dictionary<string, string> Settings(C3LobbyMap map, C3MatchRules rules)
        {
            Dictionary<string, string> values = rules.ToMap();
            foreach (var value in map.ToMap()) values.Add(value.Key, value.Value);
            return values;
        }

        // A bot type the room offers or one of its seats kept.
        public C3BotType? BotType(string id) =>
            C3BotTypes.Find(BotTypes, id) ?? (kept.TryGetValue(id, out C3BotType type) ? type : null);

        private void Keep(C3BotType type)
        {
            if (C3BotTypes.Find(BotTypes, type.Id) == null) kept[type.Id] = type;
        }

        // A joiner with the room's password takes the first empty Open seat
        // and spectates there once MaximumPlaying seats play. Null when seated.
        public C3LobbyRejectReason? Join(string name, string password, out int id)
        {
            id = -1;
            if (!string.Equals(password, Password, StringComparison.Ordinal)) return C3LobbyRejectReason.WrongPassword;
            string clipped = ClipName(name);
            int reservation = reserved.FindIndex(entry => entry.Name == clipped && Empty(entry.Seat));
            // With a save, a player its saved human's country waits for sits
            // there; anyone else spectates until a country is taken or given.
            // A save nobody played yet seats as a fresh room does.
            bool watching = false;
            int seat = reservation >= 0 ? reserved[reservation].Seat
                : Save is { Unplayed: false } ? SavedSeatOf(clipped) : FreeSeat();
            if (seat < 0 && Save != null)
            {
                seat = SpectatorSeat();
                watching = true;
            }

            if (seat < 0) return C3LobbyRejectReason.Full;
            for (int candidate = 1; candidate < MaximumPlayers; candidate++)
            {
                if (players[candidate] != null) continue;
                id = candidate;
                break;
            }

            if (id < 0) return C3LobbyRejectReason.Full;
            bool spectating = false;
            if (reserved.FindIndex(entry => entry.Seat == seat) is var held and >= 0)
            {
                // Only its own player gets a reserved seat back as it was.
                if (held == reservation)
                {
                    spectating = reserved[held].Spectating;
                    seats[seat] = seats[seat].WithOrder(reserved[held].Order);
                }

                reserved.RemoveAt(held);
            }

            players[id] = new C3LobbyPlayer(id, clipped, false, false, seat);
            downloads[id] = default;
            if (spectating || watching || !CanPlay(seat) || PlayingCount >= PlayingCapacity)
                seats[seat] = seats[seat].With(C3LobbySeatKind.Spectator);
            seats[seat] = seats[seat].WithPlayer(id);
            Stamp(seat);
            TakeFreeColour(seat);
            Raise();
            return null;
        }

        // A joiner leaves or is kicked; its seat empties back to Open.
        public void Leave(int id)
        {
            if (id == HostPlayer) throw new ArgumentException("The host closes the room instead.", nameof(id));
            if (players[id] is not { } player) return;
            seats[player.Seat] = seats[player.Seat].WithPlayer(-1).With(C3LobbySeatKind.Open);
            Stamp(player.Seat);
            players[id] = null;
            Raise();
        }

        // The player's own seat becomes a Spectator seat, or an Open one. With
        // a save, a player leaves its country for a spectator's seat; one
        // there takes a country instead (TakeSeat).
        public C3LobbyRequestRejectReason? SetSpectator(int id, bool spectate)
        {
            C3LobbyPlayer player = Require(id);
            if (Save is not { } save)
                return SetSeat(player.Seat, spectate ? C3LobbySeatKind.Spectator : C3LobbySeatKind.Open);
            if (seats[player.Seat].Spectates == spectate) return null;
            if (spectate)
            {
                if (!Watch(id)) return C3LobbyRequestRejectReason.SeatUnavailable;
            }
            else if (player.Seat < save.Countries.Count)
                seats[player.Seat] = seats[player.Seat].With(C3LobbySeatKind.Open);
            else return C3LobbyRequestRejectReason.SeatUnavailable;
            Unready(id);
            Raise();
            return null;
        }

        // A hosted room's addons, its server's configuration (UsePolicy):
        // only its controller turns the optional ones (SetAddon). Null lets
        // the host's settings name them.
        public C3RoomAddonPolicy? Policy { get; private set; }

        // The server's settings with the room's addons on as the policy and
        // its controller have them: what its match plays with.
        public C3Runtime.C3SettingsValues PolicySettings { get; private set; }

        private C3Runtime.C3SettingsValues serverSettings;
        private List<string> optionalOn = new();

        public void UsePolicy(C3RoomAddonPolicy policy, in C3Runtime.C3SettingsValues settings)
        {
            Policy = policy;
            serverSettings = settings;
            optionalOn.Clear();
            optionalOn.AddRange(policy.Default);
            ApplyPolicy();
            if (Save == null) DropUnofferedNations();
        }

        // The rules name the common addons that are on, in load order, a
        // save's rules the ones it recorded; the seats are offered the bot
        // types of the bot addons that are on. An AI seat of a type no
        // longer offered opens.
        private void ApplyPolicy()
        {
            C3Runtime.C3AddonRegistry registry = Install.Addons;
            PolicySettings = Policy!.Settings(registry, serverSettings, optionalOn);
            if (Save == null) rules = PolicyRules(registry);
            BotTypes = C3Bot.C3BotAddon.Offered(registry, PolicySettings);
            for (int index = 0; index < seats.Length; index++)
            {
                if (seats[index].Bot is not { } bot || C3BotTypes.Find(BotTypes, bot) != null || kept.ContainsKey(bot)) continue;
                seats[index] = seats[index].With(C3LobbySeatKind.Open);
                Stamp(index);
            }
        }

        // The controller turns the policy's optional addons on or off at
        // once: all of them or, refused, none, in one change of the room. It
        // asks nobody again: a joiner that has to download one takes its own
        // ready back (C3LobbyClient). A save fixes the common addons.
        public C3LobbyRequestRejectReason? SetAddons(int id, IReadOnlyList<(string Id, bool On)> turned)
        {
            if (!Controls(id)) return C3LobbyRequestRejectReason.NotController;
            foreach ((string addon, _) in turned)
            {
                if (Policy == null || !Policy.Optional.Contains(addon)) return C3LobbyRequestRejectReason.OptionUnavailable;
                if (Save != null && Install.Addons.Find(addon)?.Manifest.Common == true)
                    return C3LobbyRequestRejectReason.FixedBySave;
            }

            List<string> staged = new(optionalOn);
            foreach ((string addon, bool on) in turned)
            {
                if (staged.Contains(addon) == on) continue;
                if (on) staged.Add(addon);
                else staged.Remove(addon);
            }

            if (staged.SequenceEqual(optionalOn)) return null;
            C3LobbyState next = Stage();
            next.optionalOn = staged;
            next.ApplyPolicy();
            return Publish(next, C3LobbyRequestRejectReason.OptionUnavailable);
        }

        private C3MatchRules PolicyRules(C3Runtime.C3AddonRegistry registry) =>
            rules.WithAddons(C3MatchRules.Fitting(C3MatchRules.EnabledAddons(registry, PolicySettings), registry));

        public C3LobbyRequestRejectReason? SetAddon(int id, string addon, bool on) => SetAddons(id, new[] { (addon, on) });

        // The room's addons as its members see them: under a policy every
        // addon it names, a save's needed ones required, otherwise the
        // common ones the rules or the save name.
        private IReadOnlyList<C3RoomAddon> RoomAddons()
        {
            IReadOnlyList<C3RoomAddon> active = C3RoomAddon.Of(Rules, Install.KnownAddons, Save);
            if (Policy is not { } policy) return active;
            var addons = new List<C3RoomAddon>();
            foreach (C3RoomAddon addon in active)
                addons.Add(new C3RoomAddon(addon.Id, addon.Version,
                    Save == null && policy.Optional.Contains(addon.Id) ? C3RoomAddonState.On : C3RoomAddonState.Required));
            foreach (C3Runtime.C3Addon addon in Install.KnownAddons.Addons)
            {
                bool required = policy.Required.Contains(addon.Id);
                if (!required && !policy.Optional.Contains(addon.Id) || addons.Exists(listed => listed.Id == addon.Id))
                    continue;
                bool host = addon.Manifest.GeneratorOnly, bot = !addon.Manifest.Common && !host;
                // A save names the common addons alone.
                if (!bot && !host && (Save != null || required)) continue;
                addons.Add(new C3RoomAddon(addon.Id, addon.Manifest.Version,
                    required ? C3RoomAddonState.Required : optionalOn.Contains(addon.Id) ? C3RoomAddonState.On : C3RoomAddonState.Off,
                    bot, host));
            }

            return addons;
        }

        // Whether the room's server sends a joiner an addon it lacks: its
        // host's setting, a hosted room's configuration.
        public C3Runtime.C3AddonSharing AddonSharing { get; private set; }

        public void SetAddonSharing(C3Runtime.C3AddonSharing sharing)
        {
            if (AddonSharing == sharing) return;
            AddonSharing = sharing;
            Raise();
        }

        // A hosted room's server is receiving or reading its controller's
        // pick: the room does not start meanwhile (C3LobbyStartBlock.SavePending).
        public bool SavePending { get; private set; }

        public void SetSavePending(bool pending)
        {
            if (SavePending == pending) return;
            SavePending = pending;
            Raise();
        }

        // The room's server could not generate the room's map: the room
        // does not start until its settings generate (C3LobbyStartBlock.MapFailed).
        public bool MapFailed { get; private set; }

        public void SetMapFailed(bool failed)
        {
            if (MapFailed == failed) return;
            MapFailed = failed;
            Raise();
        }

        // A hosted room's controller, or none. Like a host, it is always ready.
        public void SetController(int? id)
        {
            bool changed = false;
            for (int index = 0; index < players.Length; index++)
            {
                if (players[index] is not { } player || player.IsHost == (index == id)) continue;
                players[index] = new C3LobbyPlayer(index, player.Name, index == id, index == id || player.Ready,
                    player.Seat);
                changed = true;
            }

            if (changed) Raise();
        }

        // The player has the host's say: the host, or a hosted room's controller.
        public bool Controls(int id) => id is >= 0 and < MaximumPlayers && players[id] is { IsHost: true };

        // saveDigest: the save the player saw the room continue; a ready for
        // another pick is refused. addons: what the player holds of the
        // room's addons (C3RoomAddon.Held); a ready without the same
        // versions and content is refused.
        public C3LobbyRequestRejectReason? SetReady(int id, bool ready, byte[]? saveDigest = null, bool fully = false,
            byte[]? addons = null)
        {
            C3LobbyPlayer player = Require(id);
            if (player.IsHost || player.Ready == ready && player.FullyReady == (ready && fully)) return null;
            if (ready && Save != null && (saveDigest == null || !saveDigest.AsSpan().SequenceEqual(Save.Digest)))
                return C3LobbyRequestRejectReason.MissingSave;
            if (ready && !HoldsAddons(addons)) return C3LobbyRequestRejectReason.MissingAddon;
            players[id] = new C3LobbyPlayer(id, player.Name, false, ready, player.Seat, fully);
            Raise();
            return null;
        }

        // What the player still downloads for the room; None once it holds it.
        public void SetDownload(int id, C3LobbyDownload kind, int percent)
        {
            Require(id);
            (C3LobbyDownload, int) download = kind == C3LobbyDownload.None ? default : (kind, Math.Clamp(percent, 0, 100));
            if (downloads[id] == download) return;
            downloads[id] = download;
            Raise();
        }

        // Whether a digest of what a player holds (C3RoomAddon.Held) is of
        // the room's addons as its server holds them. A hosted room's
        // controller is asked at Start, being ready without saying so.
        public bool HoldsAddons(byte[]? held)
        {
            C3Runtime.C3AddonRegistry registry = Install.Addons;
            IReadOnlyList<C3RoomAddon> room = C3RoomAddon.Of(Rules, registry, Save);
            return room.Count == 0 || held != null && held.AsSpan().SequenceEqual(C3RoomAddon.Held(room, registry));
        }

        // A seat whose nation the room's addons no longer bring goes back to
        // a random one, so every member sees what it plays.
        private void DropUnofferedNations()
        {
            IReadOnlyList<C3Nation> nations = Nations;
            if (nations.Count == 0) return;
            for (int index = 0; index < seats.Length; index++)
                if (seats[index].Nation is { } nation && !nations.Contains(nation))
                    seats[index] = seats[index].WithNation(null);
        }

        // Null picks a random nation at start. Locked countries are the
        // host's to set (SetSeatNation).
        public C3LobbyRequestRejectReason? SetNation(int id, C3Nation? nation, bool byHost = false)
        {
            C3LobbyPlayer player = Require(id);
            C3LobbySeat seat = seats[player.Seat];
            if (!seat.Plays) return C3LobbyRequestRejectReason.NotPlaying;
            if (Save != null) return C3LobbyRequestRejectReason.FixedBySave;
            if (Map.CountriesLocked && !byHost && !player.IsHost) return C3LobbyRequestRejectReason.OptionUnavailable;
            if (seat.Nation == nation) return null;
            seats[player.Seat] = seat.WithNation(nation);
            Unready(id);
            Raise();
            return null;
        }

        // Host (and a player for its own seat): what a seat is. A seat with a
        // player can only be Open or Spectator, an empty one anything but
        // Spectator (only a player spectates); MaximumPlaying seats play at most. An AI
        // seat's bot is one the room knows (BotType).
        public C3LobbyRequestRejectReason? SetSeat(int seat, C3LobbySeatKind kind, string? bot = null)
        {
            if ((kind == C3LobbySeatKind.Ai) != (bot != null) || bot != null && BotType(bot) == null)
                throw new ArgumentException($"An AI seat needs one of the room's bot types, not '{bot}'.", nameof(bot));
            if (seat < 0 || seat >= seats.Length) return C3LobbyRequestRejectReason.NoSuchSeat;
            if (Save is { } save && seat < save.Countries.Count) return SetCountry(seat, kind, bot);
            C3LobbySeat current = seats[seat];
            if (current.HasPlayer
                    ? kind is not (C3LobbySeatKind.Open or C3LobbySeatKind.Spectator)
                    : kind == C3LobbySeatKind.Spectator)
                return C3LobbyRequestRejectReason.SeatUnavailable;
            C3LobbySeat next = current.With(kind, bot);
            if (next.Equals(current)) return null;
            if (next.Plays && !current.Plays && (!CanPlay(seat) || PlayingCount >= PlayingCapacity))
                return C3LobbyRequestRejectReason.PlayingSeatsFull;
            seats[seat] = next;
            Stamp(seat);
            TakeFreeColour(seat);
            ClearReady();
            Raise();
            return null;
        }

        // A playing seat's colour, one no other playing seat has: the host
        // for any seat, a joiner for its own (the host passes its seat).
        public C3LobbyRequestRejectReason? SetColour(int seat, int colour)
        {
            if (seat < 0 || seat >= seats.Length) return C3LobbyRequestRejectReason.NoSuchSeat;
            if (colour is < 0 or >= Colours) throw new ArgumentOutOfRangeException(nameof(colour));
            C3LobbySeat current = seats[seat];
            if (!current.Plays) return C3LobbyRequestRejectReason.NotPlaying;
            if (Save != null) return C3LobbyRequestRejectReason.FixedBySave;
            if (current.Color == colour) return null;
            if (C3LobbySnapshot.ColourTaken(seats, seat, colour)) return C3LobbyRequestRejectReason.ColourTaken;
            seats[seat] = current.WithDetails(current.Nation, current.Team, colour);
            if (current.HasPlayer) Unready(current.Player);
            Raise();
            return null;
        }

        // A joiner's colour request for its own seat.
        public C3LobbyRequestRejectReason? SetOwnColour(int id, int colour) => SetColour(Require(id).Seat, colour);

        // Host: seat nation, team and colour.
        public void SetSeatDetails(int seat, C3Nation? nation, int team, int color)
        {
            seats[seat] = seats[seat].WithDetails(nation, team, color);
            if (seats[seat].HasPlayer) Unready(seats[seat].Player);
            ClearReady();
            Raise();
        }

        // Host: a seat's nation; a seated player's goes through its own choice.
        public C3LobbyRequestRejectReason? SetSeatNation(int seat, C3Nation? nation)
        {
            if (seat < 0 || seat >= seats.Length) return C3LobbyRequestRejectReason.NoSuchSeat;
            if (Save != null) return C3LobbyRequestRejectReason.FixedBySave;
            C3LobbySeat current = seats[seat];
            if (current.HasPlayer) return SetNation(current.Player, nation, byHost: true);
            SetSeatDetails(seat, nation, current.Team, current.Color);
            return null;
        }

        public C3LobbyRequestRejectReason? SetSeatTeam(int seat, int team)
        {
            if (seat < 0 || seat >= seats.Length) return C3LobbyRequestRejectReason.NoSuchSeat;
            if (Save != null) return C3LobbyRequestRejectReason.FixedBySave;
            C3LobbySeat current = seats[seat];
            SetSeatDetails(seat, current.Nation, team, current.Color);
            return null;
        }

        // A player's own team; locked teams are the host's (SetSeatTeam).
        public C3LobbyRequestRejectReason? SetOwnTeam(int id, int team)
        {
            C3LobbyPlayer player = Require(id);
            if (Map.TeamsLocked && !player.IsHost) return C3LobbyRequestRejectReason.OptionUnavailable;
            C3LobbySeat seat = seats[player.Seat];
            if (!seat.Plays) return C3LobbyRequestRejectReason.NotPlaying;
            if (Save != null) return C3LobbyRequestRejectReason.FixedBySave;
            if (seat.Team == team) return null;
            seats[player.Seat] = seat.WithDetails(seat.Nation, team, seat.Color);
            Unready(id);
            Raise();
            return null;
        }

        // Host: the game name and the generated world's settings.
        // A save fixes the terrain and the rules a continued match may not
        // change (C3MatchRules.Continued). Its countries keep their places,
        // so the placement fields only follow the map preview.
        // Why map settings are refused under rules, in words, or null: a
        // generator, a field or a value the rules' addons do not bring, a
        // field the generator does not show, or a value a field does not
        // take (C3MapGeneration.Refusal). Settings that come in as text (a
        // room's script, a server's setup) are refused with it; the options'
        // own changes are fitted (SetSettings).
        public string? MapRefusal(C3LobbyMap map, C3MatchRules rules)
        {
            var loaded = LoadPresets(Policy != null ? rules.WithAddons(this.rules.Addons) : rules);
            if (loaded.Pending) return "The match presets are still loading.";
            if (loaded.Failure != null) return loaded.Failure.Message;
            try { return C3MapGeneration.Refusal(loaded.Presets, map.Values); }
            catch (C3PresetLoadException failure) { return failure.Message; }
        }

        public C3LobbyRequestRejectReason? SetSettings(string gameName, C3LobbyMap map, C3MatchRules rules)
        {
            try { return ApplySettings(gameName, map, rules); }
            catch (C3PresetLoadException) { return C3LobbyRequestRejectReason.OptionUnavailable; }
        }

        private C3LobbyRequestRejectReason? ApplySettings(string gameName, C3LobbyMap map, C3MatchRules rules)
        {
            // A preset or the last game's rules may hold As the map.
            if (Save == null) rules = rules.OnGeneratedMap();
            if (Policy != null) rules = rules.WithAddons(this.rules.Addons);
            else if (Save == null && !rules.Addons.SequenceEqual(this.rules.Addons) && map.Equals(Map) &&
                rules.WithAddons(this.rules.Addons).Equals(Rules))
                return UseLocalAddons(rules.Addons, gameName);
            var loaded = LoadPresets(rules);
            if (loaded.Pending || loaded.Failure != null) return C3LobbyRequestRejectReason.OptionUnavailable;
            rules = loaded.Presets.Complete(rules);
            // The change as the generator's resolve corrects it, told what changed.
            map = C3RoomOptions.Fit(loaded.Presets, map, Map);
            C3PresetLoadException? failure = null;
            C3RoomOptions offered = Options(map, rules, loaded, ref failure);
            if (failure != null) return C3LobbyRequestRejectReason.OptionUnavailable;
            if (Save is { } save)
            {
                C3MatchRules continued = save.Rules.Continued(rules, PresetsFor(save.Rules).IsFromMap(save.Rules), !save.Played);
                if (!map.SameTerrain(Map) || !PresetsFor(rules).Complete(continued).Equals(rules))
                    return C3LobbyRequestRejectReason.FixedBySave;
                if (map.Equals(Map) && rules.Equals(Rules)) return null;
                if (offered.Check(Settings(Map, Rules), Settings(map, rules)) is { } locked) return locked;
                C3LobbyState next = Stage();
                next.Map = map;
                if (!rules.WithAddons(Rules.Addons).Equals(Rules)) next.ClearReady();
                next.Rules = rules;
                return Publish(next, C3LobbyRequestRejectReason.OptionUnavailable);
            }

            if (map.SpawnCount(MaximumPlaying) < Least(map)) return C3LobbyRequestRejectReason.InvalidPlayerCount;
            if (map.NationPool.Drawable(C3PlayableNations.Of(Install, rules)).Length == 0)
                return C3LobbyRequestRejectReason.OptionUnavailable;
            if (offered.Check(Settings(Map, Rules), Settings(map, rules)) is { } unavailable) return unavailable;
            bool terrainChanged = !Map.SameTerrain(map);
            bool placementChanged = Map.StartPositions != map.StartPositions || Map.AssignmentSeed != map.AssignmentSeed;
            C3LobbyState generated = Stage();
            if (terrainChanged) Array.Fill(generated.assignments, -1);
            if (terrainChanged || placementChanged) generated.assignmentRoster = string.Empty;
            bool onlyAddons = map.Equals(Map) && !rules.Addons.SequenceEqual(Rules.Addons) &&
                rules.WithAddons(Rules.Addons).Equals(Rules);
            generated.GameName = Clip(gameName, MaximumGameNameLength, "Game");
            generated.Map = map;
            generated.Rules = rules;
            if (!onlyAddons) generated.ClearReady(fully: terrainChanged);
            return Publish(generated, C3LobbyRequestRejectReason.OptionUnavailable);
        }

        public C3LobbyRequestRejectReason? SetAssignments(int requester, IReadOnlyList<int> proposed)
        {
            if (!Controls(requester)) return C3LobbyRequestRejectReason.NotController;
            if (Save != null) return C3LobbyRequestRejectReason.FixedBySave;
            if (Map.StartPositions != C3StartPositions.Manual || proposed.Count != seats.Length)
                return C3LobbyRequestRejectReason.InvalidAssignment;
            // Teammates may stand on one point; another team's player may not.
            Dictionary<int, int> teamAt = new();
            int points = Map.Parameters(Starts(Map)).Players;
            for (int seat = 0; seat < seats.Length; seat++)
            {
                int point = proposed[seat], team = seats[seat].Team;
                if (point == -1) continue;
                if (!seats[seat].Plays || point < 0 || point >= points || teamAt.TryGetValue(point, out int holder) &&
                    (team == 0 || holder != team))
                    return C3LobbyRequestRejectReason.InvalidAssignment;
                teamAt[point] = team;
            }
            bool changed = false;
            for (int seat = 0; seat < seats.Length; seat++) changed |= assignments[seat] != proposed[seat];
            if (!changed) return null;
            for (int seat = 0; seat < seats.Length; seat++) assignments[seat] = proposed[seat];
            ClearReady();
            Raise();
            return null;
        }

        private void RefreshAssignments()
        {
            if (Save != null)
            {
                layout = null;
                Array.Fill(assignments, -1);
                assignmentRoster = string.Empty;
                return;
            }

            List<int> playing = new();
            List<int> teams = new();
            for (int seat = 0; seat < seats.Length; seat++)
            {
                if (seats[seat].Plays) { playing.Add(seat); teams.Add(seats[seat].Team); }
                else assignments[seat] = -1;
            }
            string roster = string.Join(",", playing) + ":" + string.Join(",", teams);
            var loaded = LoadPresets(rules);
            if (loaded.Pending || loaded.Failure != null)
            {
                layout = null;
                assignmentRoster = string.Empty;
                return;
            }
            C3LobbyMap current = FittedMap(out C3PresetLoadException? failure);
            if (failure != null) return;
            int count = current.Parameters(Starts(current)).Players;
            if (assignmentSpawnCount != count)
            {
                Array.Fill(assignments, -1);
                assignmentSpawnCount = count;
            }
            bool changed = assignmentRoster != roster;
            if (changed)
            {
                assignmentRoster = roster;
                layout = null;
            }
            else if (layout?.IsCompleted != true) return;
            if (current.StartPositions == C3StartPositions.Manual)
            {
                // A player who changed team leaves the other team's point.
                int[] kept = C3SpawnAssignment.Untangle(playing.Select(seat => assignments[seat]).ToArray(), teams, count);
                for (int index = 0; index < playing.Count; index++) assignments[playing[index]] = kept[index];
                return;
            }
            MapParameters parameters = current.Parameters(Starts(current));
            // A room that cannot read the layout draws without the points' positions.
            // Too few points to draw on: nobody is placed (C3LobbyStartBlock.TooFewPoints).
            if (parameters.Players < C3SpawnAssignment.Starts(teams, current.StartPositions))
            {
                Array.Fill(assignments, -1);
                return;
            }
            IReadOnlyList<GeneratorVector2> points;
            if (C3SpawnAssignment.NeedsPoints(teams, current.StartPositions) && readSpawnPoints is { } read)
            {
                C3MatchRules chosen = Rules;
                if (layout == null)
                {
                    Task<IReadOnlyList<GeneratorVector2>> reading = Task.Run(() => read(parameters, chosen));
                    layout = reading;
                    _ = reading.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
                if (!layout.IsCompleted) return;
                Task<IReadOnlyList<GeneratorVector2>> finished = layout;
                layout = null;
                try { points = finished.GetAwaiter().GetResult(); }
                catch (Exception exception) when (exception is GeneratorRefusal or C3PresetLoadException)
                {
                    Array.Fill(assignments, -1);
                    return;
                }
            }
            else points = new GeneratorVector2[parameters.Players];
            int[] drawn = C3SpawnAssignment.Draw(points, teams, current.AssignmentSeed, current.StartPositions);
            Array.Fill(assignments, -1);
            for (int index = 0; index < playing.Count; index++) assignments[playing[index]] = drawn[index];
        }

        public C3LobbyStartBlock StartBlock => Snapshot().StartBlock;

        // Resolves random nations and resources, turns the playing seats into the match's
        // countries (the k-th playing seat is world slot k), builds the roster
        // and generates every player's credential. Empty Open and Closed seats
        // produce nothing: no country, no starting units, no participant.
        public C3LobbyStart Finalize(Random random)
        {
            if (StartBlock != C3LobbyStartBlock.None)
                throw new InvalidOperationException($"The room cannot start: {StartBlock}.");
            if (Save is { } save) return FinalizeSave(save);
            PlayerSlotId[] slotOfSeat = new PlayerSlotId[seats.Length];
            List<C3MatchCountry> countries = new();
            for (int index = 0; index < seats.Length; index++)
            {
                C3LobbySeat seat = seats[index];
                if (!seat.Plays) continue;
                IReadOnlyList<C3Nation> nations = Nations;
                bool drawn = seat.Nation is not { } chosen || !nations.Contains(chosen);
                countries.Add(new C3MatchCountry(countries.Count, drawn ? Map.NationPool.Draw(random, nations) : seat.Nation!.Value,
                    seat.Team, seat.Color, seat.Bot is { } bot ? BotType(bot) : null, seat.NameKey, drawn));
                slotOfSeat[index] = C3MatchSetup.SlotOf(countries.Count - 1);
            }

            List<int> assigned = new();
            for (int seat = 0; seat < seats.Length; seat++) if (seats[seat].Plays) assigned.Add(assignments[seat]);
            MapParameters parameters = Map.Parameters(Starts(Map));
            C3MatchRules rules = Presets.Drawn(Rules, random);
            int[] spawnPoints = C3SpawnAssignment.FillUnassigned(assigned, parameters.Players, random,
                countries.Select(country => country.Team).ToArray());
            C3MatchSetup setup = new(parameters, countries, rules, spawnPoints, Map.Preview);
            List<C3MatchPlayer> roster = new();
            Dictionary<int, C3JoinCredential> credentials = new();
            foreach (C3LobbyPlayer? entry in players)
            {
                if (entry is not { } player) continue;
                C3JoinCredential credential = C3JoinCredential.Generate();
                credentials.Add(player.Id, credential);
                roster.Add(seats[player.Seat].Plays
                    ? new C3MatchPlayer(player.Name, C3PlayerKind.Human, C3ControlSet.Of(slotOfSeat[player.Seat]),
                        credential, player.IsHost)
                    : new C3MatchPlayer(player.Name, C3PlayerKind.Spectator, default, credential, player.IsHost));
            }

            return new C3LobbyStart(setup, C3MatchRoster.FromSetup(setup, roster, Hosted), credentials);
        }

        // Seat k is the save's country k: its player's, its AI's, or idle
        // when its seat stays Open.
        private C3LobbyStart FinalizeSave(C3SavedGame save)
        {
            List<C3RosterCountry> countries = new();
            for (int index = 0; index < save.Countries.Count; index++)
            {
                C3LobbySeat seat = seats[index];
                countries.Add(new C3RosterCountry(save.Countries[index].Slot,
                    seat.Kind == C3LobbySeatKind.Ai ? BotType(seat.Bot!) : null,
                    seat.Kind == C3LobbySeatKind.Ai ? seat.NameKey : null));
            }

            List<C3MatchPlayer> roster = new();
            Dictionary<int, C3JoinCredential> credentials = new();
            foreach (C3LobbyPlayer? entry in players)
            {
                if (entry is not { } player) continue;
                C3JoinCredential credential = C3JoinCredential.Generate();
                credentials.Add(player.Id, credential);
                roster.Add(seats[player.Seat].Plays && player.Seat < save.Countries.Count
                    ? new C3MatchPlayer(player.Name, C3PlayerKind.Human,
                        C3ControlSet.Of(save.Countries[player.Seat].Slot), credential, player.IsHost)
                    : new C3MatchPlayer(player.Name, C3PlayerKind.Spectator, default, credential, player.IsHost));
            }

            return new C3LobbyStart(save, Rules, new C3MatchRoster(countries, roster, Hosted), credentials);
        }

        // The host: continue a save, or go back to a generated map (null).
        // Every seat is laid out again. With a save, seat k is its country k,
        // with the saved nation, team and colour, AI with the bot that played
        // it (idle in the match when the room lacks it), else Open (idle
        // unless taken);
        // the seats after them are the spectators'. A player sits in the
        // country its saved human of the same name played, else spectates;
        // in a save nobody played yet, as without one.
        // Without one, players sit down again in the order they arrived: in
        // the first Open seat, else as spectators.
        public C3LobbyRequestRejectReason? SetSave(C3SavedGame? save) => SetSave(save, null);

        internal C3LobbyRequestRejectReason? SetSave(C3SavedGame? save, Action? beforeCommit)
        {
            if (save != null && save.Countries.Count is 0 or > MaximumPlaying)
                return C3LobbyRequestRejectReason.InvalidPlayerCount;
            if (Equals(Save, save))
            {
                beforeCommit?.Invoke();
                return null;
            }

            C3LobbyState next = Stage();
            next.ApplySave(save);
            return Publish(next, C3LobbyRequestRejectReason.SaveFailed, beforeCommit);
        }

        private void ApplySave(C3SavedGame? save)
        {
            List<C3LobbyPlayer> seated = new();
            foreach (C3LobbyPlayer? player in players)
                if (player is { } value) seated.Add(value);
            seated.Sort((left, right) => seats[left.Seat].Order.CompareTo(seats[right.Seat].Order));
            // Only a generated map's spectators chose to watch.
            bool[] spectating = new bool[MaximumPlayers];
            if (Save == null) foreach (C3LobbyPlayer player in seated) spectating[player.Id] = seats[player.Seat].Spectates;

            Save = save;
            kept.Clear();
            // Nobody sees the save while the players take their seats, unless
            // nobody played it yet: then its map shows no more than a fresh
            // room's. The rules start as its checkpoint's.
            if (save != null)
            {
                if (!save.Unplayed) Map = Map.WithPreview(C3MapPreview.Hidden);
                Rules = save.Rules;
            }
            else Rules = Rules.OnGeneratedMap();
            for (int index = 0; index < seats.Length; index++)
            {
                if (save == null)
                {
                    seats[index] = new C3LobbySeat(index < MaximumPlaying ? C3LobbySeatKind.Open : C3LobbySeatKind.Closed,
                        null, -1, null, 0, index % Colours);
                    continue;
                }

                // Every seat after the countries is open for a spectator.
                if (index >= save.Countries.Count)
                {
                    seats[index] = new C3LobbySeat(C3LobbySeatKind.Open, null, -1, null, 0, index % Colours);
                    continue;
                }

                C3SavedCountry country = save.Countries[index];
                if (country.Bot is { } saved) Keep(saved);
                string? bot = country.Bot?.Id;
                seats[index] = new C3LobbySeat(bot != null ? C3LobbySeatKind.Ai : C3LobbySeatKind.Open, bot, -1,
                    NationOf(country.Nation), country.Team is >= 0 and <= C3LobbySeat.MaximumTeam ? country.Team : 0,
                    (country.Color % Colours + Colours) % Colours, nameKey: bot != null ? country.NameKey : null);
            }

            reserved.Clear();
            foreach (C3LobbyPlayer player in seated)
            {
                int seat = save is { Unplayed: false } ? SavedSeatOf(player.Name) : spectating[player.Id] ? -1 : FreeSeat();
                // Local play names its one human the default: a save of it
                // is the host's own game.
                if (seat < 0 && save is { Unplayed: false } && player.Id == HostPlayer)
                    seat = SavedSeatOf(C3MatchRoster.DefaultPlayerName);
                bool watching = seat < 0 || spectating[player.Id] || save == null && PlayingCount >= PlayingCapacity;
                if (seat < 0) seat = SpectatorSeat();
                C3LobbySeat chosen = seats[seat];
                if (watching) chosen = chosen.With(C3LobbySeatKind.Spectator);
                seats[seat] = chosen.WithPlayer(player.Id);
                players[player.Id] = new C3LobbyPlayer(player.Id, player.Name, player.IsHost, player.IsHost, seat);
            }

            if (save == null) CloseSpareSeats();
            // Back on a generated map, the policy names the addons again.
            if (Policy != null) ApplyPolicy();
            for (int index = 0; index < seats.Length; index++) Stamp(index);
            Array.Fill(assignments, -1);
            assignmentRoster = string.Empty;
        }

        // A player plays a save's country nobody plays, an AI's included,
        // instead of its own seat.
        public C3LobbyRequestRejectReason? TakeSeat(int id, int seat)
        {
            Require(id);
            if (seat < 0 || seat >= seats.Length) return C3LobbyRequestRejectReason.NoSuchSeat;
            if (Save == null || !CanPlay(seat) || seats[seat].HasPlayer) return C3LobbyRequestRejectReason.SeatUnavailable;
            MoveTo(id, seat, spectate: false);
            Unready(id);
            Raise();
            return null;
        }

        // The host gives a save's country to a player; whoever played it
        // spectates, and the player's own seat empties.
        public C3LobbyRequestRejectReason? AssignCountry(int seat, int id)
        {
            C3LobbyPlayer player = Require(id);
            if (seat < 0 || seat >= seats.Length) return C3LobbyRequestRejectReason.NoSuchSeat;
            if (Save == null || !CanPlay(seat)) return C3LobbyRequestRejectReason.SeatUnavailable;
            if (player.Seat == seat && seats[seat].Plays) return null;
            // The country's player takes the given player's seat in its stead.
            if (seats[seat].HasPlayer)
            {
                int other = seats[seat].Player;
                int old = player.Seat;
                bool watching = seats[old].Spectates || !CanPlay(old);
                seats[old] = seats[old].With(watching ? C3LobbySeatKind.Spectator : C3LobbySeatKind.Open).WithPlayer(other);
                seats[seat] = seats[seat].With(C3LobbySeatKind.Open).WithPlayer(id);
                C3LobbyPlayer moved = players[other]!.Value;
                players[other] = new C3LobbyPlayer(other, moved.Name, moved.IsHost, moved.Ready, old);
                players[id] = new C3LobbyPlayer(id, player.Name, player.IsHost, player.Ready, seat);
            }
            else MoveTo(id, seat, spectate: false);
            ClearReady();
            Raise();
            return null;
        }

        // The host: a save's country is Open (idle unless taken) or an AI's;
        // its player, if any, spectates.
        private C3LobbyRequestRejectReason? SetCountry(int seat, C3LobbySeatKind kind, string? bot)
        {
            if (kind is not (C3LobbySeatKind.Open or C3LobbySeatKind.Ai)) return C3LobbyRequestRejectReason.SeatUnavailable;
            C3LobbySeat current = seats[seat];
            if (!current.HasPlayer && current.Kind == kind && current.Bot == bot) return null;
            if (current.HasPlayer && !Watch(current.Player)) return C3LobbyRequestRejectReason.SeatUnavailable;
            seats[seat] = seats[seat].With(kind, bot);
            Stamp(seat);
            ClearReady();
            Raise();
            return null;
        }

        // A player goes to a spectator's seat; false, changing nothing, when
        // none is free.
        private bool Watch(int id)
        {
            int seat = SpectatorSeat();
            if (seat < 0) return false;
            MoveTo(id, seat, spectate: true);
            return true;
        }

        // The player's old seat empties back to Open, keeping a country's details.
        private void MoveTo(int id, int seat, bool spectate)
        {
            C3LobbyPlayer player = players[id]!.Value;
            seats[player.Seat] = seats[player.Seat].WithPlayer(-1).With(C3LobbySeatKind.Open);
            Stamp(player.Seat);
            seats[seat] = seats[seat].With(spectate ? C3LobbySeatKind.Spectator : C3LobbySeatKind.Open).WithPlayer(id);
            Stamp(seat);
            players[id] = new C3LobbyPlayer(id, player.Name, player.IsHost, player.Ready, seat);
        }

        // How many seats may play: the save's countries, else the map's points.
        // Where teammates may share a point, every seat may play.
        private int PlayingCapacity => Save?.Countries.Count ??
            (Map.StartPositions is C3StartPositions.Manual or C3StartPositions.AlliesShare ? MaximumPlaying : Map.SpawnCount(MaximumPlaying));

        // Only a save's country seats play.
        // The host decides how many may join: a room
        // starts with OpenSeatsAtStart Open playing seats, seated players
        // counted, or as many as may play when fewer, the rest Closed.
        private void CloseSpareSeats()
        {
            int open = Math.Min(OpenSeatsAtStart, PlayingCapacity);
            for (int index = 0; index < MaximumPlaying; index++)
            {
                if (seats[index].Kind != C3LobbySeatKind.Open) continue;
                if (open-- <= 0 && !seats[index].HasPlayer) seats[index] = seats[index].With(C3LobbySeatKind.Closed);
            }
        }

        private bool CanPlay(int seat) => Save == null || seat < Save.Countries.Count;

        // The empty seat of a save's human country its player of this name
        // played; -1 for none.
        private int SavedSeatOf(string name)
        {
            for (int seat = 0; seat < Save!.Countries.Count; seat++)
            {
                C3SavedCountry country = Save.Countries[seat];
                if (country.Bot == null && country.Name == name && Empty(seat)) return seat;
            }

            return -1;
        }

        // A seat for a spectator: the first empty one after a save's
        // countries, else any empty one but an AI's; -1 for none.
        private int SpectatorSeat()
        {
            for (int index = 0; index < seats.Length; index++)
                if (!seats[index].HasPlayer && !CanPlay(index)) return index;
            for (int index = 0; index < seats.Length; index++)
                if (!seats[index].Occupied) return index;
            return -1;
        }

        private C3Nation? NationOf(string sid)
        {
            foreach (C3Nation nation in Nations)
                if (nation.Id == sid) return nation;
            return null;
        }

        private bool Empty(int seat) => !seats[seat].HasPlayer && seats[seat].Kind == C3LobbySeatKind.Open;

        // The first empty Open seat that plays, one nobody holds a
        // reservation for if any.
        private int FreeSeat()
        {
            int reservedSeat = -1;
            for (int index = 0; index < seats.Length; index++)
            {
                if (!Empty(index) || !CanPlay(index)) continue;
                if (!reserved.Exists(entry => entry.Seat == index)) return index;
                if (reservedSeat < 0) reservedSeat = index;
            }

            return reservedSeat;
        }

        private C3LobbyPlayer Require(int id) =>
            id is >= 0 and < MaximumPlayers && players[id] is { } player
                ? player
                : throw new ArgumentException($"Player {id} is not in the room.", nameof(id));

        // A seat that starts playing keeps its colour unless another playing
        // seat has it, as the original re-checks every existing player.
        private void TakeFreeColour(int seat)
        {
            if (Save != null || !seats[seat].Plays || !C3LobbySnapshot.ColourTaken(seats, seat, seats[seat].Color)) return;
            C3LobbySeat current = seats[seat];
            seats[seat] = current.WithDetails(current.Nation, current.Team,
                C3LobbySnapshot.NextColour(seats, seat, forward: true));
        }

        // A seat that gains a player or an AI takes the next order; one that
        // holds neither has none. The occupant keeps its order meanwhile.
        private void Stamp(int seat)
        {
            C3LobbySeat current = seats[seat];
            if (!current.Occupied) seats[seat] = current.WithOrder(0);
            else if (current.Order == 0) seats[seat] = current.WithOrder(nextOrder++);
        }

        // A player's own change, or the host's to its seat: fully ready goes too.
        private void Unready(int id, bool fully = true)
        {
            if (players[id] is { IsHost: false, Ready: true } player && (fully || !player.FullyReady))
                players[id] = new C3LobbyPlayer(id, player.Name, false, false, player.Seat);
        }

        // The host changed the room: fully ready players accept it, unless
        // the change is a new map.
        private void ClearReady(bool fully = false)
        {
            for (int id = 1; id < MaximumPlayers; id++) Unready(id, fully);
        }

        private void Raise()
        {
            NameBots();
            RefreshAssignments();
            raisedPresets = RequestPresets(rules);
            Changed?.Invoke();
        }

        // Every AI seat keeps or draws a name no other seat and no player of
        // the room has (C3BotPlayerNames).
        private void NameBots()
        {
            List<(string?, string?)> bots = new();
            List<int> named = new();
            for (int index = 0; index < seats.Length; index++)
            {
                if (seats[index].Kind != C3LobbySeatKind.Ai) continue;
                bots.Add((seats[index].NameKey, seats[index].Nation?.Id));
                named.Add(index);
            }

            List<string> humans = new();
            foreach (C3LobbyPlayer? player in players)
                if (player is { } value) humans.Add(value.Name);
            string?[] keys = C3Bot.C3BotPlayerNames.Assign(bots, humans, nameRandom);
            for (int index = 0; index < named.Count; index++)
                seats[named[index]] = seats[named[index]].WithNameKey(keys[index]);
        }

        // A player's name as the room keeps it; local play records the same,
        // so a save's humans match by it.
        public static string ClipName(string? name) => Clip(name, MaximumNameLength, C3MatchRoster.DefaultPlayerName);

        private static string Clip(string? text, int length, string fallback)
        {
            string trimmed = (text ?? string.Empty).Trim();
            if (trimmed.Length == 0) return fallback;
            return trimmed.Length <= length ? trimmed : trimmed[..length];
        }
    }
}
