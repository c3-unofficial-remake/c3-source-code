// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using UnityEngine;

namespace C3Runtime
{
    /// <summary>Local preferences. A modal edits a value copy and commits it on Save.</summary>
    public sealed class C3Settings
    {
        internal const string PreferenceKey = C3SettingsKeys.Settings;
        private readonly C3Config config;
        private readonly C3GameInstallation install;
        private readonly C3SettingsValues? defaults;
        private C3SettingsValues? current;
        private bool assetsInitialized;
        private C3SettingsValues? audioPreview;
        private IC3SettingsStorage storage;
        // Keeps the nickname the settings edit (PlayerName).
        private readonly C3Profile profile;
        public bool StartupFailed { get; private set; }
        public C3CommandLineException? StartupError { get; private set; }

        // defaults replaces the machine's (tests pin them).
        private C3Settings(C3Config config, C3GameInstallation install, IC3SettingsStorage storage,
            C3Profile profile, C3SettingsValues? defaults, IReadOnlyList<C3Enhancement> enhancements)
        {
            Enhancements = enhancements;
            this.profile = profile;
            this.config = config;
            this.install = install;
            this.storage = storage;
            this.defaults = defaults;
            gpu = defaults != null || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null
                ? C3Gpu.None : C3Gpu.Current;
        }

        internal static C3Settings Create(C3Config config, C3GameInstallation install, IC3SettingsStorage storage,
            C3Profile profile, C3SettingsValues? defaults = null, IReadOnlyList<C3Enhancement>? enhancements = null)
        {
            if (defaults is { IsValid: false }) throw new ArgumentException("Invalid default settings.", nameof(defaults));
            var settings = new C3Settings(config, install, storage, profile, defaults, enhancements ?? C3Enhancements.All);
            install.AddonVersions = settings.HeldAddonVersions;
            install.Settings = () => settings.Current;
            return settings;
        }

        // The enhancements the Graphics settings offer (C3Enhancements.All;
        // tests declare their own).
        public IReadOnlyList<C3Enhancement> Enhancements { get; }

        public C3SettingsValues Defaults => defaults ?? C3SettingsValues.DefaultsFor(gpu,
            gpu.Api == UnityEngine.Rendering.GraphicsDeviceType.Null ? null : WindowDisplay());

        // The machine's GPU, read once on the main thread when the settings
        // are made: they also load on worker threads, as when a server reads
        // the presets to generate a world, and the engine's graphics queries
        // crash off the main thread. A process without a graphics device,
        // a server's, has no GPU or display to ask about.
        private readonly C3Gpu gpu;
        private readonly int mainThread = Environment.CurrentManagedThreadId;

        // Where the window's display is read; tests count the reads.
        internal Func<DisplayInfo?> ReadDisplay = C3SettingsValues.MachineDisplay;
        private (FullScreenMode, int, int)? displayReadFor;
        private DisplayInfo? windowDisplay;

        // Reading the display asks the OS for its DPI, and an X11 desktop
        // that cannot tell logs a line each time: it is read again only when
        // the window changes mode or size. Off the main thread the window
        // cannot be asked, and the last read stands.
        internal DisplayInfo? WindowDisplay()
        {
            if (Environment.CurrentManagedThreadId != mainThread) return windowDisplay;
            var window = (Screen.fullScreenMode, Screen.width, Screen.height);
            if (window == displayReadFor) return windowDisplay;
            displayReadFor = window;
            return windowDisplay = ReadDisplay();
        }

        internal IC3SettingsStorage Storage => storage;

        internal IDisposable OverrideStorage(IC3SettingsStorage replacement) => new StorageOverride(this, replacement);

        private sealed class StorageOverride : IDisposable
        {
            private readonly C3Settings settings;
            private readonly IC3SettingsStorage previousStorage;
            private readonly C3SettingsValues? previousCurrent;
            private readonly C3SettingsValues? previousPreview;
            private readonly bool previousAssetsInitialized;
            private bool disposed;

            public StorageOverride(C3Settings settings, IC3SettingsStorage replacement)
            {
                if (replacement == null) throw new ArgumentNullException(nameof(replacement));
                this.settings = settings;
                previousStorage = settings.storage;
                previousCurrent = settings.current;
                previousPreview = settings.audioPreview;
                previousAssetsInitialized = settings.assetsInitialized;
                settings.storage = replacement;
                settings.current = null;
                settings.audioPreview = null;
                settings.assetsInitialized = false;
            }

            public void Dispose()
            {
                if (disposed) return;
                settings.storage = previousStorage;
                settings.current = previousCurrent;
                settings.audioPreview = previousPreview;
                settings.assetsInitialized = previousAssetsInitialized;
                disposed = true;
            }
        }

        public C3SettingsValues Current => current ??= Load();

        // Whether this process plays a match whose Helpers rule is off, as a
        // player rather than a spectator; the UI host follows it, so a
        // player who turns spectator gets the helpers back. The saved
        // settings stay as they are.
        public bool HelpersOff
        {
            get => helpersOff;
            internal set
            {
                if (helpersOff == value) return;
                helpersOff = value;
                HelpersChanged?.Invoke();
            }
        }
        private bool helpersOff;

        // HelpersOff changed; Changed stays for the saved settings, whose
        // listeners rebuild graphics.
        public event Action? HelpersChanged;

        // The settings the game follows: Current, with the helpers forced off
        // while HelpersOff holds.
        public C3SettingsValues Effective => HelpersOff ? Current.WithoutHelpers() : Current;

        internal void Reload() => current = null;

        // The chosen addon versions of the settings held, without loading them.
        internal string? HeldAddonVersions() => current?.AddonVersions;

        internal void RefreshWindowSize()
        {
            if (Application.isEditor || Screen.fullScreenMode != FullScreenMode.Windowed ||
                Current.Fullscreen || splashWindow) return;
            var values = Current;
            values.WindowWidth = Math.Max(640, Screen.width);
            values.WindowHeight = Math.Max(480, Screen.height);
            current = values;
        }
        public C3SettingsValues EffectiveAudio => audioPreview ?? Current;
        public event Action? Changed;
        public event Action? AudioChanged;

        // Scopes share the settings cache, so nested scopes must unwind in reverse order.
        internal IDisposable OverrideInMemory(C3SettingsValues values, bool notifyChanges = false)
        {
            if (!values.IsValid) throw new ArgumentException("Settings contain an invalid value.", nameof(values));
            return new MemoryOverride(this, values, notifyChanges);
        }

        private sealed class MemoryOverride : IDisposable
        {
            private readonly C3Settings settings;
            private readonly C3SettingsValues? previous;
            private bool disposed;
            private readonly bool notifyChanges;

            public MemoryOverride(C3Settings settings, C3SettingsValues values, bool notifyChanges)
            {
                this.settings = settings;
                previous = settings.current;
                this.notifyChanges = notifyChanges;
                settings.current = values;
                if (notifyChanges) settings.Changed?.Invoke();
            }

            public void Dispose()
            {
                if (disposed) return;
                settings.current = previous;
                disposed = true;
                if (notifyChanges) settings.Changed?.Invoke();
            }
        }

        // A player's start, before its first scene: the command line is
        // checked, then the saved settings apply.
        internal void Initialize() =>
            C3Background.Run("settings initialization", () => InitializeAsync(), CancellationToken.None);

        private async Task InitializeAsync()
        {
            StartupFailed = false;
            StartupError = null;
            if (!Application.isEditor)
            {
                if (config.CommandLine.Has(C3Config.HelpArgument))
                {
                    // Stops startup like a failure would, but exits with 0.
                    StartupFailed = true;
                    string help = config.Help();
                    Console.Out.Write(help);
                    Console.Out.Flush();
                    if (!Application.isBatchMode)
                    {
                        Debug.Log(help);
                        // GUI players can ignore a quit requested before their first frame.
                        await Awaitable.NextFrameAsync();
                    }
                    Application.Quit(0);
                    return;
                }

                try
                {
                    foreach (string variable in C3Config.UnknownVariables(config.Sources.Environment.Keys))
                        Debug.LogWarning($"C3 config: the environment variable {variable} names no setting; it is ignored.");
                    IReadOnlyList<string> unknown = C3Config.UnknownArguments(config.CommandLine);
                    foreach (string argument in unknown)
                        Debug.LogError($"C3 config: the argument {argument} names no setting; it is ignored.");
                    // A server would start as something else: it refuses.
                    if (unknown.Count != 0 && Application.isBatchMode)
                        throw new C3CommandLineException(unknown[0], $"{string.Join(", ", unknown)} names no setting; see -c3-help.");
                    _ = config.Server;
                    _ = config.Match;
                    _ = config.Dev;
                }
                catch (C3CommandLineException exception)
                {
                    StartupFailed = true;
                    StartupError = exception;
                    Debug.LogError($"C3 config: {exception.Message}");
                    C3ServerFailure.Report($"The server rejected its command line: {exception.Message}");
                    if (Application.isBatchMode) Application.Quit(2);
                    return;
                }
            }

            current = Load();
            audioPreview = null;
            if (!Application.isEditor)
            {
                try
                {
                    current = ApplyDisplayCommandLine(Current, config.CommandLine);
                }
                catch (C3CommandLineException exception)
                {
                    StartupFailed = true;
                    StartupError = exception;
                    Debug.LogError($"C3 display settings: {exception.Message}");
                    C3ServerFailure.Report($"The server rejected its display settings: {exception.Message}");
                    if (Application.isBatchMode) Application.Quit(2);
                    return;
                }
            }
            // A recording draws offscreen in batch mode, with the settings' look.
            if (Application.isBatchMode && config.Dev.Record.Length == 0) return;
            InitializeAssets();
            ApplyRuntime(Current, applyDisplay: false);
            // A recording keeps the player's window state as it was.
            if (Application.isEditor || Application.isBatchMode || config.Dev.Record.Length > 0) return;
            Application.quitting -= SaveWindowState;
            Application.quitting += SaveWindowState;
        }

        private WindowState? openedWindow;

        // The earliest hook: Unity has already opened the window from its own
        // Screenmanager keys, which hold the state saved on quit.
        internal void RecordOpenedWindow()
        {
            openedWindow = Application.isBatchMode || Application.isEditor ? null : CurrentWindow();
            if (openedWindow is not { } opened) return;
            Guarded(C3WindowFrame.Activate);
            if (!config.CommandLine.Has(SplashWindowArgument)) return;
            // The launcher sized it to the splash; Unity opened it on the saved
            // display, where the saved window was, which is where it goes back to.
            splashStart = splashWindow = true;
            Debug.Log($"C3 window: opened {opened.Size.x}x{opened.Size.y} at {opened.Position} on {opened.Display}");
            Vector2Int size = opened.Size;
            if (Application.platform == RuntimePlatform.OSXPlayer)
            {
                // macOS keeps its titled frame (changing styleMask breaks
                // fullscreen mouse input) and centres the window at the
                // splash's size in one change.
                float scale = new C3DisplayScale().Current;
                var splash = new Vector2Int(Mathf.RoundToInt(SplashWidth * scale), Mathf.RoundToInt(SplashHeight * scale));
                splashFrameRemoved = C3WindowFrame.CenterSplash(splash, out macCorner);
                if (splashFrameRemoved) return;
                Screen.SetResolution(splash.x, splash.y, FullScreenMode.Windowed);
                size = splash;
            }
            else
            {
                splashFrameRemoved = true;
            }
            DisplayInfo display = Screen.mainWindowDisplayInfo;
            var centre = new Vector2Int(Math.Max(0, (display.width - size.x) / 2), Math.Max(0, (display.height - size.y) / 2));
            Debug.Log($"C3 window: splash {size.x}x{size.y} to {centre}");
            Screen.MoveMainWindowTo(display, centre);
        }

        private const string SplashWindowArgument = "-c3-splash-window";
        // The original's helloscreen.bmp, which C3StartupSplash shows.
        private const int SplashWidth = 480, SplashHeight = 280;
        private bool splashStart, splashWindow, splashFrameRemoved;
        // Where the macOS window's top-left opened, in the screen's points.
        private Vector2 macCorner;

        // The splash closed, or never showed: the window takes the saved mode,
        // with its frame, size and place for a windowed one. A frame that does
        // not come back still leaves the saved mode applied.
        internal void EndSplashWindow() =>
            C3Background.Run("splash window end", () => EndSplashWindowAsync(), CancellationToken.None);

        private async Task EndSplashWindowAsync()
        {
            if (!splashWindow || openedWindow is not { } opened || Application.exitCancellationToken.IsCancellationRequested) return;
            splashWindow = false;
            C3SettingsValues values = Current;
            DisplayInfo display = Screen.mainWindowDisplayInfo;
            var saved = new WindowState(values.ScreenMode, values.Fullscreen && C3SettingsValues.FullscreenAtDisplaySize(Application.platform)
                ? new Vector2Int(display.width, display.height) : values.RequestedResolution, opened.Position, opened.Display);
            WindowState target = RepairOpenedWindow(saved, saved, display,
                Screen.resolutions.Select(resolution => new Vector2Int(resolution.width, resolution.height)).ToList()) ?? saved;
            Debug.Log($"C3 window: after the splash {target.Mode} {target.Size.x}x{target.Size.y}" +
                (values.Fullscreen ? "" : $" at {target.Position}"));
            // In memory only, as the opened-window repair does.
            current = CaptureDisplay(values, target.Mode, target.Size);
            if (values.Fullscreen)
            {
                // Windows fullscreen is frameless anyway; a frame first would
                // flash. macOS never removed its frame.
                if (splashFrameRemoved &&
                    Application.platform is not (RuntimePlatform.WindowsPlayer or RuntimePlatform.OSXPlayer) &&
                    !RestoreFrame())
                    Debug.LogError("C3 window: the frame could not be restored after the splash.");
                Screen.SetResolution(target.Size.x, target.Size.y, target.Mode);
                return;
            }
            // Frame, size and place in one change; Unity's resize and move
            // are two, the window visibly growing in place and then jumping.
            if (splashFrameRemoved && Guarded(() => C3WindowFrame.Place(target.Position, target.Size, macCorner))) return;
            if (splashFrameRemoved && Application.platform != RuntimePlatform.OSXPlayer && !RestoreFrame())
                Debug.LogError("C3 window: the frame could not be restored after the splash.");
            Screen.SetResolution(target.Size.x, target.Size.y, target.Mode);
            await Screen.MoveMainWindowTo(display, target.Position);
            // Windows dropped the frame again with the resize.
            if (splashFrameRemoved) RestoreFrame();
        }

        private static bool RestoreFrame() => Guarded(C3WindowFrame.Restore);

        private static bool Guarded(Func<bool> change)
        {
            try
            {
                return change();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                return false;
            }
        }

        private static WindowState CurrentWindow() => new(Screen.fullScreenMode,
            new Vector2Int(Screen.width, Screen.height), Screen.mainWindowPosition, Screen.mainWindowDisplayInfo.name);

        // C3 owns the display state, but once the window exists the player's
        // own changes win. This only repairs a window Unity opened outside
        // its monitor (unplugged, smaller, or without the saved resolution).
        internal void ApplyInitialDisplay() =>
            C3Background.Run("initial display", () => ApplyInitialDisplayAsync(), CancellationToken.None);

        private async Task ApplyInitialDisplayAsync()
        {
            if (Application.isBatchMode || Application.isEditor || StartupFailed) return;
            var cancellation = Application.exitCancellationToken;
            var minimized = new C3WindowFrame.Minimized();
            bool? wasMinimized = null;
            Application.focusChanged += LogFocus;
            try
            {
                // A fullscreen request during startup can lose its size when the window opens.
                await Awaitable.NextFrameAsync(cancellation);
                await Awaitable.NextFrameAsync(cancellation);
                // Command-line overrides win: Unity already opened the window with them.
                if (!HasDisplayCommandLine(config.CommandLine) && !splashStart && openedWindow is { } opened)
                {
                    WindowState window = CurrentWindow();
                    WindowState? repair = RepairOpenedWindow(opened, window, Screen.mainWindowDisplayInfo,
                        Screen.resolutions.Select(resolution => new Vector2Int(resolution.width, resolution.height))
                            .ToList());
                    WindowState target = repair ?? window;
                    current = CaptureDisplay(Current, target.Mode, target.Size);
                    // Unity can reopen a borderless window from its own saved state.
                    bool switchToNativeFullscreen = Application.platform == RuntimePlatform.OSXPlayer &&
                        target.Mode == FullScreenMode.FullScreenWindow;
                    if (repair != null || switchToNativeFullscreen)
                    {
                        if (target.Position != window.Position)
                            await Screen.MoveMainWindowTo(Screen.mainWindowDisplayInfo, target.Position);
                        ApplyDisplay(Current);
                    }
                }
                observedMode = Screen.fullScreenMode;
                var macPresentation = new C3WindowFrame.MacFullscreenPresentation();
                while (true)
                {
                    await Awaitable.NextFrameAsync(cancellation);
                    RuntimePlatform platform = Application.platform;
                    FullScreenMode mode = Screen.fullScreenMode;
                    if (platform == RuntimePlatform.OSXPlayer)
                        macPresentation.Update(mode);
                    bool? isMinimized = minimized.Read(Time.realtimeSinceStartupAsDouble);
                    if (isMinimized != wasMinimized && isMinimized is { } now && wasMinimized != null)
                        Debug.Log($"C3 window: {(now ? "minimized" : "restored")} {C3LogClock.Now}");
                    if (isMinimized != null) wasMinimized = isMinimized;
                    // The splash window is not the player's saved window mode.
                    if (splashWindow) continue;
                    FollowWindowMode(mode, platform);
                    FitFullscreenToDisplay();
                    if (splashStart && platform == RuntimePlatform.WindowsPlayer &&
                        mode == FullScreenMode.Windowed && !Current.Fullscreen)
                        RestoreFrame();
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally
            {
                Application.focusChanged -= LogFocus;
            }
        }

        // Each OS focus change, even several queued behind a frozen frame.
        private static void LogFocus(bool focused) =>
            Debug.Log($"C3 window: focus {(focused ? "gained" : "lost")} {C3LogClock.Now}");

        private Vector2Int? fullscreenFitRequest;
        private (FullScreenMode, int, int, Vector2Int)? loggedWindow;

        // Fullscreen C3 didn't size itself (an OS switch, a window Unity
        // reopened at a saved size) gets the display's size where the platform needs it.
        // One request per mismatch, so a compositor that refuses isn't spammed.
        internal void FitFullscreenToDisplay()
        {
            FullScreenMode mode = Screen.fullScreenMode;
            Vector2Int display = DisplaySize(WindowDisplay());
            var window = (mode, Screen.width, Screen.height, display);
            if (window != loggedWindow)
            {
                // On change only: what Unity holds versus the display, for Player.log reports.
                loggedWindow = window;
                Debug.Log($"C3 window: {mode} {Screen.width}x{Screen.height}, display {display.x}x{display.y} {C3LogClock.Now}");
            }
            if (mode == FullScreenMode.Windowed || !C3SettingsValues.FullscreenAtDisplaySize(Application.platform) ||
                (Screen.width, Screen.height) == (display.x, display.y))
            {
                fullscreenFitRequest = null;
                return;
            }
            if (fullscreenFitRequest == display) return;
            fullscreenFitRequest = display;
            Screen.SetResolution(display.x, display.y, mode);
        }

        private static Vector2Int DisplaySize(DisplayInfo? window)
        {
            if (window is { } display && display.width > 0 && display.height > 0) return new Vector2Int(display.width, display.height);
            Resolution current = Screen.currentResolution;
            return new Vector2Int(current.width, current.height);
        }

        private FullScreenMode? observedMode;

        // The OS can switch the window itself (the macOS green button,
        // Ctrl+Cmd+F, leaving the Space); the setting follows it.
        // Only a new mode counts, so a switch C3 requested and the OS hasn't
        // finished yet doesn't read as the player undoing it.
        internal void FollowWindowMode(FullScreenMode mode, RuntimePlatform platform)
        {
            if (mode == observedMode) return;
            observedMode = mode;
            C3SettingsValues values = C3SettingsValues.WithScreenMode(Current, mode, platform);
            if ((values.Fullscreen, values.FullscreenType) == (Current.Fullscreen, Current.FullscreenType)) return;
            current = values;
            if (!HasDisplayCommandLine(config.CommandLine))
            {
                C3SettingsValues saved = Load();
                (saved.Fullscreen, saved.FullscreenType) = (values.Fullscreen, values.FullscreenType);
                WriteSerialized(saved);
            }
            Changed?.Invoke();
        }

        // The fullscreen hotkey: windowed, or fullscreen of the chosen type.
        public void ToggleFullscreen()
        {
            RefreshWindowSize();
            C3SettingsValues values = Current;
            values.Fullscreen = !values.Fullscreen;
            Save(values);
        }

        internal readonly struct WindowState : IEquatable<WindowState>
        {
            public readonly FullScreenMode Mode;
            public readonly Vector2Int Size;
            public readonly Vector2Int Position;
            public readonly string Display;

            public WindowState(FullScreenMode mode, Vector2Int size, Vector2Int position, string display) =>
                (Mode, Size, Position, Display) = (mode, size, position, display);

            public bool Equals(WindowState other) => Mode == other.Mode && Size == other.Size &&
                Position == other.Position && Display == other.Display;
            public override bool Equals(object? obj) => obj is WindowState other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(Mode, Size, Position, Display);
        }

        // The window to change to, or null to leave it alone: always null once
        // the player moved, resized or switched it, and for a window that fits.
        internal static WindowState? RepairOpenedWindow(WindowState opened, WindowState window, DisplayInfo display,
            IReadOnlyCollection<Vector2Int> exclusiveResolutions)
        {
            if (!window.Equals(opened)) return null;
            Vector2Int size = window.Size, position = window.Position;
            Vector2Int area = display.workArea.size;
            if (window.Mode == FullScreenMode.Windowed && area.x >= 640 && area.y >= 480)
            {
                size = Vector2Int.Min(size, area);
                position = new Vector2Int(Math.Clamp(position.x, 0, Math.Max(0, display.width - size.x)),
                    Math.Clamp(position.y, 0, Math.Max(0, display.height - size.y)));
            }
            else if (window.Mode == FullScreenMode.ExclusiveFullScreen && exclusiveResolutions.Count != 0 &&
                     !exclusiveResolutions.Contains(size))
            {
                size = new Vector2Int(display.width, display.height);
            }
            var repaired = new WindowState(window.Mode, size, position, window.Display);
            return repaired.Equals(window) ? null : repaired;
        }

        internal static C3SettingsValues CaptureDisplay(C3SettingsValues values, FullScreenMode mode, Vector2Int size)
        {
            values = C3SettingsValues.WithScreenMode(values, mode, Application.platform);
            values.RequestedResolution = Vector2Int.Max(size, new Vector2Int(640, 480));
            return values;
        }

        // Settings save on Apply; resizes and OS switches save here, so Unity's
        // keys and C3's state agree on the next launch. Unity keeps the
        // window's position and monitor in its own keys.
        private void SaveWindowState()
        {
            // A start from -c3-settings-file leaves the saved state alone.
            if (storage is C3FileSettingsStorage) return;
            try
            {
                C3SettingsValues saved = Load();
                if (HasDisplayCommandLine(config.CommandLine) || splashWindow)
                {
                    // Unity stores the overridden window in its own keys, which
                    // it reads before any of C3's code runs; point them back at
                    // the saved state so the next launch opens there.
                    PlayerPrefs.SetInt("Screenmanager Fullscreen mode", (int)saved.ScreenMode);
                    PlayerPrefs.SetInt("Screenmanager Resolution Width", saved.RequestedResolution.x);
                    PlayerPrefs.SetInt("Screenmanager Resolution Height", saved.RequestedResolution.y);
                    PlayerPrefs.SetInt("Screenmanager Resolution Window Width", saved.WindowWidth);
                    PlayerPrefs.SetInt("Screenmanager Resolution Window Height", saved.WindowHeight);
                    PlayerPrefs.Save();
                    return;
                }
                saved = CaptureDisplay(saved, Screen.fullScreenMode, new Vector2Int(Screen.width, Screen.height));
                WriteSerialized(saved);
            }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        internal static C3SettingsValues ApplyDisplayCommandLine(
            C3SettingsValues values,
            C3CommandLine commandLine)
        {
            foreach (string key in new[]
                     { "-screen-fullscreen", "-screen-width", "-screen-height", "-window-mode" })
            {
                if (commandLine.Has(key)) commandLine.Required(key);
            }

            if (Application.platform == RuntimePlatform.OSXPlayer)
                values.FullscreenType = C3FullscreenType.Native;
            if (commandLine.Has("-window-mode"))
            {
                values.Fullscreen = true;
                values.FullscreenType = commandLine.Required("-window-mode").ToLowerInvariant() switch
                {
                    "exclusive" => C3FullscreenType.Exclusive,
                    "borderless" => C3FullscreenType.Borderless,
                    _ => throw new C3CommandLineException(
                        "-window-mode", "-window-mode must be exclusive or borderless.")
                };
            }
            // The launcher's splash window is not the player's choice.
            if (commandLine.Has(SplashWindowArgument)) return values;
            if (commandLine.Has("-screen-fullscreen"))
                values.Fullscreen = commandLine.Int("-screen-fullscreen", 0, 0, 1) == 1;

            Vector2Int resolution = values.RequestedResolution;
            values.RequestedResolution = new Vector2Int(
                commandLine.Int("-screen-width", resolution.x, 640, int.MaxValue),
                commandLine.Int("-screen-height", resolution.y, 480, int.MaxValue));
            return values;
        }

        public void PreviewAudio(C3SettingsValues values)
        {
            if (!values.IsValid) throw new ArgumentException("Settings contain an invalid value.", nameof(values));
            audioPreview = values;
            ApplyAudio(values);
            AudioChanged?.Invoke();
        }

        public void RestoreAudio()
        {
            if (audioPreview == null) return;
            audioPreview = null;
            ApplyAudio(Current);
            AudioChanged?.Invoke();
        }

        public void Save(C3SettingsValues values)
        {
            if (!values.IsValid) throw new ArgumentException("Settings contain an invalid value.", nameof(values));
            C3HotkeyBindings.Decode(values.Hotkeys);
            InitializeAssets();
            var previousRoots = install.Overrides.Roots;
            C3SettingsValues previous = Current;
            bool displayChanged = values.ScreenMode != previous.ScreenMode ||
                values.RequestedResolution != previous.RequestedResolution;
            bool displayPreferencesChanged = values.Fullscreen != previous.Fullscreen ||
                values.FullscreenType != previous.FullscreenType ||
                values.ResolutionWidth != previous.ResolutionWidth ||
                values.ResolutionHeight != previous.ResolutionHeight ||
                values.WindowWidth != previous.WindowWidth ||
                values.WindowHeight != previous.WindowHeight;
            C3SettingsValues persisted = WithoutRuns(values);
            savedDuringRun |= runs.Count > 0;
            if (!displayPreferencesChanged && !Application.isEditor &&
                HasDisplayCommandLine(config.CommandLine))
            {
                // Identity and interface saves must not persist a temporary display override.
                C3SettingsValues saved = Load();
                persisted.Fullscreen = saved.Fullscreen;
                persisted.FullscreenType = saved.FullscreenType;
                persisted.ResolutionWidth = saved.ResolutionWidth;
                persisted.ResolutionHeight = saved.ResolutionHeight;
                persisted.WindowWidth = saved.WindowWidth;
                persisted.WindowHeight = saved.WindowHeight;
            }
            current = values;
            audioPreview = null;
            try
            {
                install.Overrides.SetRoots(C3WorkshopAssets.GetRoots(values, install));
                ApplyRuntime(values, displayChanged);
                Changed?.Invoke();
                AudioChanged?.Invoke();
                profile.Nickname = persisted.PlayerName ?? string.Empty;
                WriteSerialized(persisted);
            }
            catch
            {
                current = previous;
                audioPreview = null;
                try
                {
                    install.Overrides.SetRoots(previousRoots);
                    ApplyRuntime(previous, displayChanged);
                    Changed?.Invoke();
                    AudioChanged?.Invoke();
                }
                catch (Exception restoreError) { Debug.LogException(restoreError); }
                throw;
            }
        }

        public void InitializeAssets()
        {
            if (assetsInitialized) return;
            assetsInitialized = true;
            try { install.Overrides.SetRoots(C3WorkshopAssets.GetRoots(Current, install)); }
            catch
            {
                assetsInitialized = false;
                throw;
            }
        }

        public C3SettingsValues Load() => Load(Application.platform);

        internal C3SettingsValues Load(RuntimePlatform platform)
        {
            string? json = LoadSerialized();
            if (json == null) return Configured(WithNickname(Defaults));
            C3SettingsValues values = WithNickname(Decode(json, Defaults, Enhancements));
            // A settings file may name a preset, which no saved settings hold.
            if (storage is C3FileSettingsStorage file && file.Original() is { } original)
            {
                try
                {
                    values = WithFile(values, original);
                }
                catch (ArgumentException exception)
                {
                    Debug.LogError("C3 settings: " + exception.Message);
                }
            }
            values = Configured(values);
            C3FullscreenType[] types = C3SettingsValues.FullscreenTypes(platform);
            if (!types.Contains(values.FullscreenType)) values.FullscreenType = types[0];
            if (!C3GraphicsBackends.Supported(platform).Contains(values.GraphicsBackend))
                values.GraphicsBackend = C3GraphicsBackend.Automatic;
            C3WorkshopAssets.ResetMissing(ref values, Defaults, install);
            return values;
        }

        // c3.json's settings over the saved ones, field by field: how a
        // headless server, which has no settings screen, is set up. A name or value that does not fit is left
        // out, loudly.
        private C3SettingsValues Configured(C3SettingsValues values)
        {
            Dictionary<string, string> configured;
            try
            {
                configured = config.Server.Settings;
            }
            catch (C3CommandLineException)
            {
                // The process is still being built: Initialize reports a
                // rejected configuration and quits with its exit code.
                return values;
            }
            if (Apply(ref values, configured) is { } failure)
                Debug.LogError($"C3 config: the setting '{failure.Name}' = '{failure.Text}' is not used: {failure.Why}.");
            return values;
        }

        private static readonly System.Reflection.BindingFlags SettingFields =
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase;

        // Settings by name over values, as -c3-settings and a scenario name
        // them: a field in any case, or GraphicsPreset, which applies first
        // so the fields named beside it keep their values whatever the
        // order. The first that does not fit is left out and answered.
        internal static (string Name, string Text, string Why)? Apply(ref C3SettingsValues values,
            IEnumerable<KeyValuePair<string, string>> chosen)
        {
            (string Name, string Text, string Why)? failure = null;
            var ordered = chosen.OrderBy(pair => IsPreset(pair.Key) ? 0 : 1).ToList();
            foreach ((string name, string text) in ordered)
                if (Set(ref values, name, text) is { } why) failure ??= (name, text, why);
            return failure;
        }

        private static bool IsPreset(string name) =>
            string.Equals(name, nameof(C3SettingsValues.GraphicsPreset), StringComparison.OrdinalIgnoreCase);

        // One setting by name from its text; null once set, else why not.
        internal static string? Set(ref C3SettingsValues values, string name, string text)
        {
            try
            {
                if (IsPreset(name))
                {
                    var preset = (C3GraphicsPreset)Enum.Parse(typeof(C3GraphicsPreset), text, ignoreCase: true);
                    if (preset == C3GraphicsPreset.Custom) throw new FormatException("a preset is low, medium or high");
                    values.ApplyGraphicsPreset(preset);
                    return null;
                }
                System.Reflection.FieldInfo field = typeof(C3SettingsValues).GetField(name, SettingFields) ??
                    throw new FormatException("there is no such setting");
                object boxed = values;
                field.SetValue(boxed, field.FieldType.IsEnum ? Enum.Parse(field.FieldType, text, ignoreCase: true)
                    : Convert.ChangeType(text, field.FieldType, System.Globalization.CultureInfo.InvariantCulture));
                if (!((C3SettingsValues)boxed).IsValid) throw new FormatException("the value is out of range");
                values = (C3SettingsValues)boxed;
                return null;
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidCastException or OverflowException)
            {
                return exception.Message;
            }
        }

        // A settings file's own choices over values: its preset first, then
        // the fields it names. Throws when it is no settings JSON.
        private C3SettingsValues WithFile(C3SettingsValues values, string json)
        {
            Newtonsoft.Json.Linq.JObject named;
            try
            {
                named = Newtonsoft.Json.Linq.JObject.Parse(json);
            }
            catch (Newtonsoft.Json.JsonReaderException exception)
            {
                throw new ArgumentException($"the settings file is not JSON: {exception.Message}", exception);
            }
            var chosen = new List<KeyValuePair<string, string>>();
            // Lists and tables decode with the file as a whole.
            foreach (Newtonsoft.Json.Linq.JProperty property in named.Properties())
                if (property.Value is Newtonsoft.Json.Linq.JValue scalar && scalar.Value != null)
                    chosen.Add(new(property.Name, Convert.ToString(scalar.Value, System.Globalization.CultureInfo.InvariantCulture)!));
            if (Apply(ref values, chosen) is { } failure)
                throw new ArgumentException($"the settings file's '{failure.Name}' = '{failure.Text}' does not fit: {failure.Why}");
            return values;
        }

        // The settings scenarios set for their runs, with the fields each
        // set: a save keeps the player's own values there.
        private readonly List<(HashSet<string> Fields, C3SettingsValues Values)> runs = new();
        private bool savedDuringRun;

        // A scenario's settings over the current ones, for its run alone:
        // the command line's (-c3-settings) and a settings file's own stay
        // over them, and no save keeps them. Throws naming one that does not
        // fit. Disposing gives the settings before back.
        internal IDisposable OverrideForRun(IEnumerable<KeyValuePair<string, string>> chosen)
        {
            var run = RunValues(Current, chosen);
            C3SettingsValues values = run.Values;
            runs.Add(run);
            IDisposable scope = OverrideInMemory(values, notifyChanges: true);
            return new RunScope(() =>
            {
                runs.Remove(run);
                scope.Dispose();
                // A save during the run is the player's now: the settings
                // come back from it rather than from before the run.
                if (runs.Count > 0 || !savedDuringRun) return;
                savedDuringRun = false;
                current = null;
                Changed?.Invoke();
            });
        }

        // The chosen settings over before, under the command line's and a
        // settings file's own, and the fields they changed.
        private (HashSet<string> Fields, C3SettingsValues Values) RunValues(C3SettingsValues before,
            IEnumerable<KeyValuePair<string, string>> chosen)
        {
            C3SettingsValues values = before;
            if (Apply(ref values, chosen) is { } failure)
                throw new ArgumentException($"the setting '{failure.Name}' = '{failure.Text}' does not fit: {failure.Why}");
            if (storage is C3FileSettingsStorage file && file.Original() is { } json) values = WithFile(values, json);
            values = Configured(values);
            var fields = new HashSet<string>(StringComparer.Ordinal);
            object was = before, now = values;
            foreach (System.Reflection.FieldInfo field in typeof(C3SettingsValues).GetFields(SettingFields))
                if (!Equals(field.GetValue(was), field.GetValue(now))) fields.Add(field.Name);
            return (fields, values);
        }

        // A run's settings that change as it goes (OverrideForRun's, which a
        // scenario sets one by one) and a layer over them (a recorder's
        // shot): one scope over the settings before it, changed in place, so
        // each change tells the listeners once and never shows the settings
        // before the run meanwhile. Disposing gives those back.
        internal RunLayer OpenRunLayer() => new(this);

        internal sealed class RunLayer : IDisposable
        {
            private readonly C3Settings settings;
            private readonly C3SettingsValues? previous;
            private readonly C3SettingsValues before;
            private (HashSet<string> Fields, C3SettingsValues Values)? run;
            private bool disposed;

            internal RunLayer(C3Settings settings)
            {
                this.settings = settings;
                previous = settings.current;
                before = settings.Current;
            }

            // The chosen settings for the run, and over may change the values
            // shown on top of them. Throws naming one that does not fit, the
            // settings as they were.
            public void Set(IEnumerable<KeyValuePair<string, string>> chosen, Func<C3SettingsValues, C3SettingsValues>? over)
            {
                if (disposed) throw new ObjectDisposedException(nameof(RunLayer));
                var next = settings.RunValues(before, chosen);
                C3SettingsValues shown = over?.Invoke(next.Values) ?? next.Values;
                if (!shown.IsValid) throw new ArgumentException("the settings shown over the run's contain an invalid value");
                if (run is { } was) settings.runs.Remove(was);
                run = next;
                settings.runs.Add(next);
                settings.current = shown;
                settings.Changed?.Invoke();
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (run is { } was) settings.runs.Remove(was);
                settings.current = previous;
                settings.Changed?.Invoke();
                // A save during the run is the player's now: the settings
                // come back from it rather than from before the run.
                if (settings.runs.Count > 0 || !settings.savedDuringRun) return;
                settings.savedDuringRun = false;
                settings.current = null;
                settings.Changed?.Invoke();
            }
        }

        private sealed class RunScope : IDisposable
        {
            private Action? release;
            public RunScope(Action release) => this.release = release;

            public void Dispose()
            {
                Action? releasing = release;
                release = null;
                releasing?.Invoke();
            }
        }

        // What a save keeps: the player's saved value in every field a
        // scenario's run set and the player left as the run had it.
        private C3SettingsValues WithoutRuns(C3SettingsValues values)
        {
            if (runs.Count == 0) return values;
            object kept = values, saved = Load();
            foreach ((HashSet<string> fields, C3SettingsValues run) in runs)
            {
                object running = run;
                foreach (string name in fields)
                {
                    System.Reflection.FieldInfo field = typeof(C3SettingsValues).GetField(name)!;
                    if (Equals(field.GetValue(kept), field.GetValue(running))) field.SetValue(kept, field.GetValue(saved));
                }
            }
            return (C3SettingsValues)kept;
        }

        // The settings now that differ from the defaults, by field, as
        // -c3-settings names them.
        internal Dictionary<string, string> Differences()
        {
            var differing = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var now = Newtonsoft.Json.Linq.JObject.Parse(JsonUtility.ToJson(Current));
            var then = Newtonsoft.Json.Linq.JObject.Parse(JsonUtility.ToJson(Defaults));
            foreach (Newtonsoft.Json.Linq.JProperty property in now.Properties())
                if (!Newtonsoft.Json.Linq.JToken.DeepEquals(property.Value, then[property.Name]))
                    differing[property.Name] = property.Value.Type == Newtonsoft.Json.Linq.JTokenType.String
                        ? (string)property.Value! : property.Value.ToString(Newtonsoft.Json.Formatting.None);
            return new Dictionary<string, string>(differing);
        }

        [Serializable]
        private struct LegacyDisplay
        {
            public int DisplayMode;
        }

        // Settings saved before the edge world and fog clouds were
        // enhancements kept each in a field of its own.
        [Serializable]
        private struct LegacyLook
        {
            public bool EdgeWorld;
            public bool FogClouds;
        }

        internal string? LoadSerialized() => storage.Read(PreferenceKey);

        // The settings without the nickname, which the profile keeps.
        private void WriteSerialized(C3SettingsValues values)
        {
            Newtonsoft.Json.Linq.JObject json = Newtonsoft.Json.Linq.JObject.Parse(JsonUtility.ToJson(values));
            json.Remove(nameof(C3SettingsValues.PlayerName));
            storage.Write(PreferenceKey, json.ToString(Newtonsoft.Json.Formatting.None));
        }

        // The profile's nickname over the settings' one. A profile without
        // one keeps what the settings held, a name saved before the profile
        // kept it among them, until the next save moves it there.
        private C3SettingsValues WithNickname(C3SettingsValues values)
        {
            if (profile.Nickname is { Length: > 0 } nickname) values.PlayerName = nickname;
            return values;
        }

        public C3SettingsValues Decode(string json) => Decode(json, Defaults, Enhancements);

        // Missing preferences take defaults' values.
        // enhancements: the ones a save from before them takes from its own
        // preset; null is every one.
        public static C3SettingsValues Decode(string json, C3SettingsValues defaults,
            IReadOnlyList<C3Enhancement>? enhancements = null)
        {
            try
            {
                C3SettingsValues values = JsonUtility.FromJson<C3SettingsValues>(json);
                if (values.IsValid)
                {
                    // Keep required-field validation before filling newly added preferences.
                    object saved = defaults;
                    JsonUtility.FromJsonOverwrite(json, saved);
                    values = (C3SettingsValues)saved;
                    // Settings saved before Fullscreen had one DisplayMode:
                    // 0 exclusive fullscreen, 1 windowed, 2 borderless.
                    if (!json.Contains("\"Fullscreen\":") && json.Contains("\"DisplayMode\":"))
                    {
                        int legacy = JsonUtility.FromJson<LegacyDisplay>(json).DisplayMode;
                        values.Fullscreen = legacy != 1;
                        values.FullscreenType = legacy == 0 ? C3FullscreenType.Exclusive : C3FullscreenType.Borderless;
                    }
                    if (string.IsNullOrEmpty(values.GameSpeed)) values.GameSpeed = defaults.GameSpeed;
                    // The machine's defaults carry its GPU's preset: a save
                    // from before the enhancements takes its own preset's.
                    if (!json.Contains("\"Enhancements\":"))
                    {
                        values.Enhancements = string.Empty;
                        C3GraphicsPreset preset = values.GraphicsPresetAmong(Array.Empty<C3Enhancement>());
                        if (preset != C3GraphicsPreset.Custom) values.ApplyGraphicsPreset(preset, enhancements);
                    }
                    else values.NormalizeEnhancements(enhancements ?? C3Enhancements.All);
                    LegacyLook look = JsonUtility.FromJson<LegacyLook>(json);
                    if (json.Contains("\"EdgeWorld\":")) values.SetEnhancement(C3Enhancements.EdgeWorld, look.EdgeWorld);
                    if (json.Contains("\"FogClouds\":")) values.SetEnhancement(C3Enhancements.FogClouds, look.FogClouds);
                    try
                    {
                        C3HotkeyBindings.Decode(values.Hotkeys);
                        if (values.Hotkeys == null || values.Hotkeys.Length == 0)
                            values.Hotkeys = Array.Empty<C3HotkeyBinding>();
                    }
                    catch (ArgumentException)
                    {
                        Debug.LogWarning("Saved hotkey bindings could not be read. Using default bindings.");
                        values.Hotkeys = Array.Empty<C3HotkeyBinding>();
                    }
                    return values;
                }
            }
            catch (ArgumentException)
            {
                // Invalid local data uses the same defaults as a fresh install.
            }
            Debug.LogWarning("Saved settings could not be read. Using defaults.");
            return defaults;
        }

        private static void ApplyRuntime(C3SettingsValues values, bool applyDisplay = true)
        {
            QualitySettings.vSyncCount = values.VerticalSync ? 1 : 0;
            Application.targetFrameRate = (int)values.FrameRateLimit;
            ApplyAudio(values);
            if (applyDisplay) ApplyDisplay(values);
        }

        private static bool HasDisplayCommandLine(C3CommandLine commandLine) =>
            commandLine.Has("-window-mode") || commandLine.Has("-monitor") ||
            !commandLine.Has(SplashWindowArgument) && (commandLine.Has("-screen-fullscreen") ||
                commandLine.Has("-screen-width") || commandLine.Has("-screen-height"));

        private static void ApplyDisplay(C3SettingsValues values)
        {
            if (Application.isEditor) return;
            Vector2Int resolution = values.Fullscreen && C3SettingsValues.FullscreenAtDisplaySize(Application.platform)
                ? DisplaySize(C3SettingsValues.MachineDisplay())
                : values.RequestedResolution;
            if (Screen.fullScreenMode == values.ScreenMode &&
                Screen.width == resolution.x && Screen.height == resolution.y) return;
            Screen.SetResolution(resolution.x, resolution.y, values.ScreenMode);
        }

        private static void ApplyAudio(C3SettingsValues values)
        {
            AudioListener.volume = values.MasterVolume;
        }
    }
}
