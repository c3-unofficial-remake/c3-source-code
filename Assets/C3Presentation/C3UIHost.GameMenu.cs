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
    // The game menu over a match, its result paper, Save Game, the
    // statistics, and the settings and addons windows.
    public sealed partial class C3UIHost
    {
        public void OpenGameMenu()
        {
            if (Time.frameCount <= menuOpenedFrame) return;
            if (session.Flow.Transitioning || SettingsOpen || controls == null || view == null || gameMenu != null ||
                result != null || statistics != null || disconnected != null ||
                session.Match.Current is not
                    (OfflineMatch or ServerProcessMatch or RemoteClientMatch or ReplayMatch) ||
                saveDialog != null || MatchLoadOpen) return;
            C3MatchSpeedSetting? speed = MatchSpeedSetting();
            C3PresentationAttachment? presentation = session.Match.Current?.Presentation;
            // A world edit's rules are the match's from then on.
            C3MatchRules? rules = MatchClient()?.LiveRules ?? presentation?.StartRules;
            gameMenu = new C3InGameMenu(process, session.Text, speed, presentation?.Presets, rules, presentation?.Map)
            {
                ExitConfirmationEnabled = session.Match.Current is not ReplayMatch
            };
            // Nobody can watch a match only this machine plays.
            if (MatchClient() is { } watched && session.Match.Current is not { IsLocalPlay: true })
            {
                C3InGameMenu watchedMenu = gameMenu;
                // Who may watch: the host's to change, everyone else's to read.
                Action showPolicy = () =>
                {
                    C3SpectatorPolicy policy = watched.Control.SpectatorPolicy;
                    watchedMenu.ShowSpectators(new C3SpectatorsView
                    {
                        Mode = policy.Mode,
                        Delay = policy.Delay,
                        HasPassword = policy.HasPassword,
                        Editable = watched.Control.SpectatorPolicyEditable,
                        Fixed = policy.Available || !watched.Players.MayControlMatch ? null
                            : session.Text.Key("ui.match.spectators_fixed", "The match started without spectators.")
                    });
                };
                showPolicy();
                watchedMenu.SpectatorPolicyRequested += (mode, password, delay) =>
                    ChangeSpectatorPolicy(watched, mode, password, delay);
                watched.Control.SpectatorPolicyChanged += showPolicy;
                watchedMenu.RegisterCallback<DetachFromPanelEvent>(_ => watched.Control.SpectatorPolicyChanged -= showPolicy);
            }
            if (MatchHud() is { } menuHud)
            {
                gameMenu.HudAnchors = () => menuHud.GameMenuAnchors;
                gameMenu.PassThrough = () => menuHud.ChatBounds;
                gameMenu.RegisterCallback<AttachToPanelEvent>(_ => menuHud.GameMenuOpen = true);
                gameMenu.RegisterCallback<DetachFromPanelEvent>(_ => menuHud.GameMenuOpen = false);
            }
            if (speed != null && MatchClient() is { } speedClient)
            {
                Action<float> follow = _ => speed.NotifyChanged();
                speedClient.Control.SpeedChanged += follow;
                gameMenu.RegisterCallback<DetachFromPanelEvent>(_ => speedClient.Control.SpeedChanged -= follow);
            }
            // The editor's menu bar is always there: no item opens it.
            gameMenu.CheatsEnabled = MatchClient()?.Editing.Available == true && !session.MapEditor.IsOpen;
            gameMenu.CheatsOpenEditor = session.MapEditor.IsOpen;
            // The menu's Cheats returns to an open window; only the hotkey toggles it.
            gameMenu.CheatsRequested += () =>
            {
                if (CheatsBar != null) ContinueGame();
                else OpenCheats();
            };
            gameMenu.ContinueRequested += ContinueGame;
            gameMenu.SettingsRequested += OpenSettings;
            gameMenu.AddonsRequested += OpenAddons;
            gameMenu.MainMenuRequested += ReturnToMainMenu;
            gameMenu.LeavingAbandons = session.Rejoins.LeavingAbandons();
            gameMenu.AbandonRequested += AbandonMatch;
            if (session.Match.Current is ServerProcessMatch hosted)
            {
                gameMenu.OthersPlaying = () => hosted.OthersPlaying;
                gameMenu.StopServerRequested += () =>
                {
                    hosted.StopServer();
                    ReturnToMainMenu();
                };
            }
            else if (session.Rejoins.RejoinedHost is { } own && own.Match == session.Match.Current &&
                     MatchClient() is { } ownClient)
            {
                // Back in the server its process left playing on: the box
                // stops it over the network; unticked, leaving goes as
                // C3Rejoins.LeavingAbandons says (AbandonMatch).
                gameMenu.OthersPlaying = () =>
                    ownClient.Roster.Players.Count(player => player.Connected) - 1;
                gameMenu.StopServerRequested += () =>
                {
                    ownClient.Control.RequestStopServer(own.Credential);
                    session.Rejoins.Forget(own.Match);
                    ReturnToMainMenu();
                };
            }
            gameMenu.SurrenderRequested += Surrender;
            gameMenu.SaveGameRequested += () => OpenSaveGame();
            gameMenu.StatisticsRequested += () =>
            {
                ContinueGame();
                OpenStatistics();
            };
            C3SaveAccess saveAccess = SaveAccessOf(session.Match.Current);
            // The editor saves its map in Edit, and Play's recorded match.
            gameMenu.SaveGameEnabled = saveAccess is C3SaveAccess.Local or C3SaveAccess.Remote || session.MapEditor.InEdit;
            gameMenu.SaveGameHint = session.MapEditor.IsOpen ? null : SaveHint(session.Text, saveAccess, session.Match.Current);
            gameMenu.LoadGameRequested += OpenMatchLoad;
            gameMenu.LoadGameShown = MayLoadOverMatch();
            if (MatchClient() is { } transferClient && transferClient.Bootstrap is { } bootstrap &&
                transferClient.PrimarySlot.IsValid && transferClient.Players.Result == C3PlayerResult.Playing &&
                !transferClient.Control.WaitingForPlayers && session.Match.Current is not ReplayMatch)
            {
                gameMenu.ConfigureTransfer(bootstrap.Blueprint.Participants, transferClient.PrimarySlot, transferClient.Roster,
                    transferClient.LiveRules?.ResourceTransfers ?? bootstrap.ResourceTransfers,
                    kind => HeldResource(transferClient, kind),
                    command => transferClient.Commands.SendResources(transferClient.PrimarySlot, command) ==
                        PlayerCommandSubmissionResult.Queued);
            }
            // The original offers surrender to a player still in the match
            // and ignores spectators.
            gameMenu.SurrenderEnabled = MatchClient() is { } client && !client.Players.IsSpectator &&
                client.Players.Result == C3PlayerResult.Playing;
            // The original shows Statistics in Surrender's place once the player is out
            // of the match, to spectators and in replays; never to a player
            // still in it, whose opponents' economy it would show.
            gameMenu.StatisticsAvailable = MayOpenStatistics();
            C3InGameMenu pauseMenu = gameMenu;
            ConfigurePause(pauseMenu);
            pauseMenu.PauseRequested += () =>
            {
                ContinueGame();
                TogglePause();
            };
            if (MatchClient() is { } pauseClient)
            {
                Action<bool> paused = _ => ConfigurePause(pauseMenu);
                Action holds = () => ConfigurePause(pauseMenu);
                pauseClient.Control.PausedChanged += paused;
                pauseClient.Control.PauseHoldsChanged += holds;
                pauseMenu.RegisterCallback<DetachFromPanelEvent>(_ =>
                {
                    pauseClient.Control.PausedChanged -= paused;
                    pauseClient.Control.PauseHoldsChanged -= holds;
                });
            }
            HoldLocalMatch(gameMenu);
            controls.Add(gameMenu);
            view.SetInputBlocked(true);
            menuOpenedFrame = Time.frameCount;
        }

        private void ContinueGame()
        {
            if (session.Flow.Transitioning || SettingsOpen) return;
            gameMenu?.RemoveFromHierarchy();
            gameMenu = null;
            // The press that closed it does not reopen it through the HUD shortcut.
            menuOpenedFrame = Time.frameCount;
            view?.SetInputBlocked(false);
        }

        private void HoldLocalMatch(VisualElement overlay)
        {
            if (session.Match.Current is not { IsLocalPlay: true } match) return;
            overlay.RegisterCallback<AttachToPanelEvent>(_ => match.SetPauseOverlayOpen(true));
            overlay.RegisterCallback<DetachFromPanelEvent>(_ => match.SetPauseOverlayOpen(false));
        }

        private void Surrender()
        {
            MatchClient()?.Control.RequestSurrender();
            ContinueGame();
        }

        // The original shows the result once the player's victory state is
        // set: a paper over a dimmed screen. Continue (Escape) keeps the match
        // running: a winner plays on, a loser watches with the fog lifted, as
        // the original's online Escape does; Leave returns to the main menu.
        internal void ShowResultOnce(C3Match match, C3ClientSession client)
        {
            if (session.Flow.Transitioning || controls == null || view == null || result != null ||
                client.IsEditorMode || session.MapEditor.Transitioning || session.MapEditor.Watching) return;
            // A watch's client joins no seat: it watches as a spectator.
            bool spectator = client.Players.IsSpectator || match is ReplayMatch;
            if (spectator
                ? client.Bootstrap == null || client.Players.Results.Count == 0 ||
                  client.Players.Results.Any(entry => entry.Result == C3PlayerResult.Playing)
                : client.Players.Result == C3PlayerResult.Playing) return;
            bool victory = spectator
                ? client.Players.Results.Any(entry => entry.Result == C3PlayerResult.Victorious)
                : client.Players.Result == C3PlayerResult.Victorious;
            if (match == resultShownFor && victory == resultShownVictory) return;
            // An offline mission's outcome is its own:
            // once its dialog is answered and no reload of
            // its holds the match, it leaves for the list it came from, as
            // the original's end-game close does. A win is recorded already.
            bool missionDecided = !spectator && client.Players.PlaysMissionAlone;
            if (missionDecided && (client.Mission.Dialog is { Open: true } ||
                    client.Control.Holds.HasFlag(C3PauseHolds.MissionDialog))) return;
            resultShownFor = match;
            resultShownVictory = victory;
            if (missionDecided)
            {
                LeaveMission(client.Mission.State!.MissionId, victory);
                return;
            }
            settings?.Close();
            addons?.Close();
            CloseMatchLoad();
            ContinueGame();
            string message = victory ? "@ui.match.victory.message" : "@ui.match.defeat.message";
            if (spectator)
            {
                List<string> winners = new();
                foreach (WorldParticipant participant in client.Bootstrap!.Blueprint.Participants)
                {
                    if (C3PlayerResults.Of(client.Players.Results, participant.SlotId) != C3PlayerResult.Victorious)
                        continue;
                    string name = string.Join(", ", client.Roster.ControllersOf(participant.SlotId)
                        .Select(player => session.Text.StreamerNames.Display(player.Name, process.Settings.Current))
                        .DefaultIfEmpty(participant.DisplayName));
                    winners.Add($"{name} ({session.Text.Country(participant.CountrySid)})");
                }
                message = string.Join("\n", winners);
            }
            // A result within a second of the time limit came with it.
            if (client.Bootstrap is { TimeLimitEndTick: > 0 } timed)
            {
                using EntityQuery clocks = client.World.EntityManager.CreateEntityQuery(typeof(C3ReplicaClock));
                if (clocks.TryGetSingleton(out C3ReplicaClock clock) &&
                    clock.LatestServerTick + clock.TicksPerSecond >= timed.TimeLimitEndTick)
                    message = session.Text.Key("ui.match.time_up", "Time is up. Victory: %rule%.").Replace("%rule%",
                        session.Text.Translate(timed.Victory == C3VictoryRule.Territory
                            ? "@ui.match.victory_condition.territory" : "@ui.match.victory_condition.score")) +
                        "\n" + session.Text.Translate(message);
            }
            result = new C3ConfirmDialog(
                victory ? "@ui.match.victory" : "@ui.match.defeat",
                message,
                "@endgamestatistics.exittomenu", "@menu.btn.continue");
            // The paper's inset alone, as the rejoin paper: the confirmation
            // spacing leaves a wide band around the buttons.
            result.Q<C3Flex>("layout").Padding = new C3Insets(C3Space.Inset);
            if (client.CheatsEnabled)
            {
                var tag = new Label { name = "cheats" };
                tag.AddToClassList("c3-match-result-cheats");
                C3UiText.ApplyKey(tag, "ui.cheats.title", "Cheats", session.Text);
                result.Paper.Add(tag);
            }
            result.name = "match-result";
            result.AddToClassList("c3-match-result");
            // The original's end-game statistics offer it.
            if (SaveAccessOf(match) is C3SaveAccess.Local or C3SaveAccess.Remote)
                result.AddAction("@loadgame.savegame", () => OpenSaveGame());
            result.AddAction("@endgamestatistics.header", () =>
            {
                // Keep the result until the statistics have opened.
                OpenStatistics();
                if (statistics != null) CloseResult();
            });
            result.Confirmed += () =>
            {
                CloseResult();
                ReturnToMainMenu();
            };
            result.Cancelled += CloseResult;
            // Leaving is destructive: leftmost, with Continue the primary rightmost.
            result.ConfirmButton.parent.Insert(0, result.ConfirmButton);
            result.Open(controls);
            view.SetInputBlocked(true);
            result.schedule.Execute(() => result?.CancelButton.Focus()).ExecuteLater(1);
        }

        // The original offers Load Game in any match not played online, a
        // replay too; the editor has its own Open.
        private bool MayLoadOverMatch() => !session.MapEditor.IsOpen &&
            session.Match.Current is { IsLocalPlay: true } or ReplayMatch { IsLiveSpectator: false };

        // Load Game over the game menu: closing it goes back to the menu with
        // the match as it was; a file it starts leaves the match first as
        // Exit to Main Menu does, then starts from the main menu's Load Game.
        internal void OpenMatchLoad()
        {
            if (session.Flow.Transitioning || controls == null || view == null || MatchLoadOpen ||
                saveDialog != null || !MayLoadOverMatch()) return;
            C3Match? match = session.Match.Current;
            var browser = new C3LoadGameScreen(process, session.Text, gameRoot)
            {
                OffersStatistics = false,
                HeldPath = match is ReplayMatch replay ? replay.FilePath : match?.ReplayPath
            };
            browser.style.position = Position.Absolute;
            browser.style.left = browser.style.right = browser.style.top = browser.style.bottom = 0;
            browser.BackRequested += CloseMatchLoad;
            browser.ContinueRequested += (path, tick, asNewMatch) =>
                LoadOverMatch(browser, false, () => ContinueMatch(path, tick, asNewMatch));
            browser.WatchRequested += path => LoadOverMatch(browser, true, () => StartReplay(path));
            matchLoad = browser;
            HoldLocalMatch(browser);
            controls.Add(browser);
            view.SetInputBlocked(true);
        }

        // Whatever clears the screen for another takes it with the rest.
        private bool MatchLoadOpen => matchLoad?.panel != null;

        private void CloseMatchLoad()
        {
            matchLoad?.RemoveFromHierarchy();
            matchLoad = null;
            gameMenu?.FocusDefaultAction();
        }

        // The original asks before a file replaces a match, which is lost.
        // A replay is left as its Exit leaves it, without asking.
        private void LoadOverMatch(C3LoadGameScreen browser, bool replay, Action start)
        {
            if (session.Flow.Transitioning || browser != matchLoad) return;
            Action leave = () =>
            {
                CloseMatchLoad();
                ReturnToMainMenu(() =>
                {
                    OpenLoadGame();
                    start();
                });
            };
            if (session.Match.Current is ReplayMatch)
            {
                leave();
                return;
            }
            var dialog = new C3ConfirmDialog("@loadgame.loadgameapproveheader",
                replay ? "@loadgame.loadreplayapprove" : "@loadgame.loadgameapprove", "@btn.approve.yes", "@btn.approve.no")
            {
                name = "load-over-match"
            };
            dialog.Cancelled += () => dialog.RemoveFromHierarchy();
            dialog.Confirmed += () =>
            {
                dialog.RemoveFromHierarchy();
                leave();
            };
            dialog.Open(browser);
        }

        private C3SaveAccess SaveAccessOf(C3Match? match) => session.Saves.AccessOf(match);

        // Save Game's tooltip: why it is off, or that the server saves.
        internal static string? SaveHint(C3UiText text, C3SaveAccess access, C3Match? match) => access switch
        {
            C3SaveAccess.Remote => text.Key("ui.save.remote_hint",
                "The match server saves the match, then the save is downloaded to your saved games."),
            C3SaveAccess.NotHost => text.Key("ui.save.host_only", "Only the host can save this match."),
            C3SaveAccess.Nobody => text.Key("ui.save.nobody", "This match's rules let nobody download its save."),
            C3SaveAccess.AfterMatch => text.Key("ui.save.after_match",
                "The save can be downloaded once the match is decided."),
            C3SaveAccess.TeamOut => text.Key("ui.save.team_out", "The save can be downloaded once your team is out."),
            C3SaveAccess.None when match is ReplayMatch => text.Key("ui.save.replay", "A replay cannot be saved."),
            C3SaveAccess.None => text.Key("ui.save.not_recorded", "This match is not recorded, so it cannot be saved."),
            _ => null
        };

        // Save Game over the game menu or the result: the dialog names the
        // match, saved in its own file, or another file Save as copies it
        // to; the save carries a screenshot and the minimap. A match saved on
        // its server lands in the saves folder under the name. replay: Save
        // replay, which takes the replay alone from a match server.
        internal void OpenSaveGame(bool replay = false)
        {
            if (session.Flow.Transitioning || controls == null || view == null || saveDialog != null ||
                session.MapEditor.Busy) return;
            C3Match? match = session.Match.Current;
            C3SaveGameDialog dialog;
            // The editor saves its map in Edit; Play saves as a game through its replay.
            if (session.MapEditor.InEdit && session.MapEditor.Active is { } edited)
            {
                dialog = C3SaveGameDialog.ForMap(process, session.Text, edited.Name);
                dialog.Browser.DeleteMapAsync = session.MapEditor.DeleteMapAsync;
                dialog.SaveRequested += name => _ = SaveMapAsync(dialog, edited.Match, edited.Source, name);
            }
            else if (match?.ReplayPath is { } recording)
            {
                string current = session.Saves.NameOf(recording);
                dialog = new C3SaveGameDialog(process, session.Text,
                    current.Length != 0 ? current : System.IO.Path.GetFileNameWithoutExtension(recording), recording);
                dialog.SaveRequested += name => _ = SaveGameAsync(dialog, recording, name);
            }
            else if (match is RemoteClientMatch remote && SaveAccessOf(match) == C3SaveAccess.Remote)
            {
                dialog = new C3SaveGameDialog(process, session.Text, session.Saves.RemoteNameOf(match)
                    ?? DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture));
                dialog.SaveRequested += name => _ = SaveRemotelyAsync(dialog, remote, name, replay: replay);
            }
            else return;

            saveDialog = dialog;
            dialog.Dialog.Closed += () =>
            {
                if (saveDialog == dialog) ReleaseSaveDialog();
            };
            HoldLocalMatch(dialog.Dialog);
            dialog.Dialog.Show(controls);
            view.SetInputBlocked(true);
        }

        internal async Task SaveGameAsync(C3SaveGameDialog dialog, string recording, string name)
        {
            dialog.ShowSaving();
            try
            {
                await session.Saves.SaveAsync(recording, name, MatchHud());
                if (saveDialog != dialog) return;
                ReleaseSaveDialog();
            }
            catch (Exception exception) when (exception is System.IO.IOException or ArgumentException or
                UnauthorizedAccessException or System.IO.InvalidDataException)
            {
                Debug.LogException(exception);
                dialog.ShowFailure(exception.Message);
            }
        }

        // The server saves and sends the save. Save Game closes its dialog at
        // once: the save comes down with its progress on the HUD's notice
        // line while the match plays on, and only a failure leaves a notice.
        // Another Save Game meanwhile is refused on its dialog. watch: Watch
        // replay, which keeps the dialog with the progress and a failure, and
        // needs a save that holds a replay, which a server with captureReplay
        // off leaves out. Returns the save's path, or null when it failed.
        internal async Task<string?> SaveRemotelyAsync(C3SaveGameDialog dialog, RemoteClientMatch match, string name,
            bool watch = false, bool replay = false)
        {
            string busy = session.Text.Key("ui.save.busy",
                "The match server is still making another save. Try again in a moment.");
            if (session.Saves.SavingRemotely)
            {
                dialog.ShowFailure(busy);
                return null;
            }

            void Fail(string message)
            {
                if (watch) dialog.ShowFailure(message);
                else MatchHud()?.Notify(message, C3NotificationKind.Error);
            }

            if (watch) dialog.ShowSaving();
            else if (saveDialog == dialog) ReleaseSaveDialog();
            try
            {
                string saved = await session.Saves.SaveRemotelyAsync(match, name, MatchHud(), replay, remote =>
                {
                    if (watch && remote.Size > 0) dialog.ShowDownloading(remote.Received, remote.Size);
                    else if (!watch)
                        MatchHud()?.ShowProgress(remote.Size > 0
                            ? C3SaveGameDialog.DownloadingText(session.Text, remote.Received, remote.Size)
                            : session.Text.Key("text.saving", "Saving..."));
                });
                if (watch && !C3MatchContainer.ReadMeta(saved, out _).Has(C3ReplayFeed.Section))
                {
                    Fail(session.Text.Key("ui.statistics.watch_no_replay",
                        "The match is saved, but its server records no replay to watch."));
                    return null;
                }
                if (saveDialog == dialog) ReleaseSaveDialog();
                return saved;
            }
            catch (C3RemoteSaveException exception)
            {
                Debug.LogWarning($"C3 could not save the match on its server: {exception.Message}");
                Fail(exception.Failure switch
                {
                    C3RemoteSaveFailure.Refused => session.Text.Key("ui.save.refused",
                        "The match server refused: this match's rules do not let you download it."),
                    C3RemoteSaveFailure.NotWritten => session.Text.Key("ui.save.not_written",
                        "The match server could not write the save."),
                    C3RemoteSaveFailure.Busy => busy,
                    C3RemoteSaveFailure.NoAnswer => session.Text.Key("ui.save.no_answer",
                        "The match server did not answer the save."),
                    _ => session.Text.Key("ui.save.not_received", "The save could not be downloaded from the match server.")
                });
            }
            catch (Exception exception) when (exception is System.IO.IOException or ArgumentException or
                UnauthorizedAccessException or System.IO.InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
            {
                Debug.LogException(exception);
                Fail(exception.Message);
            }
            finally
            {
                if (!watch) MatchHud()?.ShowProgress(null);
            }

            return null;
        }

        // F5 moves its checkpoint with no dialog and no word on screen, as
        // the original.
        private void QuickSave()
        {
            if (session.Saves.QuickSaving || saveDialog != null ||
                session.Match.Current?.ReplayPath is not { } recording) return;
            session.Saves.QuickSave(MatchClient(), recording, MatchHud());
        }

        private void ReleaseSaveDialog()
        {
            if (saveDialog == null) return;
            C3SaveGameDialog dialog = saveDialog;
            saveDialog = null;
            dialog.Dialog.Close();
            if (gameMenu == null && result == null && statistics == null && session.Match.Current != null)
                view?.SetInputBlocked(false);
            menuOpenedFrame = Time.frameCount;
        }

        private C3ClientSession? StatisticsClient() =>
            session.Match.Current is ReplayMatch replay ? replay.Client : MatchClient();

        private bool MayOpenStatistics() =>
            session.Match.Current is ReplayMatch ||
            MatchClient() is { } client && (client.Players.IsSpectator || client.Players.Result != C3PlayerResult.Playing);

        internal void OpenStatistics()
        {
            if (session.Flow.Transitioning || controls == null || view == null || statistics != null || !MayOpenStatistics() ||
                StatisticsClient() is not { } client || client.Bootstrap is not { } bootstrap) return;
            C3Match? match = session.Match.Current;
            // The local recording names the start; a remote match has none.
            DateTime? date = null;
            if (match?.ReplayPath is { } recording)
            {
                try
                {
                    C3MatchMeta meta = C3MatchContainer.ReadMeta(recording, out _);
                    if (DateTime.TryParse(meta.date, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind, out DateTime started)) date = started;
                }
                catch (Exception exception) when (exception is System.IO.IOException or System.IO.InvalidDataException or
                    UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    Debug.LogWarning($"C3 shows the statistics without the match's start date: {exception.Message}");
                }
            }
            bool viewer = match is ReplayMatch || client.Players.IsSpectator;
            C3StatisticsReport? Read()
            {
                if (client.State == WorldSessionState.Disposed) return null;
                return C3StatisticsReports.FromMatch(process, session.Text, C3ClientReplicationReceiveSystem.StatisticsOf(client.World.EntityManager),
                    bootstrap.Blueprint.Participants, PlayerName, PlayerTooltip, client.Players.Results, client.PrimarySlot, viewer,
                    C3WorldCatalogAccess.Get(client.World.EntityManager), date,
                    participant => session.Text.BotLabel(client.Roster, participant.SlotId));
            }
            string PlayerName(WorldParticipant participant) =>
                session.Text.PlayerName(client.Roster, participant.SlotId, participant.DisplayName, process.Settings.Current);
            string? PlayerTooltip(WorldParticipant participant) =>
                session.Text.PlayerTooltip(client.Roster, participant.SlotId, participant.DisplayName, process.Settings.Current);
            C3SaveAccess access = SaveAccessOf(match);
            bool canSave = WatchReplayHint(session.Text, match, access) == null;
            string? replayHint = WatchReplayHint(session.Text, match, access, session.MapEditor.IsOpen);
            statistics = new C3StatisticsScreen(session.Text, Read, saveReplay: canSave, watchHint: replayHint);
            statistics.ReturnRequested += CloseStatistics;
            statistics.ExitRequested += () =>
            {
                CloseStatistics();
                ReturnToMainMenu();
            };
            statistics.SaveReplayRequested += () => OpenSaveGame(replay: true);
            statistics.WatchReplayRequested += WatchOwnReplay;
            // Over the match the world shows dimmed around the window and the
            // HUD stays under it, but for the chat, which works as in the match
            // from its layer over the window.
            VisualElement? chatLayer = null;
            if (MatchHud() is { } statisticsHud)
            {
                statistics.AddToClassList("c3-statistics-over-match");
                chatLayer = statisticsHud.ChatLayer;
                statistics.RegisterCallback<AttachToPanelEvent>(_ => statisticsHud.StatisticsOpen = true);
                statistics.RegisterCallback<DetachFromPanelEvent>(_ =>
                {
                    statisticsHud.StatisticsOpen = false;
                    // Clearing the controls takes the layer out of their
                    // children before its detach reaches here.
                    if (chatLayer?.parent is { } layerParent && layerParent.IndexOf(chatLayer) >= 0)
                        chatLayer.RemoveFromHierarchy();
                });
            }
            HoldLocalMatch(statistics);
            controls.Add(statistics);
            if (chatLayer != null) controls.Add(chatLayer);
            view.SetInputBlocked(true);
        }

        private void UseContent(C3WorldCatalogs catalogs) => UseContent(((C3ObjectCatalog)catalogs.Objects).Assets.Addons);

        private void UseContent(C3AddonSet addons)
        {
            session.Text.UseContent(addons);
            controls?.AssetProvider?.UseContent(addons);
        }

        internal void CloseStatistics()
        {
            if (statistics == null) return;
            statistics.RemoveFromHierarchy();
            statistics = null;
            if (saveDialog == null) view?.SetInputBlocked(false);
            menuOpenedFrame = Time.frameCount;
        }

        private void CloseResult()
        {
            if (result == null) return;
            result.RemoveFromHierarchy();
            result = null;
            if (statistics == null) view?.SetInputBlocked(false);
            menuOpenedFrame = Time.frameCount;
        }

        private void OpenSettings() => OpenSettings(null);

        // The editor's View > Debug (F3) and Bot debugger (Shift+F3): the
        // window its key toggles, on this game.
        private void OpenDebugWindow(C3DebugOverlay window)
        {
            window.Attach(session);
            window.Show();
        }

        // category: the page to open on, such as "general".
        private void OpenSettings(string? category)
        {
            // Settings cleared away with their screen never closed: they open again.
            if (settings is { Shown: false })
            {
                settings.Close();
                settings = null;
            }
            if (session.Flow.Transitioning || SettingsOpen || controls == null) return;
            C3ClientSession? matchClient = MatchClient();
            C3HostRoom? hosted = session.Match.Current == null ? hostRoom : null;
            C3JoinRoom? joined = session.Match.Current == null ? joinRoom : null;
            C3MatchSpeedSetting? speed = matchClient != null ? MatchSpeedSetting()
                : hosted != null ? hosted.SpeedSetting()
                : joined?.SpeedSetting();
            Action? unbindSpeed = null;
            if (speed != null)
            {
                if (matchClient != null)
                {
                    Action<float> onSpeed = _ => speed.NotifyChanged();
                    Action<C3SetSpeedRejectReason> onRejected = _ => speed.NotifyChanged();
                    Action onRoster = speed.NotifyChanged;
                    matchClient.Control.SpeedChanged += onSpeed;
                    matchClient.Control.SpeedRejected += onRejected;
                    matchClient.Players.RosterChanged += onRoster;
                    unbindSpeed = () =>
                    {
                        matchClient.Control.SpeedChanged -= onSpeed;
                        matchClient.Control.SpeedRejected -= onRejected;
                        matchClient.Players.RosterChanged -= onRoster;
                    };
                }
                else if (hosted != null)
                {
                    Action onRoom = speed.NotifyChanged;
                    hosted.RoomChanged += onRoom;
                    unbindSpeed = () => hosted.RoomChanged -= onRoom;
                }
                else if (joined != null)
                {
                    Action onRoom = speed.NotifyChanged;
                    joined.RoomShown += onRoom;
                    unbindSpeed = () => joined.RoomShown -= onRoom;
                }
            }
            // A restart mid-match would lose it: the new backend waits for the next start.
            settings = new C3SettingsModal(process, session.Text,
                session.Match.Current != null ? null : C3GraphicsBackends.Launcher(process.Config), speed);
            settings.Closed += () =>
            {
                unbindSpeed?.Invoke();
                settings = null;
                // The press that closed it does not open the game menu.
                menuOpenedFrame = Time.frameCount;
            };
            settings.Show(controls);
            if (category != null) settings.ShowCategory(category);
        }

        private void OpenAddons()
        {
            // An Addons window cleared away with its screen never closed: it opens again.
            if (addons is { Shown: false }) addons = null;
            if (session.Flow.Transitioning || SettingsOpen || controls == null) return;
            bool matchRunning = session.Match.Current != null;
            var local = new C3LocalAddonSource(process, session.Text, matchRunning);
            // A hosted room's addons are its own: the window follows them.
            C3JoinRoom? room = matchRunning ? null : joinRoom;
            C3RoomAddonSource? inRoom = room == null ? null
                : new C3RoomAddonSource(local, () => room.AddonsView, session.Text, () => process.Install.Addons,
                    process.Config.Server.HiddenAddons);
            addons = new C3AddonsModal(process, session.Text, inRoom ?? (IC3AddonSource)local);
            if (inRoom != null) room!.RoomShown += inRoom.Refresh;
            addons.Closed += () =>
            {
                if (inRoom != null) room!.RoomShown -= inRoom.Refresh;
                addons = null;
                // The press that closed it does not open the game menu.
                menuOpenedFrame = Time.frameCount;
            };
            addons.Show(controls);
        }

        // The profile's achievements, over the main menu.
        private void OpenAchievements()
        {
            if (achievementsWindow is { Shown: false }) achievementsWindow = null;
            if (session.Flow.Transitioning || SettingsOpen || controls == null) return;
            achievementsWindow = new C3AchievementsModal(session.Text, session.Text.Texts.Achievements,
                process.Achievements.ReadAll());
            achievementsWindow.Closed += () => achievementsWindow = null;
            achievementsWindow.Show(controls);
        }
    }
}
