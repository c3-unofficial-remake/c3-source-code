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
    // The editor's bar over the map its session has open (C3MapEditor):
    // Play, Pause and Stop, the map history, Save and the start views.
    public sealed partial class C3UIHost
    {
        private void OpenEditor()
        {
            if (session.Flow.Transitioning || lifetime == null || mainMenu == null) return;
            if (!System.IO.File.Exists(C3MapFiles.AutosavePath(process.UserData.Maps)))
            {
                mainMenu.SetBusy(true);
                OpenEditor(null, mainMenu);
                return;
            }
            // Edits a session left unsaved (a crash, or a quit without Save): restore them, or discard them.
            var offer = new C3ConfirmDialog("@ui.editor.autosave_title", "@ui.editor.autosave_message",
                "@ui.editor.autosave_restore", "@ui.settings.discard") { name = "editor-autosave" };
            void Open(string? path)
            {
                offer.RemoveFromHierarchy();
                if (path == null) C3MatchFiles.Delete(C3MapFiles.AutosavePath(process.UserData.Maps));
                mainMenu.SetBusy(true);
                OpenEditor(path, mainMenu);
            }
            offer.Confirmed += () => Open(C3MapFiles.AutosavePath(process.UserData.Maps));
            offer.Cancelled += () => Open(null);
            offer.Open(mainMenu);
        }

        // The empty Editor map, a new one from the generator (the bar's New
        // map), or the map at path to edit: a playable map, saved as a map by
        // Save Game (SaveMapAsync), an original .map (the bar's Open), or a
        // save, a new map without a name, so its first Save asks for one.
        // tick: a match file's checkpoint to open at, its latest without one.
        private void OpenEditor(string? path, VisualElement previousScreen, MapParameters? generate = null,
            bool unloadFirst = false, ulong? tick = null)
        {
            openCheatsOnStart = true;
            _ = LaunchAsync(session.MapEditor.Start(path, generate, unloadFirst, tick), previousScreen, lifetime!.Token);
        }

        // A map opened: the bar follows its Play and its timeline.
        private void OnEditorOpened()
        {
            session.MapEditor.Play!.Changed += OnEditorModeChanged;
            session.MapEditor.Play.Forked += OnHistoryForked;
            if (session.MapEditor.Open?.Match.Presentation is { } presentation)
                presentation.TimelineRestarted += ResetEditorTimeline;
            OnEditorModeChanged();
        }

        private void OnEditorClosing()
        {
            if (cameras != null && cameras.Document == session.MapEditor.Recorder) CloseCameras();
            if (session.MapEditor.Play?.Watched is { } watched && spectatorControls?.Replay == watched)
                ReleaseSpectatorControls();
            if (session.MapEditor.Open?.Match.Presentation is { } presentation)
                presentation.TimelineRestarted -= ResetEditorTimeline;
            if (session.MapEditor.Play is { } play)
            {
                play.Changed -= OnEditorModeChanged;
                play.Forked -= OnHistoryForked;
            }
        }

        private void ReleaseEditor() => session.MapEditor.Release();

        private void OnEditorModeChanged()
        {
            if (session.MapEditor.Play == null) return;
            bool busy = session.MapEditor.Busy;
            CheatsBar?.SetEnabled(!busy);
            CheatsPlayers?.SetEnabled(!busy);
            bool watching = session.MapEditor.Watching;
            CheatsBar?.ShowPlaying(session.MapEditor.IsOpen && !session.MapEditor.InEdit, session.MapEditor.Paused, watching);
            ShowEditorReplay();
            // The replay's controls bring their own players' window.
            if (CheatsPlayers != null && CheatsBar != null)
                CheatsPlayers.style.display = !watching && CheatsBar.Players.Checked ? DisplayStyle.Flex : DisplayStyle.None;
            ShowHistory();
            ShowEditorToolsAvailable();
        }

        private void ResetEditorTimeline()
        {
            CloseResult();
            resultShownFor = null;
            resultShownVictory = false;
            CloseStatistics();
        }

        // Play: a run from the editor's world, or on from a pause; from an
        // earlier entry of the history it ends the line there first.
        private void PlayEditor()
        {
            if (!session.MapEditor.InEdit || session.Flow.Transitioning || lifetime == null ||
                session.MapEditor.Play is not { } play) return;
            if (play.History.Later.Count != 0)
            {
                EndHistoryAtOpen(play, leave: false, PlayEditor, null);
                return;
            }
            try
            {
                play.BeginPlay(session.MapEditor.Bots);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                var failure = new C3ConfirmDialog(session.Text.Key("ui.editor.play_failed", "Could not start Play"),
                    session.Text.Key("ui.editor.play_failed_message", "The map is still in Edit. Close this message to continue editing.") +
                    "\n\n" + exception.Message, "@menu.btn.continue", "@menu.btn.continue");
                failure.ConfirmButton.style.display = DisplayStyle.None;
                failure.Cancelled += () => failure.RemoveFromHierarchy();
                failure.Open(CheatsBar!);
            }
        }

        // Pause: the run holds in Edit, the history records its world.
        private void PauseEditor()
        {
            if (session.MapEditor.InPlay && session.MapEditor.Play is { } play) _ = EndPlayAsync(play, play.PauseAsync);
        }

        // Stop: the world from before the run comes back; watching, back to Edit.
        private void StopEditor()
        {
            if (session.MapEditor.Watching && session.MapEditor.Play is { } watching)
            {
                LeaveWatch(watching);
                return;
            }
            if ((session.MapEditor.InPlay || session.MapEditor.Paused) && session.MapEditor.Play is { } play)
                _ = EndPlayAsync(play, play.StopAsync);
        }

        private void ShowEditorReplay()
        {
            if (session.MapEditor.Play is not { } play) return;
            bool watching = session.MapEditor.Watching;
            bool editing = session.MapEditor.InEdit;
            bool windowVisible = watching && spectatorControls is { ReplayWindowVisible: true };
            CheatsBar?.ShowReplay(watching, windowVisible,
                editing && play.Replay is { Empty: false, Failure: null },
                (editing || watching) && session.MapEditor.Recorder != null);
        }

        private void WatchEditorReplay()
        {
            if (session.MapEditor.Match == null || session.MapEditor.Play is not { } play) return;
            if (play.Mode == C3EditorPlayMode.Watching)
            {
                if (spectatorControls is { ReplayWindowVisible: false } controls)
                {
                    controls.ShowReplayWindow();
                    ShowEditorReplay();
                    return;
                }
                LeaveWatch(play);
                return;
            }
            if (play.Mode != C3EditorPlayMode.Edit) return;
            _ = WatchEditorReplayAsync(play);
        }

        private void LeaveWatch(C3EditorPlayController play)
        {
            bool dirty = session.MapEditor.Unsaved;
            if (session.MapEditor.MatchFile is { } file && play.Checkpoint is { } at && CheatsBar != null &&
                (dirty || at != play.Replay?.From))
                OfferEditAtCheckpoint(play, file, at, dirty);
            else _ = EndWatchAsync(play);
        }

        private Task EndWatchAsync(C3EditorPlayController play)
        {
            ReleaseSpectatorControls();
            return EndPlayAsync(play, play.EndWatchAsync);
        }

        private C3ConfirmDialog? editAtCheckpoint;

        // Leaving a match file's replay: Edit as it was, or the map opened
        // again from the file at the checkpoint, as Open opens it at one,
        // which drops what this session edited. Destructive left, Cancel
        // watching on, the safe choice rightmost.
        private void OfferEditAtCheckpoint(C3EditorPlayController play, string file, ulong tick, bool dirty)
        {
            // A paper something else took away (the bar closing) offers again.
            if (editAtCheckpoint?.panel != null) return;
            TimeSpan time = TimeSpan.FromSeconds((double)tick / Math.Max(1, (int)play.Watched!.TicksPerSecond));
            string at = $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}";
            string message = dirty
                ? session.Text.Key("ui.editor.watch_leave_message",
                    "Edit the map as it was before Watch, or open the match again at its checkpoint at %time%. Opening the checkpoint drops this session's edits.")
                : session.Text.Key("ui.editor.watch_leave_clean",
                    "Return to the map you were editing, or open the match at its checkpoint at %time%.");
            editAtCheckpoint = new C3ConfirmDialog(session.Text.Key("ui.editor.watch_leave", "Back to Edit"),
                message.Replace("%time%", at),
                "@ui.editor.watch_leave", "@btn.cancel") { name = "editor-watch-leave" };
            void Close()
            {
                editAtCheckpoint?.RemoveFromHierarchy();
                editAtCheckpoint = null;
            }
            editAtCheckpoint.AddAction("@ui.editor.watch_checkpoint", () =>
            {
                Close();
                if (session.MapEditor.Play != play || play.Mode != C3EditorPlayMode.Watching || session.Flow.Transitioning ||
                    lifetime == null || mainMenu == null || controls == null) return;
                ReleaseSpectatorControls();
                ReopenEditor(file, null, tick);
            }).name = "editor-watch-checkpoint";
            editAtCheckpoint.Confirmed += () =>
            {
                Close();
                if (session.MapEditor.Play == play && play.Mode == C3EditorPlayMode.Watching) _ = EndWatchAsync(play);
            };
            editAtCheckpoint.Cancelled += Close;
            editAtCheckpoint.Open(CheatsBar!);
        }

        // The video recorder needs the replay's timeline to open.
        private async Task WatchEditorReplayThen(Action open)
        {
            if (session.MapEditor.Match == null || session.MapEditor.Play is not { } play) return;
            if (play.Mode == C3EditorPlayMode.Edit) await WatchEditorReplayAsync(play);
            // The replay's controls come with the next frames' update.
            for (int frame = 0; frame < 120 && play.Watched != null && spectatorControls?.Replay != play.Watched; frame++)
                await Awaitable.NextFrameAsync();
            if (play.Watched != null && spectatorControls?.Replay == play.Watched) open();
        }

        private async Task WatchEditorReplayAsync(C3EditorPlayController play)
        {
            try { await play.WatchAsync(process.UserData.Working); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Debug.LogException(exception);
                if (session.MapEditor.Play != play) return;
                // Back in Edit: the editor goes on. Left between, it ends as
                // a failed Stop does.
                if (play.Mode == C3EditorPlayMode.Edit) ShowEditorReplayFailure(exception);
                else if (lifetime != null && !lifetime.IsCancellationRequested)
                {
                    LeaveScenario();
                    await ReturnToMainMenuAsync(lifetime.Token);
                    mainMenu?.ShowLaunchFailure(exception.Message);
                }
            }
        }

        private void ShowEditorReplayFailure(Exception exception)
        {
            if (CheatsBar == null) return;
            var failure = new C3ConfirmDialog(session.Text.Key("ui.editor.replay_failed", "The replay could not start"),
                exception.Message, "@menu.btn.continue", "@menu.btn.continue");
            failure.ConfirmButton.style.display = DisplayStyle.None;
            failure.Cancelled += () => failure.RemoveFromHierarchy();
            failure.Open(CheatsBar);
        }

        // Pins the open entry of the history, or takes its pin away.
        private void PinHistory()
        {
            if (session.MapEditor.InEdit && session.MapEditor.Play is { History: { OpenKey: { } open } } play)
            {
                _ = play.TogglePinAsync(open);
                ShowHistory();
            }
        }

        private C3ConfirmDialog? historyFork;

        private string HistoryEditText(int number) =>
            string.Format(CultureInfo.CurrentCulture, session.Text.Key("ui.editor.history_edit", "Edit {0}"), number);

        // To the tenth: pauses of one run a moment apart read apart.
        private string HistoryPauseText(int number, double seconds)
        {
            int tenths = (int)(seconds * 10);
            return string.Format(CultureInfo.CurrentCulture, session.Text.Key("ui.editor.history_play", "Play {0} · {1}"),
                number, $"{tenths / 600}:{tenths / 10 % 60:00}.{tenths % 10}");
        }

        // Each entry's text, ★ before a pinned one: edit states numbered,
        // and pauses by their Play, which the pauses straight after one
        // another share (a run paused and played on).
        private List<string> HistoryTexts(C3EditorHistory history)
        {
            var texts = new List<string>();
            int edits = 0, plays = 0;
            C3EditorHistory.Entry? previous = null;
            foreach (C3EditorHistory.Entry entry in history.Entries)
            {
                if (entry.Pause && previous is not { Pause: true }) plays++;
                string text = entry.Pause ? HistoryPauseText(plays, entry.Seconds) : HistoryEditText(++edits);
                texts.Add(entry.Pinned ? "★ " + text : text);
                previous = entry;
            }
            return texts;
        }

        // The bar's select: the line's entries, and the head past them
        // while it is open.
        private void ShowHistory()
        {
            if (CheatsBar == null || !session.MapEditor.IsOpen || session.MapEditor.Play is not { } play) return;
            C3EditorHistory history = play.History;
            List<string> texts = HistoryTexts(history);
            var items = history.Entries.Select((entry, index) => (Key(entry.Key), texts[index])).ToList();
            if (history.AtHead) items.Add((HistoryHead, HistoryEditText(history.Entries.Count(entry => !entry.Pause) + 1)));
            CheatsBar.ShowHistory(items, history.OpenKey is { } open ? Key(open) : HistoryHead);
            CheatsBar.ClearHistory.SetEnabled(session.MapEditor.InEdit && !session.MapEditor.Paused &&
                history.Entries.Any(entry => entry.Pause));
            CheatsBar.Pin.SetEnabled(session.MapEditor.InEdit && !history.AtHead);
            CheatsBar.Pin.Checked = !history.AtHead && history.Entries[history.Open].Pinned;

            static string Key(ulong key) => key.ToString(CultureInfo.InvariantCulture);
        }

        private const string HistoryHead = "head";

        private void PickHistory(string key)
        {
            if (!session.MapEditor.InEdit || session.MapEditor.Play is not { } play || key == HistoryHead ||
                !ulong.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out ulong picked) ||
                picked == play.History.OpenKey)
            {
                ShowHistory();
                return;
            }
            _ = OpenHistoryAsync(play, picked);
        }

        private Task OpenHistoryAsync(C3EditorPlayController play, ulong key) =>
            RunEditorTransitionAsync(play, () => play.OpenAsync(key), ShowHistory);

        // The line ends at the open entry (C3EditorPlayController.Forked):
        // with entries after it, the paper asks first, and Cancel opens it
        // again as it was.
        private void OnHistoryForked()
        {
            if (session.MapEditor.Play is not { } play || historyFork != null) return;
            ulong open = play.History.OpenKey!.Value;
            EndHistoryAtOpen(play, leave: true, null, () => _ = OpenHistoryAsync(play, open));
        }

        // Drops the entries after the open one, then runs next; leave: the
        // world is edited past it, the head. With entries after it, the
        // paper lists each that goes and asks first.
        private void EndHistoryAtOpen(C3EditorPlayController play, bool leave, Action? next, Action? cancelled)
        {
            C3EditorHistory history = play.History;
            void End()
            {
                _ = history.DropLaterAsync();
                if (leave) history.Leave();
                ShowHistory();
                next?.Invoke();
            }
            if (history.Later.Count == 0 || CheatsBar == null)
            {
                End();
                return;
            }
            List<string> lines = HistoryTexts(history).Skip(history.Open + 1).ToList();
            historyFork = new C3ConfirmDialog(session.Text.Key("ui.editor.history", "Map history"),
                session.Text.Key("ui.editor.history_drop", "Editing this snapshot drops these later ones:") + "\n" +
                string.Join("\n", lines), "@menu.btn.continue", "@btn.cancel") { name = "editor-history-fork" };
            historyFork.ConfirmButton.style.display = DisplayStyle.None;
            historyFork.AddAction(session.Text.Key("ui.editor.history_drop_later", "Drop"), () =>
            {
                Close();
                End();
            }).name = "editor-history-drop";
            historyFork.Cancelled += () =>
            {
                Close();
                cancelled?.Invoke();
            };
            historyFork.Open(CheatsBar);

            void Close()
            {
                historyFork?.RemoveFromHierarchy();
                historyFork = null;
            }
        }

        // Clear play history: the pauses go; an open one gives way to the
        // edit state before it, opened as it was.
        private void ClearPlayHistory()
        {
            if (!session.MapEditor.InEdit || session.MapEditor.Paused || session.MapEditor.Play is not { } play) return;
            bool pauseOpen = !play.History.AtHead && play.History.Entries[play.History.Open].Pause;
            _ = play.History.ClearPausesAsync();
            if (pauseOpen && play.History.OpenKey is { } edit) _ = OpenHistoryAsync(play, edit);
            ShowHistory();
        }

        private Task EndPlayAsync(C3EditorPlayController play, Func<Task> end) =>
            RunEditorTransitionAsync(play, end);

        private async Task RunEditorTransitionAsync(C3EditorPlayController play, Func<Task> transition, Action? recovered = null)
        {
            try { await transition(); }
            catch (OperationCanceledException) when (play.IsDisposed) { }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (session.MapEditor.Play != play || lifetime == null || lifetime.IsCancellationRequested) return;
                Debug.LogException(exception);
                if (play.IsFailed)
                {
                    LeaveScenario();
                    await ReturnToMainMenuAsync(lifetime.Token);
                    mainMenu?.ShowLaunchFailure(exception.Message);
                }
                else recovered?.Invoke();
            }
        }

        // Save Game in the editor: the match's world as a map, whatever it
        // holds; a match from it checks its starts (C3MapFiles.Playable).
        // Without a dialog (the bar's Save), a failure opens the dialog to show it.
        private async Task SaveMapAsync(C3SaveGameDialog? dialog, OfflineMatch match, IWorldSource source, string name, string? path = null)
        {
            void Fail(string message)
            {
                if (dialog == null)
                {
                    OpenSaveGame();
                    dialog = saveDialog;
                }
                dialog?.ShowFailure(message);
            }
            dialog?.ShowSaving();
            try
            {
                await session.MapEditor.SaveAsync(match, source, name,
                    Camera.main is { } camera ? C3PresentationAttachment.PlayerCamera(camera) : null, MatchHud(), path);
                if (dialog != null && saveDialog == dialog) ReleaseSaveDialog();
            }
            catch (Exception exception) when (exception is System.IO.IOException or ArgumentException or
                UnauthorizedAccessException or System.IO.InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
            {
                Debug.LogException(exception);
                Fail(exception.Message);
            }
        }

        private void OfferWorking(string path)
        {
            if (CheatsBar == null || session.MapEditor.Play is not { } play) return;
            var offer = new C3ConfirmDialog("@ui.editor.autosave_title", "@ui.editor.autosave_message",
                "@ui.editor.autosave_restore", "@ui.settings.discard") { name = "editor-working" };
            offer.Confirmed += () =>
            {
                offer.RemoveFromHierarchy();
                _ = RestoreWorkingAsync(play, path);
            };
            offer.Cancelled += () =>
            {
                offer.RemoveFromHierarchy();
                session.MapEditor.DropWorking(path);
            };
            offer.Open(CheatsBar);
        }

        private Task RestoreWorkingAsync(C3EditorPlayController play, string path) =>
            RunEditorTransitionAsync(play, () => session.MapEditor.RestoreWorkingAsync(play, path));

        // View's start views, from the camera as it stands.
        private void SetStartView(C3StartView which)
        {
            if (session.MapEditor.Active is not { } active || Camera.main is not { } camera) return;
            uint side = active.Match.Client.PrimarySlot.Value;
            session.MapEditor.EditViews(views =>
            {
                switch (which)
                {
                    case C3StartView.Spectators: views.Spectator = C3PresentationAttachment.PlayerCamera(camera); break;
                    case C3StartView.Side: views.Sides[side] = C3PresentationAttachment.PlayerCamera(camera); break;
                    default: views.Sides.Remove(side); break;
                }
            });
        }

        // The bar's Save: a map with its own file saves into it; a new one
        // opens Save as's dialog.
        internal void SaveMap()
        {
            if (session.Flow.Transitioning || saveDialog != null || session.MapEditor.IsOpen && !session.MapEditor.InEdit) return;
            if (session.MapEditor.Active is { } edited && session.MapEditor.SavedMapPath is { } path && System.IO.File.Exists(path))
                _ = SaveMapAsync(null, edited.Match, edited.Source, edited.Name, path);
            else OpenSaveGame();
        }

        private async Task SaveEditorAsAsync()
        {
            if (session.MapEditor.Watching && session.MapEditor.Play is { } play)
            {
                await EndWatchAsync(play);
                if (session.MapEditor.Play != play || !session.MapEditor.InEdit) return;
            }
            OpenSaveGame();
        }

        // The editor's Open: Load Game's saves and maps over the match, each
        // opened in the editor in place of the map edited.
        private void OpenEditorLoad()
        {
            if (controls == null || view == null || controls.Q<C3LoadGameScreen>() != null) return;
            var browser = new C3LoadGameScreen(process, session.Text, gameRoot, C3LoadGameMode.Edit);
            browser.DeleteMapAsync = session.MapEditor.DeleteMapAsync;
            browser.style.position = Position.Absolute;
            browser.style.left = browser.style.right = browser.style.top = browser.style.bottom = 0;
            browser.BackRequested += () =>
            {
                browser.RemoveFromHierarchy();
                view.SetInputBlocked(false);
            };
            // A save or map asks for the addons it lacks first (OpenFileAsync);
            // a match file opens at the checkpoint the screen shows.
            browser.LoadRequested += path =>
            {
                ulong? tick = browser.SelectedCheckpoint?.Tick;
                _ = OpenFileAsync(path, browser, () =>
                {
                    LeaveEditor(browser, () => ReopenEditor(path, null, tick));
                    return Task.CompletedTask;
                });
            };
            controls.Add(browser);
            view.SetInputBlocked(true);
        }

        // Leaving the map always asks for confirmation.
        private void LeaveEditor(VisualElement over, Action leave)
        {
            var dialog = new C3ConfirmDialog("@ui.editor.discard", "@ui.editor.discard_message", "@ui.settings.discard", "@btn.cancel")
                { name = "editor-discard" };
            dialog.Cancelled += () => dialog.RemoveFromHierarchy();
            dialog.Confirmed += () =>
            {
                dialog.RemoveFromHierarchy();
                LeaveScenario();
                leave();
            };
            dialog.Open(over);
        }

        // Straight from the map edited to the next: the next launch's loading
        // screen comes up first and the map edited unloads under it, so the
        // main menu never shows between them.
        private void ReopenEditor(string? path, MapParameters? generate, ulong? tick = null)
        {
            if (session.Flow.Transitioning || lifetime == null || mainMenu == null || controls == null) return;
            ReleaseEditor();
            CloseCheats();
            controls.Clear();
            gameMenu = null;
            result = null;
            statistics = null;
            OpenEditor(path, mainMenu, generate, unloadFirst: true, tick);
        }

        // The bar's readings (C3CheatsBar.ShowStatus); the tool only in Edit.
        private void ShowEditorStatus(C3ClientSession client)
        {
            UnitControlView? hud = MatchHud();
            string tool = ScenarioReading() is { } scenario ? scenario
                : !session.MapEditor.InEdit ? string.Empty
                : client.Editing.PlacingStart is { } side
                    ? session.Text.Key("ui.editor.start_markers", "Start markers") + " · " +
                      session.Text.PlayerName(client.Roster, side, CheatSides(client).FirstOrDefault(each => each.SlotId == side)?.DisplayName ?? string.Empty,
                          process.Settings.Current)
                : focusedToolWindow != null && focusedToolWindow == CheatsTerrain
                    ? session.Text.Key("ui.cheats.terrain", "Terrain") + " · " + C3TerrainPage.ModeName(session.Text, terrainMode)
                : focusedToolWindow != null && focusedToolWindow == CheatsScenery ? session.Text.Key("ui.cheats.scenery", "Scenery")
                : focusedToolWindow != null && focusedToolWindow == CheatsTemplates
                    ? session.Text.Key("ui.cheats.templates", "Landscape templates")
                : focusedToolWindow != null && focusedToolWindow == CheatsPanel ? session.Text.Key("ui.cheats.palette", "Palette")
                : session.Text.Key("ui.editor.select", "Select");
            WorldTerrainBlueprint terrain = client.Bootstrap!.Blueprint.Terrain;
            string name = session.MapEditor.Open is { Name: { Length: > 0 } named } ? named : session.Text.Key("ui.editor.untitled", "Untitled");
            if (session.MapEditor.Unsaved) name += " ●";
            string map = name + "   " + terrain.NavigationWidth.ToString(CultureInfo.InvariantCulture) + "×" +
                terrain.NavigationHeight.ToString(CultureInfo.InvariantCulture);
            string pointer = string.Empty;
            if (hud?.EditorPointer?.Invoke() is { } at)
            {
                using EntityQuery maps = client.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3Navigation.C3NavigationMap>());
                if (maps.TryGetSingleton(out C3Navigation.C3NavigationMap navigation) &&
                    C3Navigation.C3NavigationMapQueries.TryWorldToCell(ref navigation.Blob.Value, at, out C3Navigation.C3NavigationCell cell))
                    pointer = string.Format(CultureInfo.CurrentCulture, session.Text.Key("ui.editor.pointer", "Cell {0}, {1} · height {2:0.0}"),
                        cell.Column, cell.Row, at.y);
            }
            int count = (hud?.EditorSelection?.Invoke().Count ?? 0) + (hud?.EditorStartSelection?.Invoke().Count ?? 0);
            string selected = count == 0 || !session.MapEditor.InEdit ? string.Empty
                : string.Format(CultureInfo.CurrentCulture, session.Text.Key("ui.editor.selected", "{0} selected"), count);
            CheatsBar?.ShowStatus(tool, map, pointer, selected);
        }
    }
}
