// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Threading.Tasks;
using C3Scripting;
using C3UI.Screens.Menu;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // Where a scenario goes back to once it ends or stops: nowhere (the
    // map editor's, a test's), the main menu (the one the game was started
    // with), or the map editor, at a map (null: an empty one).
    internal abstract class C3ScenarioOrigin
    {
        internal sealed class Nowhere : C3ScenarioOrigin { }
        internal sealed class MainMenu : C3ScenarioOrigin { }

        internal sealed class Editor : C3ScenarioOrigin
        {
            public Editor(string? map) => Map = map;
            public string? Map { get; }
        }
    }

    public sealed partial class C3UIHost
    {
        // The scenario playing, if any.
        internal C3ScenarioPlayer? Scenario { get; private set; }
        private C3ScenarioOrigin scenarioOrigin = new C3ScenarioOrigin.Nowhere();

        // Why a scenario cannot play now: the match shows a server that runs
        // elsewhere; null when it can.
        internal string? ScenarioRefusal => session.Match.Current is RemoteClientMatch or ServerProcessMatch
            ? session.Text.Key("ui.scenario.refused", "A scenario plays only where the match's server runs in this game.")
            : null;

        // Plays a scenario script (the editor's Scenarios, a .luau file the
        // game was started with): any playing before stops. It goes back to
        // origin once it ends or stops.
        internal void PlayScenario(string file, Action<string>? answer, Action<string>? fail, C3ScenarioOrigin? origin = null)
        {
            if (ScenarioRefusal is { } refused)
            {
                fail?.Invoke(refused);
                return;
            }
            // The one the game was started with plays as the editor's Scenarios
            // play one, on the editor's world, its bar out of sight.
            if (origin is C3ScenarioOrigin.MainMenu)
            {
                _ = PlayStartedWithAsync(file, answer, fail);
                return;
            }
            Stop(Scenario);
            scenarioOrigin = origin ?? new C3ScenarioOrigin.Nowhere();
            Scenario = C3ScenarioPlayer.Start(this, file, answer, fail);
        }

        private async Task PlayStartedWithAsync(string file, Action<string>? answer, Action<string>? fail)
        {
            if (session.MapEditor.Match == null)
            {
                if (lifetime == null || mainMenu == null) return;
                OpenEditor(null, mainMenu);
                // The startup's one try: an editor the player opens later plays nothing.
                await UnityEngine.Awaitable.NextFrameAsync();
                while (session.Flow.Transitioning || session.MapEditor.Match != null && CheatsBar == null)
                {
                    if (lifetime.IsCancellationRequested) return;
                    await UnityEngine.Awaitable.NextFrameAsync();
                }
                if (session.MapEditor.Match == null || CheatsBar == null)
                {
                    fail?.Invoke(session.Text.Key("ui.scenario.no_editor", "The map editor did not open."));
                    return;
                }
            }
            PlayScenarioFromEditor(file, answer, fail, pausesOnError: false);
            scenarioOrigin = new C3ScenarioOrigin.MainMenu();
            if (CheatsBar != null) CheatsBar.style.display = DisplayStyle.None;
        }

        // The editor's Scenarios: the script runs on the world open, which
        // it leaves as it is when it ends or stops; the editor bar drives it
        // meanwhile. answer, fail: a test's.
        internal void PlayScenarioFromEditor(string file, Action<string>? answer = null, Action<string>? fail = null,
            bool pausesOnError = true)
        {
            if (session.MapEditor.Match is not { } match) return;
            float preview = Scenario?.Preview ?? 1f;
            Stop(Scenario);
            scenarioOrigin = new C3ScenarioOrigin.Nowhere();
            Scenario = C3ScenarioPlayer.Start(this, file, answer, why =>
            {
                // A failed script holds the editor now, before the next status refresh.
                if (session.MapEditor.Match is { } current) ShowEditorStatus(current.Client);
                ShowEditorScenarioFailure(why);
                fail?.Invoke(why);
            }, match, pausesOnError);
            Scenario.SetPreview(preview);
        }

        // Plays the scenario again on the world as it stands, from the top
        // as its file says now.
        private void RestartScenario()
        {
            if (Scenario is not { } playing || playing.File.Length == 0) return;
            PlayScenarioFromEditor(playing.File);
        }

        internal void StopScenario()
        {
            if (Stop(Scenario)) Return();
        }

        // Stops the scenario playing without going back where it started:
        // the player is leaving for somewhere else.
        private void LeaveScenario()
        {
            Stop(Scenario);
            scenarioOrigin = new C3ScenarioOrigin.Nowhere();
        }

        private bool Stop(C3ScenarioPlayer? playing)
        {
            CloseScenarioFailure();
            Scenario = null;
            playing?.Dispose();
            return playing != null;
        }

        // The editor bar's Scenario menu and reading follow the scenario playing.
        private void ShowScenarioBar()
        {
            if (CheatsBar is not { } bar) return;
            C3ScenarioPlayer? playing = scenarioOrigin is C3ScenarioOrigin.Nowhere ? Scenario : null;
            bar.ShowScenario(playing != null, playing?.Paused == true, playing?.Changed == true, playing?.Failure, playing?.Preview ?? 1f);
            // The editor's tool windows stay out of the scenario's frame.
            if (playing == null) return;
            if (CheatsPanel != null) ClosePalette();
            if (CheatsPlayers != null) CheatsPlayers.style.display = DisplayStyle.None;
        }

        // What the editor bar reads while a scenario plays: its name, or the
        // error that holds it; null while none plays.
        // A failure reads by its message alone; its stack is the notice's (ShowEditorScenarioFailure).
        private string? ScenarioReading() => Scenario is { } playing && scenarioOrigin is C3ScenarioOrigin.Nowhere
            ? playing.Failure?.Split('\n')[0] ?? (Path.GetFileNameWithoutExtension(playing.File) +
                (playing.Paused ? " · " + session.Text.Key("text.pause", "Pause") : string.Empty))
            : null;

        // The editor bar's Scenario menu, wired once as the bar opens.
        private void WireScenarioMenu(C3CheatsBar bar)
        {
            bar.ScenarioPause.clicked += () => Scenario?.SetPaused(true);
            bar.ScenarioResume.clicked += () =>
            {
                if (Scenario?.Failure != null) Scenario.Resume();
                else Scenario?.SetPaused(false);
            };
            bar.ScenarioRestart.clicked += RestartScenario;
            bar.ScenarioSpeedRequested += speed => Scenario?.SetPreview(speed);
            bar.ScenarioCopyCamera.clicked += () =>
            {
                if (Scenario?.CameraLine() is not { } line) return;
                GUIUtility.systemCopyBuffer = line;
                MatchHud()?.Notify(line, C3NotificationKind.Notice);
            };
            bar.ScenarioStop.clicked += StopScenario;
        }

        internal void ScenarioEnded(C3ScenarioPlayer ended)
        {
            if (Scenario != ended) return;
            CloseScenarioFailure();
            Scenario = null;
            Return();
        }

        // Back where the scenario was started from: never a match left playing with nobody driving it.
        private void Return()
        {
            C3ScenarioOrigin origin = scenarioOrigin;
            scenarioOrigin = new C3ScenarioOrigin.Nowhere();
            switch (origin)
            {
                case C3ScenarioOrigin.Editor editor:
                    ReopenEditor(editor.Map, null);
                    break;
                case C3ScenarioOrigin.MainMenu when session.Match.Current != null:
                    ReturnToMainMenu();
                    break;
            }
        }

        // Why the scenario the game was started with failed, over the main
        // menu once it shows again.
        internal async void ShowScenarioFailure(string why)
        {
            Debug.LogError("C3 scenario failed: " + why);
            while (lifetime is { IsCancellationRequested: false } && (session.Flow.Transitioning || session.Match.Current != null))
                await UnityEngine.Awaitable.NextFrameAsync();
            if (lifetime is not { IsCancellationRequested: false } || mainMenu == null) return;
            var failure = new C3ConfirmDialog(session.Text.Key("ui.scenario.failed", "The scenario stopped"), why,
                "@menu.btn.continue", "@menu.btn.continue");
            failure.ConfirmButton.style.display = DisplayStyle.None;
            failure.Cancelled += () => failure.RemoveFromHierarchy();
            failure.Open(mainMenu);
        }

        private C3ConfirmDialog? scenarioFailure;

        // A scenario's error over the map editor: its message, then the
        // script's stack. Stop ends the run where it stopped; Keep leaves
        // it held for the bar's Resume, Restart or Stop.
        private void ShowEditorScenarioFailure(string why)
        {
            CloseScenarioFailure();
            if (controls == null) return;
            var notice = new C3ConfirmDialog(session.Text.Key("ui.scenario.failed", "The scenario stopped"), why,
                "@ui.editor.stop", "@ui.scenario.keep") { name = "editor-scenario-failure" };
            notice.Confirmed += StopScenario;
            notice.Cancelled += CloseScenarioFailure;
            scenarioFailure = notice;
            notice.Open(controls);
        }

        private void CloseScenarioFailure()
        {
            scenarioFailure?.RemoveFromHierarchy();
            scenarioFailure = null;
        }

        // The editor's Scenarios menu: the user's scripts folder's and the
        // game's examples as one tree (C3ScenarioPlayer.Listed).
        private System.Collections.Generic.IReadOnlyList<(string Folder, string Name, string Path)> ScenarioList() =>
            C3ScenarioPlayer.Listed(process.UserData.Scripts);

        // A folder's scenarios from the editor, each once the one before
        // ended well; a failure stops there and shows as one played alone.
        internal async void PlayScenariosFromEditor(System.Collections.Generic.IReadOnlyList<string> files, int from = 0)
        {
            if (from >= files.Count) return;
            // The one before has ended; the next starts once it is gone.
            if (from > 0) await UnityEngine.Awaitable.NextFrameAsync();
            PlayScenarioFromEditor(files[from], _ => PlayScenariosFromEditor(files, from + 1));
        }

        // A scenario's map on the map editor's world, generated as the
        // editor's New map makes one, without its question: answers the
        // editor's match once it shows.
        internal async Task<OfflineMatch> ApplyScenarioMapAsync(C3MapGenerator.MapParameters generate)
        {
            OfflineMatch? before = session.MapEditor.Match;
            ReopenEditor(null, generate);
            if (!session.Flow.Transitioning) throw new InvalidOperationException("The map editor cannot take a new map now.");
            while (session.Flow.Transitioning || session.MapEditor.Match is not { } opened || opened == before)
            {
                if (lifetime is not { IsCancellationRequested: false }) throw new InvalidOperationException("The menu is not open.");
                // The editor gave up on the map (its generator failed or is missing) and closed.
                if (!session.Flow.Transitioning && !session.MapEditor.IsOpen)
                    throw new InvalidOperationException("The map editor could not make this map; the log says why.");
                await UnityEngine.Awaitable.NextFrameAsync();
            }
            return session.MapEditor.Match!;
        }

        // A scenario's main menu: out of the match playing, the map editor
        // too, then the menu as it opens, its sections and windows closed.
        internal async Task ShowMainMenuAsync()
        {
            if (lifetime is not { IsCancellationRequested: false } || mainMenu == null) throw new InvalidOperationException("The menu is not open.");
            // The windows over the menu close as their Close does, so the host
            // never holds one the menu cleared away.
            settings?.Close();
            addons?.Close();
            achievementsWindow?.Close();
            if (session.Match.Current != null) await ReturnToMainMenuAsync(lifetime.Token);
            else if (!session.Flow.Transitioning) ShowMainMenu();
            while (session.Flow.Transitioning || mainMenu.panel == null || session.Match.Current != null)
            {
                if (lifetime is not { IsCancellationRequested: false }) throw new InvalidOperationException("The menu is not open.");
                await UnityEngine.Awaitable.NextFrameAsync();
            }
        }

        // Every panel the session's interface draws on, its menus and its
        // match's HUD and windows: what a scenario's interface calls look across.
        internal System.Collections.Generic.IEnumerable<VisualElement> InterfacePanels() => session.Ui.Panels;

        // Escape as the player presses it: the topmost layer that takes it,
        // else the match's cancel chain.
        internal bool PressEscape() => session.Ui.Layers.Escape();

        // A scenario's replay: out of the match playing, then as Load Game's Watch plays it.
        internal async Task WatchReplayAsync(string path)
        {
            if (lifetime is not { IsCancellationRequested: false } || mainMenu == null) throw new InvalidOperationException("The menu is not open.");
            if (session.Match.Current != null) await ReturnToMainMenuAsync(lifetime.Token);
            await LaunchReplayAsync(path, mainMenu, lifetime.Token);
        }

        // A scenario's match: generated in this process and played offline,
        // whatever the child server setting says, out of any match playing.
        internal async Task LaunchScenarioAsync(C3MatchSetup setup, uint? weatherSeed)
        {
            if (lifetime is not { IsCancellationRequested: false } || mainMenu == null) throw new InvalidOperationException("The menu is not open.");
            if (session.Match.Current != null) await ReturnToMainMenuAsync(lifetime.Token);
            string root = process.Install.ResolveGameRoot();
            var start = new C3MatchStart(
                async token => (IWorldSource?)new C3GeneratedWorldSource(root, process.Install,
                    await C3GeneratedWorldSource.GenerateAsync(root, process.Install, setup, token, session.Load), setup)
                    { NamesScenery = true },
                async (source, token) =>
                {
                    C3MatchLaunch launch = C3PresentationLaunch.CreateOffline(process, (C3GeneratedWorldSource)source!);
                    launch.ServerOptions.Map.WeatherSeed = weatherSeed;
                    launch.DefersLoadedReport = true;
                    return await session.Match.LaunchAsync(launch, token);
                });
            await LaunchAsync(start, mainMenu, lifetime.Token);
        }
    }
}
