// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Lua;
using C3Presentation;
using C3World;
using UnityEngine;

namespace C3Scripting
{
    // A scenario: one Luau script with the reach of
    // a scenario test, played in this game. Its runtime outlives the
    // matches it plays: scenario.play starts a match whose server and client
    // run in this process, and @engine/server and @engine/client serve it;
    // scenario.replay opens a replay, which only @engine/client serves.
    // Its end, a failure or a new scenario gives the camera and the screen back.
    internal sealed class C3ScenarioPlayer : IC3ScenarioStage, IDisposable
    {
        private const long MemoryBytes = 512L << 20;
        private readonly C3UIHost menu;
        private readonly C3ScriptSets sets = new();
        private readonly C3ServerScripts server = new();
        private readonly C3ClientScripts client = new();
        private readonly C3ScriptHost host;
        private readonly C3ScriptFrames frames;
        private string? lastReplay;
        private bool inPlace;
        private bool disposed;
        // Run from the map editor: an error pauses it, and the editor bar reads why.
        private bool pausesOnError;
        // The server the script drives, which its pause holds.
        private C3ServerSession? driven;
        private bool heldMatch;
        private DateTime written;
        private C3ScenarioPlayer(C3UIHost menu, string folder)
        {
            this.menu = menu;
            Settings = new C3ScenarioSettings(menu.Session.Process.Settings);
            var scenario = new C3ScenarioScripts(this);
            host = C3ScriptHost.Create("scenario", folder, MemoryBytes, client.Now, binder =>
            {
                sets.Bind(binder);
                server.Bind(binder);
                client.Bind(binder);
                scenario.Bind(binder);
            });
            sets.Attach(host);
            scenario.host = host;
            server.SpeedSet = speed =>
            {
                if (baseSpeed != null) baseSpeed = speed;
            };
            server.Join(host, sets);
            client.Join(host, sets, menu.Session.Process);
            client.UiPanels = menu.InterfacePanels;
            client.UiEscape = menu.PressEscape;
            // What the script starts through the interface plays here, where it can drive and film it.
            menu.Session.Flow.InProcess = true;
            var driver = new GameObject("C3 Scenario");
            UnityEngine.Object.DontDestroyOnLoad(driver);
            frames = driver.AddComponent<C3ScriptFrames>();
            frames.Tick = Frame;
        }

        // The scenario a name gives: a file by its path, else one of the
        // user's scripts folder or of the game's examples, .luau left out or not.
        internal static string? Find(string scripts, string name)
        {
            string file = name.Trim().Trim('"');
            if (file.Length == 0) return null;
            if (!file.EndsWith(".luau", StringComparison.OrdinalIgnoreCase)) file += ".luau";
            string examples = Path.Combine(C3Runtime.C3GameInstallation.Builtin, "examples");
            string[] candidates = Path.IsPathRooted(file) ? new[] { file } : new[] { Path.Combine(scripts, file), Path.Combine(examples, file) };
            return candidates.Where(System.IO.File.Exists).Select(Path.GetFullPath).FirstOrDefault();
        }

        // The scenario the game was started with: -c3-scenario, or a .luau
        // file alone on the command line, as dropping one on the game's
        // executable gives. A path is the working folder's; a bare name is
        // looked up as Find does.
        internal static string? Launched(C3Runtime.C3DevFlags dev, IReadOnlyList<string> arguments)
        {
            string? given = dev.Scenario.Length > 0 ? dev.Scenario : C3Runtime.C3CommandLine.DroppedScript(arguments);
            if (given == null) return null;
            try
            {
                string full = Path.GetFullPath(given.Trim().Trim('"'));
                return System.IO.File.Exists(full) ? full : given;
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Find answers no file for it, and the failure shows.
                return given;
            }
        }

        // Plays the scenario the game was started with, once, as its menu
        // opens; a failure shows over the main menu it goes back to.
        internal static void LaunchOnStart(C3Runtime.C3Process process, C3UIHost menu)
        {
#if !UNITY_EDITOR
            if (Launched(process.Config.Dev, Environment.GetCommandLineArgs()) is not { } file) return;
            menu.PlayScenario(file, null, menu.ShowScenarioFailure, new C3ScenarioOrigin.MainMenu());
#endif
        }

        // The scenarios a player may pick: the user's scripts folder's and
        // the game's examples, as one tree. A folder of either is one folder
        // (sub-folders by their path, "trailer/extra"), a file the user's
        // where both have it; the scripts outside any folder come first,
        // then each folder's, in the order of the file names, which a number
        // prefix sets; a name is its file's.
        internal static IReadOnlyList<(string Folder, string Name, string Path)> Listed(string scripts) =>
            Tree(scripts, Path.Combine(C3Runtime.C3GameInstallation.Builtin, "examples"));

        // The tree of the roots' scenarios, an earlier root's file over a later one's.
        internal static IReadOnlyList<(string Folder, string Name, string Path)> Tree(params string[] roots)
        {
            var found = new Dictionary<string, (string Folder, string File, string Path)>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in roots.Where(Directory.Exists))
                foreach (string file in Directory.GetFiles(root, "*.luau", SearchOption.AllDirectories))
                {
                    string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                    int slash = relative.LastIndexOf('/');
                    found.TryAdd(relative, (slash < 0 ? string.Empty : relative[..slash], relative[(slash + 1)..], file));
                }
            return found.Values
                .OrderBy(each => each.Folder, StringComparer.OrdinalIgnoreCase)
                .ThenBy(each => each.File, StringComparer.OrdinalIgnoreCase)
                .Select(each => (each.Folder, Path.GetFileNameWithoutExtension(each.File), each.Path))
                .ToList();
        }

        // Plays the file from the next frame: answer hears what it returned,
        // fail why it failed; either once it ended.
        // here: the map editor's match, whose world it plays on as it is.
        internal static C3ScenarioPlayer Start(C3UIHost menu, string name, Action<string>? answer, Action<string>? fail,
            OfflineMatch? here = null, bool pausesOnError = true)
        {
            string scripts = menu.Session.Process.UserData.Scripts;
            string? file = Find(scripts, name);
            var player = new C3ScenarioPlayer(menu, file != null ? Path.GetDirectoryName(file)! : scripts);
            if (file == null)
            {
                player.End(null, $"No scenario {name} in {scripts} or the game's examples.", answer, fail);
                return player;
            }
            Debug.Log("C3 scenario starts: " + file);
            player.File = file;
            player.written = System.IO.File.GetLastWriteTimeUtc(file);
            if (here?.Presentation?.ScriptView is { } shown)
            {
                player.inPlace = true;
                player.pausesOnError = pausesOnError;
                player.driven = here.Server;
                player.server.Attach(player.host, player.sets, here.Server);
                player.server.Patched = Patches(here.Client);
                player.client.Attach(player.host, player.sets, menu.Session.Process, here.Client, shown);
            }
            player.host.Execute(Path.GetFileNameWithoutExtension(file), Path.GetFileName(file), Path.GetDirectoryName(file)!,
                done => player.End(done, null, answer, fail), why => player.End(null, why, answer, fail));
            return player;
        }

        // The script file playing.
        internal string File { get; private set; } = string.Empty;
        internal bool Paused { get; private set; }
        internal float Preview { get; private set; } = 1f;
        // Why the script stopped, file and line first, while an error holds it paused.
        internal string? Failure { get; private set; }
        // Whether its file was saved since it started.
        internal bool Changed => File.Length > 0 && System.IO.File.Exists(File) && System.IO.File.GetLastWriteTimeUtc(File) != written;

        // Holds the script and the match it drives, the camera lent to the
        // player meanwhile, or lets both go on.
        internal void SetPaused(bool paused)
        {
            if (disposed || Paused == paused) return;
            Paused = paused;
            client.LendCamera(paused);
            if (paused) client.ReleaseInput();
            if (driven is not { State: not WorldSessionState.Disposed } server) return;
            if (paused)
            {
                heldMatch = !server.Control.IsPaused;
                if (heldMatch) server.Control.SetPaused(true);
            }
            else if (heldMatch)
            {
                heldMatch = false;
                server.Control.SetPaused(false);
            }
        }

        // Previews the scenario at a speed: its frame time and the match's time run that much faster.
        internal void SetPreview(float speed)
        {
            if (disposed || speed <= 0f || Mathf.Approximately(speed, Preview)) return;
            Preview = speed;
            client.PreviewSpeed = speed;
            server.Preview = speed;
            ApplyPreview();
        }

        // The driven match's speed before the preview, kept once so a
        // preview never compounds and Stop gives that speed back.
        private float? baseSpeed;

        private void ApplyPreview()
        {
            if (driven is not { State: not WorldSessionState.Disposed } match) return;
            if (baseSpeed == null && Mathf.Approximately(Preview, 1f)) return;
            baseSpeed ??= match.Control.Speed;
            match.Control.SetSpeed(Mathf.Clamp(baseSpeed.Value * Preview, C3MatchSpeeds.Minimum, C3MatchSpeeds.Maximum));
        }

        private void RestoreSpeed()
        {
            if (baseSpeed is { } speed && driven is { State: not WorldSessionState.Disposed } match &&
                !Mathf.Approximately(match.Control.Speed, speed))
                match.Control.SetSpeed(speed);
            baseSpeed = null;
        }

        // The camera as a camera.set line, for the script.
        internal string? CameraLine() => client.CameraLine();

        // Ends a run an error holds, the match going on as it is.
        internal void Resume()
        {
            if (Failure == null) return;
            SetPaused(false);
            client.KeepSimulation();
            Dispose();
            menu.ScenarioEnded(this);
        }

        private void Frame()
        {
            if (disposed) return;
            // The scenario's pauses show no pause paper; the bar's Pause does.
            if (client.ShownHud is { } hud) hud.PausePaperHidden = !Paused;
            if (Paused) return;
            client.Advance();
            host.Tick();
        }

        // From the frame after: it may come from inside the runtime's slice.
        private async void End(string? answered, string? failure, Action<string>? answer, Action<string>? fail)
        {
            // Stopped: the runtime's end told its thread so; nothing failed.
            bool stopped = disposed;
            await Awaitable.NextFrameAsync();
            if (stopped)
            {
                Debug.Log("C3 scenario stopped.");
                return;
            }
            if (failure != null) Debug.LogError("C3 scenario failed: " + failure);
            else Debug.Log("C3 scenario ended: " + answered);
            // From the map editor an error holds the run where it stopped,
            // for the editor bar to read; Resume, Restart or Stop ends it.
            if (failure != null && pausesOnError && !disposed)
            {
                Failure = failure;
                // The editor bar, its error and the player's cursor show over the world again.
                client.ClearScreen();
                SetPaused(true);
                fail?.Invoke(failure);
                return;
            }
            Dispose();
            menu.ScenarioEnded(this);
            if (failure != null) fail?.Invoke(failure);
            else answer?.Invoke(answered ?? string.Empty);
        }

        // A recorder's, while it films the scenario: what scenario.shot and
        // scenario.cut do.
        internal Func<C3ScriptShot, CancellationToken, Task<int>>? OnShot { get; set; }
        internal Func<CancellationToken, Task>? OnCut { get; set; }
        Task<int> IC3ScenarioStage.Shot(C3ScriptShot shot, CancellationToken cancellationToken) =>
            OnShot?.Invoke(shot, cancellationToken) ?? Task.FromResult(C3ScenarioFilm.Frames(shot, 60, new HashSet<string>()));
        Task IC3ScenarioStage.Cut(CancellationToken cancellationToken) => OnCut?.Invoke(cancellationToken) ?? Task.CompletedTask;

        // A scenario never takes the player out of a match whose server
        // runs elsewhere, nor puts its map on an editor no longer open.
        private void CheckStage(string call)
        {
            if (menu.ScenarioRefusal is { } refused) throw new C3LuaException($"{call}: {refused}");
            if (inPlace && menu.Session.MapEditor.Match == null) throw new C3LuaException($"{call}: the map editor is closed.");
        }

        // The run's own settings (scenario.play's and scenario.setting's),
        // and a recorder's shot over them, given back as it ends.
        internal C3ScenarioSettings Settings { get; }

        private void ApplySettings(string call, Dictionary<string, string> chosen, bool merge)
        {
            try
            {
                if (merge) Settings.Merge(chosen);
                else Settings.Replace(chosen);
            }
            catch (ArgumentException exception)
            {
                throw new C3LuaException($"{call}: {exception.Message}");
            }
        }

        void IC3ScenarioStage.Settings(Dictionary<string, string> settings) => ApplySettings("scenario.setting", settings, merge: true);

        async Task<bool> IC3ScenarioStage.Play(C3ScriptScenarioMatch match, CancellationToken cancellationToken)
        {
            CheckStage("scenario.play");
            var chosen = new Dictionary<string, string>(match.Settings ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
            // The map editor keeps its own rules and makes its map with the
            // settings' addons, so the addons the match turns on are turned
            // on in the run's settings there.
            if (inPlace && match.Rules?.Where(rule => rule.Key.StartsWith(C3World.C3MatchRules.AddonKey, StringComparison.Ordinal) && rule.Value == "on")
                    .Select(rule => rule.Key[C3World.C3MatchRules.AddonKey.Length..]).ToList() is { Count: > 0 } addons)
            {
                C3Runtime.C3SettingsValues values = menu.Session.Process.Settings.Current;
                if (chosen.TryGetValue(nameof(values.Addons), out string? given)) values.Addons = given;
                foreach (string id in addons) values.SetAddon(id, true);
                chosen[nameof(values.Addons)] = values.Addons;
            }
            if (chosen.Count > 0) ApplySettings("scenario.play", chosen, merge: false);
            C3MatchSetup setup = Setup(match);
            NameSides(match);
            // In the map editor the map goes onto the editor's world, as its
            // New map makes one, and runs: the script goes on in the editor.
            if (inPlace)
            {
                Detach();
                RestoreSpeed();
                driven = null;
                OfflineMatch edited = await menu.ApplyScenarioMapAsync(setup.Map);
                C3ClientView shown = await Shown(edited, cancellationToken);
                if (disposed) return false;
                driven = edited.Server;
                // The editor keeps its own rules: the match's own go onto its
                // world, but for its addons, in the settings already, and its
                // cheats, the editor's.
                foreach ((string key, string value) in match.Rules ?? new Dictionary<string, string>())
                {
                    if (key.StartsWith(C3World.C3MatchRules.AddonKey, StringComparison.Ordinal) || key == "cheats") continue;
                    var rule = new C3World.C3WorldEdit { RuleKey = key, RuleValue = value };
                    if (rule.IsValidForAuthority) edited.Server.Editing.Apply(rule);
                    else Debug.LogWarning($"C3 scenario: the map editor takes no rule {key} = {value}.");
                }
                ApplyPreview();
                server.Attach(host, sets, edited.Server);
                server.Patched = Patches(edited.Client);
                client.Attach(host, sets, menu.Session.Process, edited.Client, shown);
                client.Simulate(edited);
                return true;
            }
            if (match.WeatherSeed is <= 0) throw new C3LuaException("scenario.play: weather_seed must be positive.");
            Detach();
            RestoreSpeed();
            driven = null;
            await menu.LaunchScenarioAsync(setup, (uint?)match.WeatherSeed);
            OfflineMatch played = menu.Session.Match.Current as OfflineMatch ?? throw new C3LuaException("scenario.play: the match did not start.");
            C3ClientView view = await Shown(played, cancellationToken);
            if (disposed) return false;
            driven = played.Server;
            ApplyPreview();
            server.Attach(host, sets, played.Server);
            server.Patched = Patches(played.Client);
            client.Attach(host, sets, menu.Session.Process, played.Client, view);
            lastReplay = played.ReplayPath;
            played.Server.Control.SetPaused(false);
            return true;
        }

        async Task<bool> IC3ScenarioStage.Replay(string? path, CancellationToken cancellationToken)
        {
            // The map editor stays: a replay would take its world away.
            if (inPlace) return false;
            CheckStage("scenario.replay");
            string file = path ?? lastReplay ?? throw new C3LuaException("scenario.replay: no match played yet, and no file was given.");
            if (!System.IO.File.Exists(file)) throw new C3LuaException($"scenario.replay: no file {file}.");
            Detach();
            RestoreSpeed();
            driven = null;
            await menu.WatchReplayAsync(file);
            ReplayMatch replay = menu.Session.Match.Current as ReplayMatch ?? throw new C3LuaException("scenario.replay: the replay did not start.");
            C3ClientView view = await Shown(replay, cancellationToken);
            while (!disposed && (menu.SpectatorControls?.Match != replay || replay.Rebuilding)) await Awaitable.NextFrameAsync(cancellationToken);
            if (disposed) return false;
            client.Attach(host, sets, menu.Session.Process, replay.Client, view);
            return true;
        }

        async Task<bool> IC3ScenarioStage.Menu(C3ScriptScenarioMenu? shown, CancellationToken cancellationToken)
        {
            // The map editor stays: the main menu would take its world away.
            if (inPlace) return false;
            CheckStage("scenario.menu");
            if (shown?.Settings is { Count: > 0 } chosen)
                ApplySettings("scenario.menu", new Dictionary<string, string>(chosen, StringComparer.OrdinalIgnoreCase), merge: false);
            Detach();
            RestoreSpeed();
            driven = null;
            await menu.ShowMainMenuAsync();
            return !disposed;
        }

        // How long scenario.follow waits for the match to start, in seconds.
        private const double FollowSeconds = 300;

        async Task<bool> IC3ScenarioStage.Follow(CancellationToken cancellationToken)
        {
            if (inPlace) return false;
            // The match the script drives already is not the one it waits for.
            C3ClientSession? before = client.Serving;
            float started = Time.realtimeSinceStartup;
            while (!disposed && (menu.Session.Flow.Transitioning || menu.Session.Match.Current is not { } current ||
                                 current.Sessions.Contains(before)))
            {
                if (Time.realtimeSinceStartup - started > FollowSeconds)
                    throw new C3LuaException("scenario.follow: no match started from the interface.");
                await Awaitable.NextFrameAsync(cancellationToken);
            }
            if (disposed) return false;
            CheckStage("scenario.follow");
            C3Match match = menu.Session.Match.Current!;
            Detach();
            RestoreSpeed();
            driven = null;
            C3ClientView view = await Shown(match, cancellationToken);
            if (disposed) return false;
            switch (match)
            {
                case OfflineMatch offline:
                    driven = offline.Server;
                    ApplyPreview();
                    server.Attach(host, sets, offline.Server);
                    server.Patched = Patches(offline.Client);
                    client.Attach(host, sets, menu.Session.Process, offline.Client, view);
                    lastReplay = offline.ReplayPath;
                    break;
                case ReplayMatch replay:
                    while (!disposed && (menu.SpectatorControls?.Match != replay || replay.Rebuilding)) await Awaitable.NextFrameAsync(cancellationToken);
                    if (disposed) return false;
                    client.Attach(host, sets, menu.Session.Process, replay.Client, view);
                    break;
                default:
                    throw new C3LuaException("scenario.follow: the match started plays elsewhere.");
            }
            return true;
        }

        // The match's presentation once it shows, and its HUD.
        private async Task<C3ClientView> Shown(C3Match match, CancellationToken cancellationToken)
        {
            while (!disposed && (match.Presentation is not { State: C3PresentationState.Active, ScriptView: { } view } ||
                                 view.Hud() == null || menu.Session.Flow.Transitioning))
                await Awaitable.NextFrameAsync(cancellationToken);
            return match.Presentation?.ScriptView ?? new C3ClientView();
        }

        // The server's terrain edits reach the client in this process as it reaches their tick.
        private static Action<C3TerrainPatch> Patches(C3ClientSession client) =>
            patch => C3TerrainPatchQueue.Of(client.World.EntityManager).Pending.Enqueue(patch);

        // The names the scenario's countries show under, by slot, everywhere a player's name shows.
        private void NameSides(C3ScriptScenarioMatch match)
        {
            Dictionary<PlayerSlotId, string> names = menu.Session.Text.SideNames;
            names.Clear();
            for (int index = 0; index < (match.Countries?.Count ?? 0); index++)
                if (match.Countries![index].Name is { Length: > 0 } name) names[new PlayerSlotId((uint)index + 1)] = name;
        }

        private void Detach()
        {
            server.Patched = null;
            server.Detach();
            client.Detach();
        }

        private static C3MatchSetup Setup(C3ScriptScenarioMatch match)
        {
            List<C3ScriptScenarioCountry> countries = match.Countries is { Count: > 0 } given
                ? given
                : throw new C3LuaException("scenario.play: a match has a country at least.");
            try
            {
                C3LobbyMap map = C3LobbyMap.FromMap(match.Map ?? new Dictionary<string, string>());
                C3MatchRules rules = C3MatchRules.FromMap(match.Rules ?? new Dictionary<string, string>());
                var rows = countries.Select((country, slot) => new C3MatchCountry(slot, new C3Nation(country.Nation),
                    country.Team ?? slot + 1, country.Color ?? slot)).ToArray();
                return new C3MatchSetup(map.Parameters(rows.Length), rows, rules);
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                throw new C3LuaException("scenario.play: " + exception.Message);
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            SetPaused(false);
            RestoreSpeed();
            disposed = true;
            menu.Session.Flow.InProcess = false;
            Settings.Dispose();
            menu.Session.Text.SideNames.Clear();
            if (frames != null) UnityEngine.Object.Destroy(frames.gameObject);
            Detach();
            host.Dispose();
            sets.Dispose();
            server.Dispose();
            client.Dispose();
        }
    }
}
