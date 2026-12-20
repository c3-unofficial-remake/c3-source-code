// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace C3Runtime
{
    // What a process root is built from. A player's comes from its command
    // line; a test sets what it isolates.
    public sealed class C3ProcessOptions
    {
        // The arguments, the executable first; null takes the process's own.
        public IReadOnlyList<string>? Arguments;

        // Where settings persist; null is the user database (C3UserDatabase).
        internal IC3SettingsStorage? SettingsStorage;

        // The settings' defaults; null is the machine's.
        public C3SettingsValues? SettingsDefaults;

        // The enhancements the settings offer; null is every one.
        internal IReadOnlyList<C3Enhancement>? Enhancements;

        // A pinned display scale; null reads the display.
        public float? DisplayScale;

        // Whether the process builds its presentation services
        // (C3ProcessPresentation); null: unless it is a player without a
        // graphics device, as a dedicated server is (-nographics).
        public bool? Presents;

        // The Workshop items the installation sees; null is Steam's folders.
        public IC3Workshop? Workshop;

        // The player's Addons folder; null is the per-user data folder's.
        public string? AddonsDirectory;

        // The addon folders searched after it; null is c3.json's "addons".
        public IReadOnlyList<string>? AddonFolders;

        // Files the installation's map generation cannot read, as if a DLC
        // were missing (C3GameInstallation.UnreadableGeneratorFile).
        public Func<string, bool>? UnreadableGeneratorFile;

        // The folders it writes and lists per user; null is the user's own
        // (C3UserData.ForUser). A test hands its own temporary root.
        public C3UserData? UserData;

        // How long a rejoin waits (C3Rejoin); null is the game's own.
        internal C3Presentation.C3RejoinTimes? RejoinTimes;

        // The bot types this machine offers instead of its addons' (Idle
        // still comes last); null is the addons'.
        internal IReadOnlyList<C3World.C3BotType>? OfferedBots;

#if UNITY_EDITOR
        // The editor preferences; null is EditorUserSettings.
        public IDictionary<string, string>? EditorPreferences;
#endif

        // A player's own; inside an editor test run, the run's sandbox.
        public static C3ProcessOptions ForPlayer()
        {
#if UNITY_EDITOR
            if (C3EditorSandbox.Read() is { } sandbox) return sandbox.Options();
#endif
            return new C3ProcessOptions();
        }
    }

    // The services only a process that shows something builds: a dedicated
    // server, and a test that sets C3ProcessOptions.Presents false, go without.
    internal sealed class C3ProcessPresentation
    {
        private C3ProcessPresentation(C3DisplayScale display, C3Rendering.C3GraphicsSettings graphics,
            C3UI.C3UiScale uiScale, C3Presentation.C3HardwareCursor cursor, C3Presentation.C3StandbyServer standby,
            C3Audio.C3AudioProcessRuntime audio, C3Presentation.C3ScreenFrame? screenFrame)
        {
            Display = display;
            Graphics = graphics;
            UiScale = uiScale;
            Cursor = cursor;
            Standby = standby;
            Audio = audio;
            ScreenFrame = screenFrame;
        }

        public C3DisplayScale Display { get; }
        public C3Rendering.C3GraphicsSettings Graphics { get; }
        public C3UI.C3UiScale UiScale { get; }
        public C3Presentation.C3HardwareCursor Cursor { get; }
        public C3Presentation.C3StandbyServer Standby { get; }
        public C3Audio.C3AudioProcessRuntime Audio { get; }
        // The screen's frame; a batch-mode process, or one outside play, shows
        // no screen of its own.
        public C3Presentation.C3ScreenFrame? ScreenFrame { get; }

        internal static C3ProcessPresentation Create(C3Settings settings, C3AssetOverrides overrides, float? displayScale)
        {
            var display = new C3DisplayScale(displayScale);
            C3Presentation.C3ScreenFrame? screenFrame = Application.isPlaying && !Application.isBatchMode
                ? new C3Presentation.C3ScreenFrame() : null;
            screenFrame?.Start();
            return new C3ProcessPresentation(display, new C3Rendering.C3GraphicsSettings(settings),
                new C3UI.C3UiScale(display, settings), new C3Presentation.C3HardwareCursor(),
                new C3Presentation.C3StandbyServer(), new C3Audio.C3AudioProcessRuntime(settings, overrides), screenFrame);
        }

        // The reverse of the build order.
        public void Dispose()
        {
            ScreenFrame?.Dispose();
            Audio.Dispose();
            Standby.Dispose();
            UiScale.Dispose();
            Graphics.Dispose();
        }
    }

    // The process's services: configuration, settings, the installation and
    // the display. One per player process; a test builds its own and
    // disposes it.
    public sealed partial class C3Process : IDisposable
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly C3ProcessPresentation? presentation;

        private C3Process(C3Config config, C3GameInstallation install, C3Settings settings, C3SavedPresets presets, C3LastGame lastGame,
            C3CampaignProgress campaignProgress, C3Achievements achievements,
            C3ProcessPresentation? presentation, C3UI.C3HotkeyInput hotkeys, C3Terrain.C3Trackpad trackpad,
            C3Objects.C3SharedObjectResources objectResources, C3UI.Localization.C3UiTextCatalogs textCatalogs,
            C3Presentation.C3RejoinTimes rejoinTimes, IReadOnlyList<C3World.C3BotType>? offeredBots,
            C3Profile profile
#if UNITY_EDITOR
            , C3EditorPreferences editorPreferences
#endif
            )
        {
            Config = config;
            Install = install;
            Settings = settings;
            Presets = presets;
            LastGame = lastGame;
            CampaignProgress = campaignProgress;
            Achievements = achievements;
            this.presentation = presentation;
            Hotkeys = hotkeys;
            Trackpad = trackpad;
            ObjectResources = objectResources;
            TextCatalogs = textCatalogs;
            RejoinTimes = rejoinTimes;
            this.offeredBots = offeredBots;
            Profile = profile;
#if UNITY_EDITOR
            EditorPreferences = editorPreferences;
#endif
            IC3Online? online = null;
            ComposeOnline(ref online);
            Online = online;
        }

        // Online play composes itself here; a build without it plays on the
        // LAN and offline only.
        static partial void ComposeOnline(ref IC3Online? online);

        // Null without online play.
        internal IC3Online? Online { get; }

        // Builds the process from its options. Whatever can fail runs before
        // the first disposable service is built, so a failure leaves nothing to dispose.
        public static C3Process Create(C3ProcessOptions? options = null)
        {
            options ??= new C3ProcessOptions();
            C3CommandLine commandLine = C3CommandLine.Parse(options.Arguments ?? Environment.GetCommandLineArgs());
            C3ConfigPaths paths = C3ConfigPaths.Detect(commandLine, options.UserData);
#if UNITY_EDITOR
            var editorPreferences = new C3EditorPreferences(options.EditorPreferences);
            var config = new C3Config(commandLine, paths, editorPreferences,
                editorPreferences.Get(C3Config.GameRootPreference) ?? string.Empty);
#else
            var config = new C3Config(commandLine, paths);
            if (options.UserData == null && ServesOnItsOwn(config))
                config = new C3Config(commandLine, paths.With(C3UserData.ForServer(config.Server)));
#endif
            var install = new C3GameInstallation(config, options.Workshop ?? new C3ConfiguredWorkshop(config),
                options.UnreadableGeneratorFile, options.AddonsDirectory, options.AddonFolders);
            // The player's database, which settings and presets share; none
            // for a test's own storage, a settings file, a server or a
            // recording, which starts from the game's defaults and saves
            // nothing.
            C3UserDatabase? database = options.SettingsStorage != null ||
                !Application.isEditor && (commandLine.Has("c3-settings-file") || Records(config))
                    ? null : UserDatabase(config);
            var profile = new C3Profile(database == null ? new C3MemoryProfileStorage() : new C3SqliteProfileStorage(database));
            C3Settings settings = C3Settings.Create(config, install,
                options.SettingsStorage ?? (database == null
                    ? !Application.isEditor && commandLine.Has("c3-settings-file")
                        ? new C3FileSettingsStorage(commandLine.Required("c3-settings-file"))
                        : new C3MemorySettingsStorage()
                    : new C3SqliteSettingsStorage(database)), profile, options.SettingsDefaults, options.Enhancements);
            IReadOnlyList<C3World.C3BotType>? offeredBots =
                options.OfferedBots == null ? null : C3Bot.C3BotAddon.Offered(options.OfferedBots);
            bool presents = options.Presents ??
                (Application.isEditor || SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null);
            var process = new C3Process(config, install, settings, new C3SavedPresets(PresetStorage(database)),
                new C3LastGame(LastGameStorage(database)),
                new C3CampaignProgress(CampaignProgressStorage(database), profile),
                new C3Achievements(AchievementStorage(database), profile),
                presents ? C3ProcessPresentation.Create(settings, install.Overrides, options.DisplayScale) : null,
                new C3UI.C3HotkeyInput(settings), C3Terrain.C3Trackpad.Create(settings),
                new C3Objects.C3SharedObjectResources(), new C3UI.Localization.C3UiTextCatalogs(install, settings),
                options.RejoinTimes ?? new C3Presentation.C3RejoinTimes(), offeredBots,
                profile
#if UNITY_EDITOR
                , editorPreferences
#endif
                );
            C3Net.C3GnsLink.Configure(config);
            return process;
        }

        // The player's user database, for settings and presets. The editor reads the
        // player's and keeps every change in memory; a server never opens it:
        // a child takes its addon settings from its player's command line, a
        // dedicated or room server from its own configuration
        // (C3ServerConfig.Settings).
        private static C3UserDatabase? UserDatabase(C3Config config)
        {
            if (!Application.isEditor && Serves(config)) return null;
            C3SqliteLibrary.Initialize();
            return new C3UserDatabase(config.Dev.UserDatabase.Length != 0 ? config.Dev.UserDatabase : config.Paths.UserData.UserDatabase,
                Debug.LogError, readOnly: Application.isEditor);
        }

        // The player's presets in its database. The editor reads them once and
        // keeps its changes in memory; without a database they live in memory.
        private static IC3PresetStorage PresetStorage(C3UserDatabase? database)
        {
            if (database == null) return new C3MemoryPresetStorage();
            var stored = new C3SqlitePresetStorage(database);
            return database.ReadOnly ? C3MemoryPresetStorage.SeededFrom(stored) : stored;
        }

        // The last game in the player's database, as the presets are.
        private static IC3LastGameStorage LastGameStorage(C3UserDatabase? database)
        {
            if (database == null) return new C3MemoryLastGameStorage();
            var stored = new C3SqliteLastGameStorage(database);
            return database.ReadOnly ? C3MemoryLastGameStorage.SeededFrom(stored) : stored;
        }

        // Each profile's campaign mission progress in the player's database.
        private static IC3CampaignProgressStorage CampaignProgressStorage(C3UserDatabase? database)
        {
            if (database == null) return new C3MemoryCampaignProgressStorage();
            var stored = new C3SqliteCampaignProgressStorage(database);
            return database.ReadOnly ? C3MemoryCampaignProgressStorage.SeededFrom(stored) : stored;
        }

        // Each profile's achievements in the player's database.
        private static IC3AchievementStorage AchievementStorage(C3UserDatabase? database)
        {
            if (database == null) return new C3MemoryAchievementStorage();
            var stored = new C3SqliteAchievementStorage(database);
            return database.ReadOnly ? C3MemoryAchievementStorage.SeededFrom(stored) : stored;
        }

        // A recording (-c3-record, from any source): it keeps no user data.
        // A rejected configuration records nothing: the host reports it.
        private static bool Records(C3Config config)
        {
            try
            {
                return config.Dev.Record.Length > 0;
            }
            catch (C3CommandLineException)
            {
                return false;
            }
        }

        private static bool Serves(C3Config config)
        {
            if (!Application.isBatchMode) return false;
            try
            {
                return C3HeadlessHostOptions.RoleOf(config.Dev, config.Match, config.Server) != C3ServerRole.None;
            }
            catch (C3CommandLineException)
            {
                return false;
            }
        }

        // A dedicated or room server keeps its data in its own folders; a
        // child server is its player's and uses the player's. A rejected
        // configuration keeps the user's folders: the host reports it.
        private static bool ServesOnItsOwn(C3Config config)
        {
            if (!Application.isBatchMode) return false;
            try
            {
                return !config.Dev.ChildServer &&
                       C3HeadlessHostOptions.RoleOf(config.Dev, config.Match, config.Server) != C3ServerRole.None;
            }
            catch (C3CommandLineException)
            {
                return false;
            }
        }

        public C3Config Config { get; }
        public C3Settings Settings { get; }
        // The player's saved presets for the map and the match's rules.
        public C3SavedPresets Presets { get; }
        // The last game's settings, which From last game gives back.
        public C3LastGame LastGame { get; }
        // Per-profile campaign mission completion and highest difficulty.
        public C3CampaignProgress CampaignProgress { get; }
        // The current profile's achievements.
        public C3Achievements Achievements { get; }
        public C3GameInstallation Install { get; }
        // Whether it built its presentation services (C3ProcessOptions.Presents);
        // reading one of them in a process without fails.
        public bool Presents => presentation != null;

        private C3ProcessPresentation Presentation => presentation ??
            throw new InvalidOperationException("This process presents nothing (C3ProcessOptions.Presents).");

        public C3DisplayScale Display => Presentation.Display;
        public C3Rendering.C3GraphicsSettings Graphics => Presentation.Graphics;
        public C3UI.C3UiScale UiScale => Presentation.UiScale;
        public C3Presentation.C3ScreenFrame? ScreenFrame => presentation?.ScreenFrame;
        public C3UI.C3HotkeyInput Hotkeys { get; }

        // The one trackpad's force clicks, and whether its gestures are on.
        public C3Terrain.C3Trackpad Trackpad { get; }

        // The one hardware cursor and which cursor set shows on it.
        internal C3Presentation.C3HardwareCursor Cursor => Presentation.Cursor;

        // The virtual input a measurement or test drives, while one does (C3InputFlowDriver).
        internal C3Presentation.C3InputFlowDriver? InputFlow { get; set; }

        // The child server booted while the menu shows (C3StandbyServer).
        internal C3Presentation.C3StandbyServer Standby => Presentation.Standby;

        // A test's own bot types (C3ProcessOptions.OfferedBots); null: the addons'.
        private IReadOnlyList<C3World.C3BotType>? offeredBots;
        // The addon registry and turned-on addons the types were read with, and what they offer.
        private (C3AddonRegistry Registry, string Addons, IReadOnlyList<C3World.C3BotType> Types)? readBots;

        // The bot types this machine's servers offer (C3BotAddon.Offered),
        // read once per addon registry and turned-on addons.
        public IReadOnlyList<C3World.C3BotType> OfferedBots
        {
            get
            {
                if (offeredBots != null) return offeredBots;
                C3AddonRegistry registry = Install.KnownAddons;
                C3SettingsValues settings = Settings.Current;
                if (readBots is { } read && read.Registry == registry && read.Addons == settings.Addons) return read.Types;
                IReadOnlyList<C3World.C3BotType> types = C3Bot.C3BotAddon.Offered(registry, settings);
                readBots = (registry, settings.Addons, types);
                return types;
            }
        }

        // A test offers its own bot types from now on; null: the addons' again.
        internal void OfferBots(IReadOnlyList<C3World.C3BotType>? types) =>
            offeredBots = types == null ? null : C3Bot.C3BotAddon.Offered(types);

        // Lease-counted audio for the menus and matches.
        internal C3Audio.C3AudioProcessRuntime Audio => Presentation.Audio;

        // The object meshes, textures and materials previews, warm-ups and
        // matches share.
        internal C3Objects.C3SharedObjectResources ObjectResources { get; }

        // The debug window (F3), from the player's start or a Director's
        // request; none in batch mode.
        internal C3Presentation.C3DebugOverlay? DebugWindow { get; set; }
        internal C3Presentation.C3DebugOverlay? BotDebugWindow { get; set; }

        private (C3AddonRegistry Registry, string Enabled, string Order, string Versions, C3AddonSet Set)? activeContent;

        // The enabled common and legacy gameplay addons in load order, for
        // menus, player colours and interface assets.
        internal C3AddonSet ActiveAddons => InterfaceAddons(Install.KnownAddons);

        internal C3AddonSet LoadActiveAddons() => InterfaceAddons(Install.Addons);

        private C3AddonSet InterfaceAddons(C3AddonRegistry registry)
        {
            C3SettingsValues settings = Settings.Current;
            if (activeContent is { } cached && cached.Registry == registry && cached.Enabled == settings.Addons &&
                cached.Order == settings.AddonOrder && cached.Versions == settings.AddonVersions)
                return cached.Set;
            C3AddonSet addons;
            try
            {
                C3World.C3MatchRules rules = C3World.C3MatchRules.Default.WithAddons(
                    C3World.C3MatchRules.Fitting(C3World.C3MatchRules.EnabledAddons(registry, settings), registry));
                addons = C3World.C3MatchAddons.Set(registry, rules);
            }
            catch (System.IO.InvalidDataException)
            {
                addons = C3AddonSet.Empty;
            }
            activeContent = (registry, settings.Addons, settings.AddonOrder, settings.AddonVersions, addons);
            return addons;
        }

        private string? interfaceGameRoot;

        // The interface settings (player colours, alarm interval), read from
        // the game root and enabled content addons on first use: the menus
        // need them before any match has catalogs.
        internal C3World.C3InterfaceData Interface
        {
            get
            {
                string root = interfaceGameRoot ??= Install.ResolveGameRoot();
                C3AddonSet content = ActiveAddons;
                return C3World.C3InterfaceData.Ready(root, content) ??
                    (content.Count != 0 ? C3World.C3InterfaceData.Ready(root) : null) ?? C3World.C3InterfaceData.Empty;
            }
        }

        // The install's interface text by locale, which the sessions' texts share.
        public C3UI.Localization.C3UiTextCatalogs TextCatalogs { get; }

        // Coordinator sign-in thumbnails the multiplayer menu decoded, by
        // URL; null: unusable. They go with the process.
        internal Dictionary<string, Texture2D?> SignInThumbnails { get; } = new();

        internal C3Presentation.C3RejoinTimes RejoinTimes { get; }

        // The player's profile: nickname, guest keys, account sessions and the remembered match.
        public C3Profile Profile { get; }

        public C3UserData UserData => Config.Paths.UserData;
#if UNITY_EDITOR
        public C3EditorPreferences EditorPreferences { get; }
#endif

        // Cancelled when the process ends.
        public CancellationToken Lifetime => lifetime.Token;

        public void Dispose()
        {
            if (lifetime.IsCancellationRequested) return;
            lifetime.Cancel();
            foreach (Texture2D? thumbnail in SignInThumbnails.Values) C3GeneratedObject.Destroy(thumbnail);
            SignInThumbnails.Clear();
            // The reverse of Create's build order.
            ObjectResources.Release();
            Trackpad.Dispose();
            presentation?.Dispose();
        }
    }
}
