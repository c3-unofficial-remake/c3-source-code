// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Audio;
using C3Gameplay;
using C3Lobby;
using C3MapGenerator;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Lobby;
using C3UI.Screens.Menu;
using C3UI.Screens.Settings;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using C3Bot;
using C3World;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using C3Net;
using C3Replication;

namespace C3Presentation
{
    [DefaultExecutionOrder(-90)]
    public sealed partial class C3UIHost : MonoBehaviour
    {
        private C3MenuView? view;
        internal C3ControlsRoot? controls;
        internal C3MainMenuScreen? mainMenu;
        private C3LoadGameScreen? loadGame;
        // Load Game over the game menu.
        private C3LoadGameScreen? matchLoad;
        // Save Game over the game menu or the match result.
        internal C3SaveGameDialog? saveDialog;
        private C3SpectatorControlsPresenter? spectatorControls;

        internal C3SpectatorControlsPresenter? SpectatorControls => spectatorControls;

        private UnitControlView? MatchHud() => session.Match.Current?.Presentation?.UnitControl;
        internal C3CustomGameScreen? customGame;
        // Warms the objects of Custom Game's current choice (C3MatchAssetWarmup).
        private CancellationTokenSource? warmup;
        private C3MultiplayerMenu? multiplayer;
        // The mode the multiplayer screen opens in: the one the player last used.
        private C3MultiplayerMode multiplayerMode = C3MultiplayerMode.Online;
        private C3HostRoom? hostRoom;
        private C3JoinRoom? joinRoom;
        // The paper over a remembered match whose connection dropped
        // (C3Rejoins.Reconnect), or over a hosted match whose server stopped.
        private C3ConfirmDialog? disconnected;
        // Menu changes requested from inside a lobby callback run after its poll.
        private Action? deferred;
        private C3InGameMenu? gameMenu;
        // The cheats: the panel at the HUD's left edge, the palette window and
        // the match dialog it opens.
        internal C3CheatsBar? CheatsBar { get; private set; }
        internal C3CheatsPanel? CheatsPanel { get; private set; }
        // The editor's scenery palette, and the pictures its tiles show.
        internal C3CheatsPanel? CheatsScenery { get; private set; }
        // The editor's Landscape templates.
        internal C3CheatsPanel? CheatsTemplates { get; private set; }
        internal C3CheatsPanel? CheatsInspector { get; private set; }
        internal C3CheatsPanel? CheatsTerrain { get; private set; }
        private C3CheatsPanel? focusedToolWindow;
        private C3TerrainBrushMode terrainMode;
        private C3ObjectThumbnails? thumbnails;
        // The replay view's players window: picking a side controls it.
        internal C3UI.Controls.Hud.C3HudSpectatorPlayers? CheatsPlayers { get; private set; }
        // The cheats' open dialogs, by the bar button that opened each.
        private readonly Dictionary<C3Button, C3CheatsDialog> cheatsDialogs = new();
        private C3PhotoMode? photoMode;
        private C3RecorderMode? recorder;
        private C3CamerasMode? cameras;
        internal T? CheatsPage<T>() where T : VisualElement =>
            cheatsDialogs.Values.Select(dialog => dialog.Page).OfType<T>().FirstOrDefault();
        // The Editor map opens its cheats window once its match is playable.
        private bool openCheatsOnStart;
        // The victory or defeat paper, shown once per outcome in a match.
        private C3ConfirmDialog? result;
        private C3Match? resultShownFor;
        private bool resultShownVictory;
        private C3StatisticsScreen? statistics;
        internal C3StatisticsScreen? Statistics => statistics;
        // A saved match's statistics over Load Game.
        private C3StatisticsScreen? fileStatistics;
        private C3SettingsModal? settings;
        private C3AddonsModal? addons;
        private C3AchievementsModal? achievementsWindow;
        // The settings or the Addons window is open: it takes the input.
        private bool SettingsOpen => settings != null || addons != null || achievementsWindow != null;
        private CancellationTokenSource? lifetime;
        private C3Process process = null!;
        internal C3Process Process => process;
        // The game this host plays its matches in; its own unless a test or
        // the Director gave it theirs.
        private C3Session session = null!;
        private bool ownsSession;
        internal C3Session Session => session;
        private string gameRoot = string.Empty;
        private int menuOpenedFrame = -1;
        private C3ConfirmDialog? disclaimer;
        private C3AudioProcessLease? menuAudio;
        private Task? screenshotTask;

        // Opened reports the host once it stands, after a game-folder dialog
        // where one asks first.
        internal static void Open(C3Process process, Action<C3UIHost> opened)
        {
            // A recording draws offscreen, so it needs no window (C3CommandLineRecording).
            if (Application.isBatchMode && process.Config.Dev.Record.Length == 0) return;
            if (process.Settings.StartupFailed)
            {
                C3StartupSplash.Close();
                if (process.Settings.StartupError is { } exception)
                    C3StartupErrorDialog.Show(process, exception, 2);
                return;
            }
            if (!C3MenuData.Opens(process))
            {
                C3StartupSplash.Close();
                return;
            }

            try
            {
                process.Install.ResolveGameRoot();
            }
            catch (System.IO.DirectoryNotFoundException exception)
            {
                C3StartupSplash.Close();
                C3StartupErrorDialog.Show(process, exception);
                return;
            }

            _ = StartAsync(process, opened);
        }

        private static async Task StartAsync(C3Process process, Action<C3UIHost> opened)
        {
            try
            {
                _ = C3MatchFiles.DeleteLeftoversAsync(process.UserData);
                await C3MenuData.LoadAsync(process, process.Install.ResolveGameRoot());
                if (process.Lifetime.IsCancellationRequested) return;
                C3UIHost host = Create(process);
                process.DebugWindow?.Attach(host.session);
                _ = C3MenuData.PreloadCatalogsAsync(host.gameRoot, host.session.Load);
                _ = C3MenuData.PreloadGeneratorAsync(host.gameRoot);
                opened(host);
#if C3_BUILD_NIGHTLY || C3_BUILD_PRODUCTION
                // Only the player's own start asks: tests and proofs create
                // the menus without it. Development never asks.
                // Without a privacy policy there is nothing to accept, and the
                // notice opens on every start.
                C3ServerConfig config = process.Config.Server;
                bool policy = C3TextMarkup.Url(config.PrivacyUrl) != null;
                if (host.mainMenu != null && !(policy && process.Settings.Current.PrivacyPolicyAccepted))
                {
                    host.disclaimer = C3Disclaimer.Offer(host.mainMenu, config.AboutUrl, config.PrivacyUrl);
                    host.disclaimer.Confirmed += () =>
                    {
                        if (!policy) return;
                        C3SettingsValues settings = process.Settings.Current;
                        settings.PrivacyPolicyAccepted = true;
                        process.Settings.Save(settings);
                    };
                }
#endif
                // A recording the game was started for starts at once: no one
                // is there to accept the disclaimer. A replay or a scenario
                // the game was started with plays once the disclaimer is accepted.
                if (!C3CommandLineRecording.LaunchOnStart(process, host))
                {
                    void Play()
                    {
                        if (!C3CommandLineRecording.WatchOnStart(process, host))
                            C3Scripting.C3ScenarioPlayer.LaunchOnStart(process, host);
                    }
                    if (host.disclaimer != null) host.disclaimer.Confirmed += Play;
                    else Play();
                }
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                C3StartupErrorDialog.Show(process, exception);
            }
            finally
            {
                C3StartupSplash.Close();
            }
        }

        // Also for tests and proofs, which run where Open skips the menus.
        // The host builds its session and disposes it when it goes.
        internal static C3UIHost Create(C3Process process) => Create(C3Session.Create(process), ownsSession: true);

        // Over a session another owns: the Director's, whose match it shows.
        internal static C3UIHost Create(C3Session session) => Create(session, ownsSession: false);

        private static C3UIHost Create(C3Session session, bool ownsSession)
        {
            var root = new GameObject("C3 Menus");
            try
            {
                C3UIHost host = root.AddComponent<C3UIHost>();
                host.Initialize(session, ownsSession);
                return host;
            }
            catch
            {
                C3GeneratedObject.Destroy(root);
                if (ownsSession) session.Dispose();
                throw;
            }
        }

        private void Initialize(C3Session session, bool ownsSession)
        {
            this.session = session;
            this.ownsSession = ownsSession;
            if (isActiveAndEnabled)
            {
                session.Ui.Layers.EscapeBase = MatchEscape;
                session.Ui.Layers.EscapeOverTools = MatchEscapeOverTools;
            }
            process = session.Process;
            gameRoot = process.Install.ResolveGameRoot();
            menuAudio = process.Audio.Acquire(gameRoot, session.Load);
            menuAudio.SetMenu();
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime);
            var document = gameObject.AddComponent<UIDocument>();
            view = gameObject.AddComponent<C3MenuView>();
            controls = view.Initialize(session, document, gameRoot);
            mainMenu = new C3MainMenuScreen();
            // Custom Game and Load Game beside the menu give way to the screens that replace it.
            mainMenu.CampaignRequested += OpenCampaigns;
            mainMenu.CustomGameRequested += OpenCustomGame;
            mainMenu.LoadGameRequested += OpenLoadGame;
            mainMenu.EditorRequested += () =>
            {
                ReleaseCustomGame();
                ReleaseLoadGame();
                OpenEditor();
            };
            mainMenu.SettingsRequested += OpenSettings;
            mainMenu.AddonsRequested += OpenAddons;
            mainMenu.AchievementsRequested += OpenAchievements;
            mainMenu.ExitRequested += Exit;
            mainMenu.MultiplayerRequested += () =>
            {
                ReleaseCustomGame();
                ReleaseLoadGame();
                OpenMultiplayer(null);
            };
            mainMenu.BackRequested += ShowMainMenu;
            mainMenu.RejoinRequested += RejoinMatch;
            mainMenu.AbandonRequested += AbandonRejoin;
            mainMenu.StopServerRequested += () => session.Rejoins.Offered?.StopServer();
            session.Rooms.SpectatorRequestsChanged += OnSpectatorRequestsChanged;
            session.Missions.Launcher = LaunchMissionContinuation;
            session.Flow.Dropped += OnMatchDropped;
            session.MapEditor.Opened += OnEditorOpened;
            session.MapEditor.Closing += OnEditorClosing;
            session.Flow.HostedServerStopped += OnHostedServerStopped;
            session.Flow.Ended += OnMatchEnded;
            session.Match.Changed += SyncMatchContent;
            ShowMainMenu();
            ListenForLinks();
            StartDiscord();
        }

        private void ShowMainMenu()
        {
            openCheatsOnStart = false;
            // Out of any file or room: the player's own addon versions load again.
            process.Install.Pin(null);
            ReleaseEditor();
            CloseCheats();
            if (controls == null || mainMenu == null || view == null) return;
            SyncMatchContent(session.Match.Current);
            ReleaseRejoin();
            ReleaseReconnect();
            ReleaseLoadGame();
            ReleaseSaveDialog();
            ReleaseSpectatorControls();
            ReleaseCustomGame();
            ReleaseMultiplayer();
            ReleaseRooms();
            ReleaseOnline();
            ReleaseHosted();
            if (session.Match.Current == null)
                process.Standby.Ensure(process, gameRoot);
            // No pick or room left: their working files go.
            _ = C3MatchFiles.DeleteTemporaryAsync(process.UserData);
            controls.Clear();
            controls.Add(mainMenu);
            mainMenu.SetBusy(false);
            view.SetInputBlocked(true);
            mainMenu.FocusDefaultAction();
            OfferRejoin();
        }

        private void ReleaseSpectatorControls()
        {
            CloseRecorder();
            if (cameras != null && cameras.Document != session.MapEditor.Recorder) CloseCameras();
            spectatorControls?.Dispose();
            spectatorControls = null;
        }

        private void ReturnToMainMenu() => ReturnToMainMenu(null);

        // then: what opens over the main menu once it shows.
        private void ReturnToMainMenu(Action? then)
        {
            if (session.Flow.Transitioning || lifetime == null) return;
            // The player leaves: a scenario playing goes with what it drove.
            LeaveScenario();
            _ = ReturnToMainMenuAsync(lifetime.Token, then);
        }

        // The match is forgotten at once and the seat given up over the match
        // connection, then the menu shows, without a rejoin paper.
        private void AbandonMatch()
        {
            if (session.Flow.Transitioning || lifetime == null) return;
            if (!session.Rejoins.LeavingAbandons() || session.Match.Current is not RemoteClientMatch leaving)
            {
                ReturnToMainMenu();
                return;
            }

            _ = AbandonMatchAsync(leaving, lifetime.Token);
        }

        private async Task AbandonMatchAsync(RemoteClientMatch leaving, CancellationToken cancellationToken)
        {
            using C3MatchFlow.Transition? transition = session.Flow.TryBeginTransition();
            if (transition == null) return;
            C3RememberedMatch match = session.Rejoins.ForgetAbandoned();
            gameMenu?.SetBusy(true);
            bool given;
            try
            {
                given = await C3MatchFlow.GiveUpSeatAsync(leaving, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!given) Debug.Log("C3 rejoin: the match server did not take the leave; it goes on in the background.");
            transition.Dispose();
            await ReturnToMainMenuAsync(cancellationToken);
            if (!given && !cancellationToken.IsCancellationRequested) session.Rejoins.GiveUpInBackground(session.Rejoins.New(match));
        }

        internal async Task ReturnToMainMenuAsync(CancellationToken cancellationToken, Action? then = null)
        {
            using C3MatchFlow.Transition? transition = session.Flow.TryBeginTransition();
            if (transition == null) return;
            gameMenu?.SetBusy(true);
            try
            {
                await session.Flow.LeaveAsync(cancellationToken);
                gameMenu = null;
                result = null;
                statistics = null;
                EnsureMenuAudio();
                ShowMainMenu();
                transition.Dispose();
                then?.Invoke();
            }
            catch (Exception exception)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    Debug.LogException(exception);
                    // Unload clears Current before teardown. Recovery must not offer
                    // Continue on a disposed session when teardown reports a failure.
                    if (session.Match.Current == null)
                    {
                        gameMenu = null;
                        result = null;
                        statistics = null;
                        EnsureMenuAudio();
                        ShowMainMenu();
                        mainMenu?.ShowLaunchFailure(exception.Message);
                    }
                    else gameMenu?.ShowLaunchFailure(exception.Message);
                }
            }
        }

        private void Update()
        {
            // The editor bar's Scenario menu follows the scenario.
            ShowScenarioBar();
            session.Rooms.Update();
            FlushPendingSpectatorRequests();
            // An external watch is a match too: its stream carries the roster.
            if (MatchHud() is { PlayersSource: null } playersHud &&
                (MatchClient() ?? (session.Match.Current is ReplayMatch { IsLiveSpectator: true } watch ? watch.Client : null))
                is { } playersClient)
                playersHud.PlayersSource = () => PlayersOverlayRows(playersClient);
            session.Rejoins.Update(session.Flow.Transitioning);
            multiplayer?.Update();
            hostRoom?.Update();
            joinRoom?.Update();
            session.Links.Update();
            UpdateDiscord();
            Action? next = deferred;
            deferred = null;
            next?.Invoke();
            OpenPendingLink();
            process.Settings.HelpersOff = BindsHelpers(MatchClient());
            if (MatchClient()?.Editing.TakeCheatsRequest() is { } cheatsOpen)
            {
                if (cheatsOpen && CheatsBar == null) OpenCheats();
                else if (!cheatsOpen && CheatsBar != null && !session.MapEditor.IsOpen) CloseCheats();
            }
            // A live watch gets the result as its stream reaches the decision.
            if (session.Match.Current is { } resultMatch &&
                (MatchClient() ?? (resultMatch is ReplayMatch { IsLiveSpectator: true } watched ? watched.Client : null))
                is { } resultClient)
                ShowResultOnce(resultMatch, resultClient);
            if (session.MapEditor.IsOpen)
            {
                session.MapEditor.Autosave(session.Flow.Transitioning);
                session.MapEditor.Recorder?.Update();
            }
            if (openCheatsOnStart && !session.Flow.Transitioning && MatchHud() != null &&
                MatchClient() is { Editing: { Available: true } } editor && !editor.Control.WaitingForPlayers)
            {
                openCheatsOnStart = false;
                OpenCheats();
                if (session.MapEditor.WorkingOffer is { } offered)
                {
                    session.MapEditor.WorkingOffer = null;
                    OfferWorking(offered);
                }
            }
            // Replays, live spectators and players whose team is out use the
            // same spectator HUD; a player whose cheats chose no side watches
            // from the cheats' own Players window instead.
            C3Match? observed = session.Match.Current;
            C3ClientSession? spectator = observed is ReplayMatch replay ? replay.Client : MatchClient();
            // The editor's replay, which its client watches, has the replay's controls.
            if (observed != null && session.MapEditor.Play?.Watched is { } editorReplay)
            {
                if (spectatorControls?.Replay != editorReplay && MatchHud() is { } hud)
                {
                    ReleaseSpectatorControls();
                    spectatorControls = new C3SpectatorControlsPresenter(process, session.Text, observed, editorReplay.Client, hud,
                        player: editorReplay, authoring: session.MapEditor.Recorder);
                    spectatorControls.RecordRequested += ToggleRecorder;
                    spectatorControls.CamerasRequested += ToggleCameras;
                    ShowEditorReplay();
                }
                spectatorControls?.Update();
            }
            else if (observed != null && spectator != null &&
                (observed is ReplayMatch || spectator.Players.WatchesAsSpectator && CheatsPlayers == null))
            {
                if (spectatorControls?.Match != observed && MatchHud() is { } hud)
                {
                    ReleaseSpectatorControls();
                    spectatorControls = new C3SpectatorControlsPresenter(process, session.Text, observed, spectator, hud);
                    spectatorControls.RecordRequested += ToggleRecorder;
                    spectatorControls.CamerasRequested += ToggleCameras;
                }

                spectatorControls?.Update();
            }
            else ReleaseSpectatorControls();

            if (photoMode != null && (photoMode.Hud != MatchHud() || !PhotoModeAllowed())) ClosePhotoMode();
            photoMode?.Update();
            if (recorder != null && recorder.Hud != MatchHud()) CloseRecorder();
            recorder?.Update();
            if (cameras != null && cameras.Hud != MatchHud()) CloseCameras();
            UpdatePlacedCameras(MatchHud());

            Keyboard? keyboard = Keyboard.current;
            if (keyboard == null) return;
            // Everywhere but the settings, where a hotkey capture takes the key.
            if (!SettingsOpen && process.Hotkeys.Pressed("interface:fullscreen")) process.Settings.ToggleFullscreen();
            HandleInterfaceHotkeys();
            spectatorControls?.HandleHotkeys(keyboard);
            // 'Pause' or Ctrl+Shift+P by default, as in the original; a
            // server honours a playing player's request.
            if (process.Hotkeys.Pressed("game:pause") && PauseHotkeyAllowed())
            {
                TogglePause();
            }

            // '-' and '+' ('=') step the speed; '-' at the slowest speed
            // pauses and '+' there resumes. The server answers anyone but the
            // host of a match whose speed it may change with a rejection.
            if (keyboard.minusKey.wasPressedThisFrame || keyboard.numpadMinusKey.wasPressedThisFrame)
            {
                StepSpeed(-1);
            }
            else if (keyboard.equalsKey.wasPressedThisFrame || keyboard.numpadPlusKey.wasPressedThisFrame)
            {
                StepSpeed(1);
            }
        }

        // The first OnEnable comes before Initialize, which sets it then.
        private void OnEnable()
        {
            if (session == null) return;
            session.Ui.Layers.EscapeBase = MatchEscape;
            session.Ui.Layers.EscapeOverTools = MatchEscapeOverTools;
        }

        private void OnDisable()
        {
            if (session != null && session.Ui.Layers.EscapeBase == (Func<bool>)MatchEscape)
                session.Ui.Layers.EscapeBase = null;
            if (session != null && session.Ui.Layers.EscapeOverTools == (Func<VisualElement, bool>)MatchEscapeOverTools)
                session.Ui.Layers.EscapeOverTools = null;
        }

        private C3ClientSession? MatchClient() => MatchClientOf(session.Match.Current);

        private void SyncMatchContent(C3Match? match)
        {
            try
            {
                C3ClientSession? client = MatchClientOf(match) ?? (match as ReplayMatch)?.Client;
                if (client != null && C3WorldCatalogAccess.TryGet(client.World.EntityManager, out C3WorldCatalogs? catalogs))
                    UseContent(catalogs);
                else
                    UseContent(C3AddonSet.Empty);
            }
            catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 could not refresh the interface assets: {exception.Message}");
            }
        }

        // The Helpers rule binds a live match's players still playing, never
        // a spectator or one defeated or surrendered; a replay has no match
        // client.
        internal static bool BindsHelpers(C3ClientSession? client) =>
            client != null && (client.LiveRules?.Helpers ?? client.Bootstrap?.Helpers) == false && !client.Players.IsSpectator &&
            client.Players.Result == C3PlayerResult.Playing;

        private static C3ClientSession? MatchClientOf(C3Match? match) => match switch
        {
            OfflineMatch offline => offline.Client,
            ServerProcessMatch server => server.Client,
            RemoteClientMatch remote => remote.Client,
            _ => null
        };

        private static void Exit()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }

        private void ReleaseCustomGame()
        {
            CancelWarmup();
            if (customGame == null) return;
            customGame.ChoiceChanged -= WarmChoice;
            customGame.StartRequested -= StartGame;
            customGame.ContinueRequested -= ContinueCustomGame;
            customGame.BackRequested -= ShowMainMenu;
            mainMenu?.CloseSection(customGame);
            customGame.RemoveFromHierarchy();
            customGame.Dispose();
            customGame = null;
        }

        private void ReleaseMultiplayer()
        {
            if (multiplayer != null) multiplayerMode = multiplayer.Mode;
            multiplayer?.Dispose();
            multiplayer = null;
        }

        // Back at the main menu the player is in no room and on no network.
        private void ReleaseOnline() => session.Rooms.Release();

        private void ReleaseRooms()
        {
            hostRoom?.Screen.RemoveFromHierarchy();
            hostRoom?.Dispose();
            hostRoom = null;
            joinRoom?.Screen?.RemoveFromHierarchy();
            joinRoom?.Dispose();
            joinRoom = null;
        }

        private void ReleaseLoadGame()
        {
            if (loadGame == null) return;
            loadGame.WatchRequested -= StartReplay;
            loadGame.ContinueRequested -= ContinueMatch;
            loadGame.StatisticsRequested -= ShowFileStatistics;
            loadGame.BackRequested -= ShowMainMenu;
            fileStatistics?.RemoveFromHierarchy();
            fileStatistics = null;
            mainMenu?.CloseSection(loadGame);
            loadGame.RemoveFromHierarchy();
            loadGame = null;
        }

        private void OnDestroy()
        {
            LeaveScenario();
            ClosePhotoMode();
            CloseRecorder();
            ReleaseEditor();
            CloseCheats();
            settings?.Close();
            addons?.Close();
            lifetime?.Cancel();
            process.Standby.Release();
            ReleaseRejoin();
            session.Rejoins.ReleaseAbandoning();
            ReleaseReconnect();
            session.Rejoins.ReleasePreJoined();
            ReleaseLoadGame();
            ReleaseSaveDialog();
            ReleaseSpectatorControls();
            ReleaseCustomGame();
            ReleaseMultiplayer();
            ReleaseRooms();
            ReleaseOnline();
            ReleaseHosted();
            ReleaseLinks();
            ReleaseDiscord();
            cameraMarkers?.Dispose();
            cameraMarkers = null;
            session.Rooms.SpectatorRequestsChanged -= OnSpectatorRequestsChanged;
            session.Missions.Launcher = null;
            session.Flow.Dropped -= OnMatchDropped;
            session.MapEditor.Opened -= OnEditorOpened;
            session.MapEditor.Closing -= OnEditorClosing;
            session.Flow.HostedServerStopped -= OnHostedServerStopped;
            session.Flow.Ended -= OnMatchEnded;
            session.Match.Changed -= SyncMatchContent;
            menuAudio?.Dispose();
            menuAudio = null;
            lifetime?.Dispose();
            lifetime = null;
            if (ownsSession) session.Dispose();
        }

        private void EnsureMenuAudio()
        {
            if (menuAudio != null)
            {
                menuAudio.SetMenu();
                return;
            }

            menuAudio = process.Audio.Acquire(gameRoot, session.Load);
            menuAudio.SetMenu();
        }
    }
}
