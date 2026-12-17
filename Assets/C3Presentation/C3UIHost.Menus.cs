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
    // Load Game and Custom Game: their screens, and what their buttons start.
    public sealed partial class C3UIHost
    {
        // Custom Game or Load Game beside the main menu's sidebar, in place of the other.
        private void ShowSection(string button, VisualElement screen, C3Modal window)
        {
            if (mainMenu!.parent != controls)
            {
                controls!.Clear();
                controls.Add(mainMenu);
            }
            mainMenu.ShowSection(button, screen, window);
        }

        private Task LaunchMissionContinuation(C3MatchStart start)
        {
            controls!.Clear();
            gameMenu = null;
            result = null;
            statistics = null;
            return LaunchAsync(start, mainMenu!, lifetime!.Token);
        }

        internal void OpenLoadGame() => OpenLoadGameScreen(C3LoadGameMode.Load);

        internal void OpenCampaigns() => OpenLoadGameScreen(C3LoadGameMode.Missions);

        // A decided campaign mission played alone goes back to Campaign, on
        // its next mission once won, else on it; anything else to the main
        // menu.
        private void LeaveMission(string missionId, bool won)
        {
            ReturnToMainMenu(() =>
            {
                if (string.Equals(session.Campaigns.LastMissionId, missionId, StringComparison.OrdinalIgnoreCase))
                {
                    OpenCampaigns();
                    if (loadGame != null) loadGame.OpenOnNext = won;
                }
            });
        }

        private void OpenLoadGameScreen(C3LoadGameMode mode)
        {
            if (session.Flow.Transitioning || controls == null || mainMenu == null) return;
            ReleaseCustomGame();
            ReleaseLoadGame();
            ReleaseRejoin();
            process.Install.Pin(null);
            try
            {
                loadGame = new C3LoadGameScreen(process, session.Text, gameRoot, mode)
                {
                    OpenOn = mode == C3LoadGameMode.Missions ? session.Campaigns.LastMissionId : null
                };
                loadGame.WatchRequested += StartReplay;
                loadGame.ContinueRequested += ContinueMatch;
                loadGame.StatisticsRequested += ShowFileStatistics;
                loadGame.BackRequested += ShowMainMenu;
                ShowSection(mode == C3LoadGameMode.Missions ? "campaign" : "load-game", loadGame, loadGame.Modal);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                ShowMainMenu();
                mainMenu.ShowLaunchFailure(exception.Message);
            }
        }

        // A saved match's statistics over Load Game: its catalogs load from
        // the install and the file's statistics rows decode on a worker.
        private void ShowFileStatistics(string path) => _ = ShowFileStatisticsAsync(path);

        private async Task ShowFileStatisticsAsync(string path)
        {
            if (session.Flow.Transitioning || controls == null || loadGame == null || fileStatistics != null || lifetime == null) return;
            C3LoadGameScreen screen = loadGame;
            screen.ShowProgress(session.Text.Key("ui.statistics.loading", "Reading the statistics…"));
            C3StatisticsReport report;
            try
            {
                report = await C3MatchSaves.ReadStatisticsAsync(process, session.Text, gameRoot, path, lifetime.Token);
            }
            catch (Exception exception) when (exception is System.IO.IOException or System.IO.InvalidDataException or
                UnauthorizedAccessException or C3WireFormatException or Microsoft.Data.Sqlite.SqliteException)
            {
                Debug.LogWarning($"C3 cannot read the statistics of {path}: {exception.Message}");
                if (loadGame == screen) screen.ShowLaunchFailure(exception.Message);
                return;
            }
            catch (OperationCanceledException) { return; }
            if (loadGame != screen || controls == null) return;
            screen.ShowLaunchFailure(string.Empty);
            UseContent(report.Catalogs);
            fileStatistics = new C3StatisticsScreen(session.Text, () => report, saveReplay: false, exitToMenu: false,
                watchHint: session.Text.Key("ui.statistics.watch_unavailable", "Watching from here is not available yet."));
            fileStatistics.ReturnRequested += () =>
            {
                fileStatistics?.RemoveFromHierarchy();
                fileStatistics = null;
                SyncMatchContent(session.Match.Current);
                screen.List.Focus();
            };
            controls.Add(fileStatistics);
        }

        internal void StartReplay(string path)
        {
            if (session.Flow.Transitioning || loadGame == null || lifetime == null) return;
            loadGame.ShowLaunching();
            C3LoadGameScreen screen = loadGame;
            _ = OpenFileAsync(path, screen, () => LaunchReplayAsync(path, screen, lifetime.Token,
                loading => screen.ShowIn(loading, replay: true)));
        }

        private Task LaunchReplayAsync(string path, VisualElement previousScreen, CancellationToken cancellationToken,
            Action<C3LoadingScreen>? describe = null) =>
            LaunchAsync(session.Flow.Replay(path), previousScreen, cancellationToken, describe: describe);

        // Why Watch replay and Save replay are off at a match's end, or null
        // when the player may download the match (SaveAccessOf).
        internal static string? WatchReplayHint(C3UiText text, C3Match? match, C3SaveAccess access, bool editor = false) => access switch
        {
            _ when match is ReplayMatch => text.Key("ui.statistics.watch_in_replay", "This is the replay already."),
            _ when editor => text.Key("ui.statistics.watch_in_editor", "Use the editor's Replay menu to watch this play."),
            C3SaveAccess.Local or C3SaveAccess.Remote => null,
            C3SaveAccess.NotHost => text.Key("ui.statistics.watch_host_only",
                "Only the host can download this match's replay."),
            C3SaveAccess.Nobody => text.Key("ui.statistics.watch_nobody",
                "This match's rules let nobody download its replay."),
            C3SaveAccess.AfterMatch => text.Key("ui.statistics.watch_after_match",
                "The replay can be downloaded once the match is decided."),
            C3SaveAccess.TeamOut => text.Key("ui.statistics.watch_team_out",
                "The replay can be downloaded once your team is out."),
            _ => text.Key("ui.statistics.watch_not_recorded", "This match is not recorded, so it has no replay.")
        };

        // Watch replay over a match's end: the match unloads, which closes
        // its recording, then the recording plays from the start as Load
        // Game's Watch plays it, and Exit returns to the main menu. A match
        // recorded on its server is saved there and downloaded first, as
        // Save Game does.
        internal void WatchOwnReplay()
        {
            C3Match? match = session.Match.Current;
            if (session.Flow.Transitioning || lifetime == null || saveDialog != null ||
                WatchReplayHint(session.Text, match, SaveAccessOf(match), session.MapEditor.IsOpen) != null) return;
            _ = WatchOwnReplayAsync(match!, lifetime.Token);
        }

        private async Task WatchOwnReplayAsync(C3Match match, CancellationToken cancellationToken)
        {
            string? path = match.ReplayPath;
            if (match is RemoteClientMatch remote)
            {
                OpenSaveGame(replay: true);
                if (saveDialog is not { } dialog) return;
                path = await SaveRemotelyAsync(dialog, remote, dialog.Name, watch: true, replay: true);
            }
            if (path == null || session.Match.Current != match) return;
            await ReturnToMainMenuAsync(cancellationToken);
            if (session.Match.Current != null || mainMenu == null || cancellationToken.IsCancellationRequested)
                return;
            await LaunchReplayAsync(path, mainMenu, cancellationToken);
        }

        // A match file continues from a checkpoint (the last saved without
        // a tick), and goes on in the same file, or in a cut copy made as
        // the match starts.
        private void ContinueMatch(string path, ulong? tick, bool asNewMatch)
        {
            if (session.Flow.Transitioning || loadGame == null || lifetime == null) return;
            loadGame.ShowLaunching();
            C3LoadGameScreen screen = loadGame;
            _ = OpenFileAsync(path, screen, () =>
            {
                Continue(path, tick, asNewMatch, null, null, screen, loading => screen.ShowIn(loading, replay: false));
                return Task.CompletedTask;
            });
        }

        // Custom Game continues a save with its countries seated as its rows
        // chose and the rules it chose.
        private void ContinueCustomGame(string path, ulong? tick, bool asNewMatch,
            System.Collections.Generic.IReadOnlyList<C3RosterCountry> countries, C3MatchRules rules)
        {
            if (session.Flow.Transitioning || customGame == null || lifetime == null) return;
            CancelWarmup();
            customGame.ShowLaunching();
            C3CustomGameScreen screen = customGame;
            _ = OpenFileAsync(path, screen, () =>
            {
                Continue(path, tick, asNewMatch, countries, rules, screen);
                return Task.CompletedTask;
            });
        }

        // Both continue on the child server when there is one.
        private void Continue(string path, ulong? tick, bool asNewMatch,
            System.Collections.Generic.IReadOnlyList<C3RosterCountry>? countries, C3MatchRules? rules,
            VisualElement previousScreen, Action<C3LoadingScreen>? describe = null) =>
            _ = LaunchAsync(session.Flow.Continue(path, tick, asNewMatch, countries, rules), previousScreen,
                lifetime!.Token, describe: describe);


        internal void OpenCustomGame()
        {
            if (session.Flow.Transitioning || controls == null || mainMenu == null) return;
            ReleaseCustomGame();
            ReleaseLoadGame();
            ReleaseRejoin();
            process.Install.Pin(null);
            try
            {
                customGame = new C3CustomGameScreen(process, session.Text, gameRoot);
                customGame.StartRequested += StartGame;
                customGame.ContinueRequested += ContinueCustomGame;
                customGame.BackRequested += ShowMainMenu;
                customGame.ChoiceChanged += WarmChoice;
                ShowSection("custom-game", customGame, customGame.Q<C3Modal>("window"));
                WarmChoice();
                process.Standby.Ensure(process, gameRoot);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                ShowMainMenu();
                mainMenu?.ShowLaunchFailure(exception.Message);
            }
        }

        internal void StartGame(C3MatchSetup setup)
        {
            if (session.Flow.Transitioning || customGame == null || lifetime == null) return;
            // The match takes what the warm-up made and prepares the rest.
            CancelWarmup();
            customGame.ShowLaunching();
            C3CustomGameScreen form = customGame;
            _ = LaunchAsync(session.Flow.CustomGame(session, setup, form.GetGeneratedMapAsync), customGame, lifetime.Token,
                describe: loading => form.ShowIn(loading, setup));
        }


        private void WarmChoice()
        {
            CancelWarmup();
            if (customGame == null || lifetime == null) return;
            var (countries, season, cheats) = customGame.Choice();
            warmup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            _ = WarmAsync(countries, season, cheats, warmup.Token);
        }

        private async Task WarmAsync(IReadOnlyList<C3MatchCountry> countries, int season, bool cheats,
            CancellationToken cancellationToken)
        {
            try
            {
                // A choice that keeps changing, as a slider drags, warms once it settles.
                await Task.Delay(300, cancellationToken);
                await C3MatchAssetWarmup.WarmAsync(process, gameRoot, countries, season, cheats, session.Load.Quiet,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            // Start Game prepares whatever the warm-up did not.
            catch (Exception exception) { Debug.LogException(exception); }
        }

        private void CancelWarmup()
        {
            warmup?.Cancel();
            warmup?.Dispose();
            warmup = null;
        }
    }
}
