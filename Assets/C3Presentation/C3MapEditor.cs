// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3MapGenerator;
using C3Runtime;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // The map the session's editor has open: its match, world and name, its
    // Play and map history, the edits since it was saved, its autosave and
    // the working entry it opened with. The editor's bar and windows are
    // its UI host's.
    public sealed class C3MapEditor
    {
        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly C3MatchRuntime match;
        private readonly CancellationToken lifetime;
        private string? gameRoot;
        // The edit count when the map was opened or saved: past it, the bar marks it unsaved.
        private int? savedRevision;
        // Edits restored from an autosave or a working entry: unsaved until a Save.
        private bool restoredUnsaved;
        // The recorder authoring the open map was opened with or saved: past
        // it, the bar marks it unsaved. A match file's authoring goes to its
        // file instead (C3EditorReplayRecorder.Continue).
        private byte[]? savedRecorder;
        // Since when the session's edits went unsaved, or were last autosaved.
        private float autosaveFrom;
        private Task? autosaving;

        private sealed class SavedRecorder
        {
            public SavedRecorder(string path, byte[]? data) => (Path, Data) = (path, data);
            public string Path { get; }
            public byte[]? Data { get; }
        }

        public C3MapEditor(C3Process process, C3UiText text, C3MatchRuntime match, CancellationToken lifetime)
        {
            this.process = process;
            this.text = text;
            this.match = match;
            this.lifetime = lifetime;
        }

        // A map was opened, with its Play controller.
        internal event Action? Opened;

        // The open map goes: its Play controller is disposed next.
        internal event Action? Closing;

        // The editor's match, its world and the map name it saves under.
        internal (C3Match Match, IWorldSource Source, string Name)? Open { get; private set; }

        // The file the map is saved to, independent of the name in its metadata.
        internal string? SavedMapPath { get; private set; }

        internal C3EditorPlayController? Play { get; private set; }
        internal C3RecorderDocument? Recorder { get; private set; }

        // Each side's bot type in the editor's Play, Idle until picked; the
        // session's only, never the map's.
        internal Dictionary<PlayerSlotId, string> Bots { get; } = new();

        // The open map's starts, Starting sets, sky, views and properties,
        // and its edits so far, which every server it runs on edits.
        internal C3MapState? State { get; private set; }

        // The match file the open map came from, when its replay is the
        // editor's (C3MatchFiles.EditorCopy): Edit may open it again at a
        // checkpoint the replay plays.
        internal string? MatchFile { get; private set; }

        // A saved map opened with a working entry: edits a session left
        // unsaved, which Restore brings back unsaved over the map's main
        // snapshot and Discard drops from its file.
        internal string? WorkingOffer { get; set; }

        internal bool Unsaved => WorldUnsaved || RecorderUnsaved;
        private bool WorldUnsaved => restoredUnsaved || State != null && State.Revision != savedRevision;
        private bool RecorderUnsaved => MatchFile == null && Play?.Replay?.Recorder.Data is { } data &&
            !data.AsSpan().SequenceEqual(savedRecorder);

        // The open map's match while it is the session's.
        internal OfflineMatch? Match =>
            Open is { Match: OfflineMatch edited } && match.Current == edited ? edited : null;

        internal bool IsOpen => Match != null;
        internal bool InEdit => Match != null && Play is { Mode: C3EditorPlayMode.Edit };
        internal bool InPlay => Match != null && Play is { Mode: C3EditorPlayMode.Play };
        internal bool Transitioning => Match != null && Play is { Transitioning: true };
        internal bool Paused => Match != null && Play is { Paused: true };
        internal bool Watching => Match != null && Play is { Mode: C3EditorPlayMode.Watching };
        internal bool Busy => Match != null &&
            Play is { Mode: not (C3EditorPlayMode.Edit or C3EditorPlayMode.Play or C3EditorPlayMode.Watching) };
        internal (OfflineMatch Match, IWorldSource Source, string Name)? Active =>
            Match is { } active && Open is { } open ? (active, open.Source, open.Name) : null;

        // Watching, the map's own windows edit nothing: their edits would
        // reach the editor's server unrecorded.
        internal void SetStartingSet(PlayerSlotId side, C3StartingSetMode mode)
        {
            if (!Watching) Match?.Server.Editing.SetStartingSet(side, mode);
        }
        internal (string Description, string Author)? Properties() => Active is { } a ? C3MapFiles.Properties(a.Match.Server, a.Source) : null;
        internal void SetProperties(string description, string author)
        {
            if (!Watching) Match?.Server.Editing.SetProperties(description, author);
        }

        internal void EditViews(Action<C3MapViews> edit)
        {
            if (!Watching && Active is { } a) a.Match.Server.Editing.EditViews(a.Source, edit);
        }

        // Resolved where the session's menus open, before any map.
        private string GameRoot => gameRoot ??= process.Install.ResolveGameRoot();

        // The empty Editor map, a new one from the generator (the bar's New
        // map), or the map at path to edit: a playable map, saved as a map by
        // Save Game, an original .map (the bar's Open), or a save, a new map
        // without a name, so its first Save asks for one. unloadFirst: the
        // map edited goes under the loading screen. tick: a match file's
        // checkpoint, its latest without one; its replay up to there is the
        // editor's to go on with, in a working copy the file never sees.
        internal C3MatchStart Start(string? path, MapParameters? generate, bool unloadFirst, ulong? tick = null)
        {
            C3WorldSnapshot? continued = null;
            GeneratedMap? generated = null;
            (string Name, C3SnapshotMap Map, byte[]? Recorder)? autosave = null;
            string? working = null;
            SavedRecorder? mapRecorder = null;
            (string Copy, ulong From)? replay = null;
            return new C3MatchStart(
                async token =>
                {
                    if (unloadFirst) await match.UnloadAsync(token);
                    if (path == null) process.Install.Pin(null);
                    if (generate != null)
                        return await C3EditorMap.CreateSourceAsync(process, GameRoot,
                            generated = await C3EditorMap.GenerateAsync(process, GameRoot, generate, token), token);
                    if (path == null) return await C3EditorMap.CreateSourceAsync(process, GameRoot, null, token);
                    if (path == C3MapFiles.AutosavePath(process.UserData.Maps)) autosave = await Task.Run(() => C3MapFiles.ReadAutosave(path), token);
                    else if (C3MapFiles.IsMap(path))
                    {
                        (bool hasWorking, SavedRecorder authoring) = await Task.Run(() =>
                        {
                            using var file = C3MatchContainerReader.Open(path);
                            byte[]? data = file.Contains(C3ReplayRecorderPart.Entry) ? file.Read(C3ReplayRecorderPart.Entry) : null;
                            return (C3MapFiles.HasWorking(file), new SavedRecorder(path, data));
                        }, token);
                        mapRecorder = authoring;
                        if (hasWorking) working = path;
                    }
                    var map = await C3EditorMap.OpenAsync(process, GameRoot, path, tick);
                    continued = map.Snapshot;
                    if (!C3MapFiles.IsMap(path) && await Task.Run(() => C3MatchContainer.ReadMeta(path, out _).Has(C3ReplayFeed.Section), token))
                    {
                        ulong from = map.Snapshot.Tick;
                        replay = (await Task.Run(() => C3MatchFiles.EditorCopy(path, from, process.UserData), token), from);
                    }
                    return map.Source;
                },
                async (source, token) =>
                {
                    string name = autosave is { Name: var saved } ? saved
                        : path == null || !C3MapFiles.IsMap(path) && source is C3MatchWorldSource ? string.Empty
                        : source is C3MatchWorldSource map ? map.Name : System.IO.Path.GetFileNameWithoutExtension(path);
                    var opened = (OfflineMatch)await LaunchAsync(source!, name, continued, token,
                        path != null && C3MapFiles.IsMap(path) ? path : null, generated?.PlayerSpawns,
                        replay is { } copy ? (path!, copy) : null, mapRecorder, autosave?.Recorder);
                    // The autosave's terrain already loaded through server.Bootstrap;
                    // restore its starts and Starting sets, marked unsaved until Save.
                    if (autosave is { Map: var kept })
                    {
                        State!.Restore(kept.Starts, kept.StartingSets);
                        restoredUnsaved = true;
                    }
                    WorkingOffer = working;
                    return opened;
                },
                // A copy no editor took goes; the next start removes one it cannot.
                () =>
                {
                    if (replay is not { } copy || Play?.Replay?.Path == copy.Copy) return;
                    try { C3MatchFiles.Delete(copy.Copy); }
                    catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
                    {
                        Debug.LogWarning($"C3 keeps the editor replay {copy.Copy} until the next start: {exception.Message}");
                    }
                });
        }

        // The running match as the editor's, in Edit, its map saved from
        // source: for an editing match started elsewhere than the main
        // menu's Editor.
        internal void EditRunning(IWorldSource source)
        {
            if (match.Current is not OfflineMatch running) return;
            Set(running, running.Server.Editing.Map, source, string.Empty, C3EditorHistory.CreateAsync(null, Sids(running), process.UserData.EditorHistory).GetAwaiter().GetResult());
        }

        internal void Release()
        {
            if (Play != null)
            {
                Closing?.Invoke();
                Recorder?.Dispose();
                Recorder = null;
                Play.Dispose();
                Play = null;
            }
            else if (Open != null) Closing?.Invoke();
            Open = null;
            State = null;
            MatchFile = null;
            SavedMapPath = null;
            WorkingOffer = null;
        }

        // Save Game in the editor: the match's world as a map, whatever it
        // holds; a match from it checks its starts (C3MapFiles.Playable).
        // view: the editor's last, which it reopens the map at. hud: the
        // minimap the save shows.
        internal async Task SaveAsync(OfflineMatch saved, IWorldSource source, string name, C3PlayerCamera? view,
            UnitControlView? hud, string? path = null)
        {
            if (view is { } edit) C3MapFiles.Views(saved.Server, source).Edit = edit;
            var map = C3MapFiles.Capture(saved.Server, source, name);
            byte[]? screenshot = C3ReplayImages.Screenshot();
            byte[]? minimap = C3ReplayImages.Minimap(hud);
            byte[]? preview = C3ReplayImages.Preview(minimap);
            string targetPath = Path.GetFullPath(path ?? C3MapFiles.SavedPath(name, process.UserData.Maps));
            C3EditorPlayController? play = Play;
            C3RecorderDocument? recorder = Recorder;
            byte[]? authoring = recorder?.Capture();
            // A saved map's edits meanwhile wait in memory: a write to the
            // map replaced under it would be lost, or land beside the
            // authoring saved. A match file's go on to that file.
            if (MatchFile == null) play?.Replay?.Recorder.UnbindFile();
            // The map keeps its history beside its main snapshot.
            C3EditorHistory? history = play?.History;
            // An autosave still writing would write over the save, or bring a dropped one back.
            if (autosaving != null) await autosaving;
            string autosaved = AutosaveTarget();
            if (history != null) await history.FlushAsync();
            try
            {
                await Task.Run(() => C3MapFiles.Write(map, targetPath, minimap, preview, process.Install.Addons,
                    history?.FilePath, screenshot: screenshot, recorder: authoring));
            }
            catch
            {
                if (Play == play) BindRecorder();
                throw;
            }
            if (Play != play || Match != saved) return;
            Open = (saved, source, name);
            SavedMapPath = targetPath;
            MatchFile = null;
            savedRecorder = Normalized(authoring);
            BindRecorder();
            savedRevision = State?.Revision ?? 0;
            restoredUnsaved = false;
            // The save holds the edits: the autosave they were kept in
            // goes. The map saved into was written without one.
            // A user who never had an autosave has no folder for it either.
            if (autosaved == C3MapFiles.AutosavePath(process.UserData.Maps))
            {
                if (System.IO.File.Exists(autosaved)) C3MatchFiles.Delete(autosaved);
            }
            else if (autosaved != targetPath && System.IO.File.Exists(autosaved))
                await Task.Run(() => C3MapFiles.DropWorking(autosaved));
        }

        internal async Task DeleteMapAsync(string path)
        {
            string fullPath = Path.GetFullPath(path);
            bool IsOpenFile() => string.Equals(SavedMapPath, fullPath,
                Application.platform is RuntimePlatform.WindowsEditor or RuntimePlatform.WindowsPlayer
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            while (IsOpenFile() && autosaving is { IsCompleted: false } pending) await pending;
            try
            {
                C3MatchFiles.Delete(fullPath);
            }
            finally
            {
                // The main file can be gone even if deleting a sidecar failed.
                if (IsOpenFile() && !File.Exists(fullPath))
                {
                    SavedMapPath = null;
                    Play?.Replay?.Recorder.UnbindFile();
                    savedRevision = null;
                    WorkingOffer = null;
                    autosaveFrom = Time.realtimeSinceStartup;
                }
            }
        }

        // The editor's autosave: while the session has unsaved edits, they
        // are written again every autosave interval of real time
        // (C3MatchSave.LocalAutosaveSeconds): a saved map's into its own
        // file's working entry (C3MapFiles.KeepWorking), an untitled one's
        // into the one autosave map, with the map history.
        internal void Autosave(bool transitioning)
        {
            int seconds = C3MatchSave.LocalAutosaveSeconds(process);
            if (seconds <= 0 || !Unsaved || autosaving is { IsCompleted: false })
            {
                autosaveFrom = Time.realtimeSinceStartup;
                return;
            }
            if (Time.realtimeSinceStartup - autosaveFrom < seconds || transitioning ||
                !InEdit || Play is not { } play || Active is not { } open) return;
            OfflineMatch edited = open.Match;
            autosaveFrom = Time.realtimeSinceStartup;
            string target = AutosaveTarget();
            bool shared = target == C3MapFiles.AutosavePath(process.UserData.Maps);
            // A saved map's recorder edits keep themselves (BindRecorder).
            if (!shared && !WorldUnsaved) return;
            try
            {
                Action<string> write = !shared
                    ? C3MapFiles.KeepWorking(edited.Server, play.Map(), target)
                    : C3MapFiles.Autosave(edited.Server, open.Source,
                        // A world needs a name; an untitled one keeps the name the bar shows.
                        open.Name.Length > 0 ? open.Name : text.Key("ui.editor.untitled", "Untitled"), play.Map(),
                        process.Install.Addons, target, Recorder?.Capture());
                autosaving = play.History.ReadAsync(write).ContinueWith(task =>
                {
                    if (task.Exception != null) Debug.LogException(task.Exception);
                });
            }
            catch (InvalidOperationException exception)
            {
                // A world not whole between ticks (C3WorldSnapshot.Capture) waits for the next interval.
                Debug.LogException(exception);
            }
        }

        // Discard: the working entry goes from the map's file.
        internal void DropWorking(string path)
        {
            autosaving = Task.Run(() => C3MapFiles.DropWorking(path)).ContinueWith(task =>
            {
                if (task.Exception != null) Debug.LogException(task.Exception);
            });
        }

        // Restore: the working entry's edits, unsaved over the map's main
        // snapshot and recorder authoring, since only Save writes them.
        internal async Task RestoreWorkingAsync(C3EditorPlayController play, string path)
        {
            ((C3WorldSnapshot Snapshot, C3SnapshotMap Map)? world, byte[]? recorder) = await Task.Run(() => C3MapFiles.ReadWorking(path));
            if (world is { } kept)
            {
                await play.RestoreWorkingAsync(kept.Snapshot, kept.Map);
                if (Play == play) restoredUnsaved = true;
            }
            if (recorder != null && Play == play) RestoreRecorder(recorder);
        }

        private void RestoreRecorder(byte[] data)
        {
            try { Recorder?.Restore(data); }
            catch (System.IO.InvalidDataException exception)
            {
                Debug.LogWarning($"C3 cannot read the unsaved recorder authoring: {exception.Message}");
            }
        }

        // mapPath: one of our maps, whose history the editor goes on with.
        // replay: the match file opened, and its working copy to record on in.
        private async Task<C3Match> LaunchAsync(IWorldSource source, string name, C3WorldSnapshot? continued,
            CancellationToken token, string? mapPath, IReadOnlyList<GeneratorVector2>? generatedSpawns = null,
            (string File, (string Copy, ulong From) Copy)? replay = null, SavedRecorder? mapRecorder = null,
            byte[]? restoredRecorder = null)
        {
            // Not generator output: it plays in process and records no
            // replay, which could not rebuild it.
            OfflineMatchLaunch plain = source switch
            {
                C3MatchWorldSource map => C3PresentationLaunch.CreateOffline(process, map, record: false),
                _ => C3PresentationLaunch.CreateOffline(process, (C3GeneratedWorldSource)source, record: false)
            };
            plain.DefersLoadedReport = true;
            plain.Editing = true;
            plain.Continued = continued;
            var state = new C3MapState { Authoring = true };
            for (int index = 0; generatedSpawns != null && index < generatedSpawns.Count; index++)
                state.Starts[new PlayerSlotId((uint)index + 1)] = new Unity.Mathematics.float2(generatedSpawns[index].X, -generatedSpawns[index].Z);
            plain.ServerOptions.Map = state;
            var launched = (OfflineMatch)await match.LaunchAsync(plain, token);
            C3EditorHistory history = await C3EditorHistory.CreateAsync(mapPath, Sids(launched), process.UserData.EditorHistory);
            // A launch cancelled meanwhile (its UI host gone, the editor
            // released) makes no Play controller nobody would dispose.
            if (token.IsCancellationRequested)
            {
                history.Dispose();
                token.ThrowIfCancellationRequested();
            }
            Set(launched, state, source, name, history, replay, mapRecorder, restoredRecorder);
            return launched;
        }

        // restoredRecorder: an autosave's recorder authoring, unsaved.
        private void Set(OfflineMatch opened, C3MapState state, IWorldSource source, string name, C3EditorHistory history,
            (string File, (string Copy, ulong From) Copy)? replay = null, SavedRecorder? mapRecorder = null,
            byte[]? restoredRecorder = null)
        {
            Release();
            Bots.Clear();
            Open = (opened, source, name);
            SavedMapPath = mapRecorder == null ? null : Path.GetFullPath(mapRecorder.Path);
            MatchFile = replay?.File;
            State = state;
            savedRevision = state.Revision;
            restoredUnsaved = false;
            savedRecorder = Normalized(mapRecorder?.Data);
            Play = C3EditorPlayController.Start(process.Install, GameRoot, opened, history, state, lifetime);
            // The editor writes its replay by itself (C3EditorReplay).
            int openedRevision = state.Revision;
            Play.StartReplay(source, process.UserData, replay?.Copy, replay?.File,
                () => state.Revision == openedRevision && !restoredUnsaved);
            if (Play.Replay is { } recording)
            {
                if ((restoredRecorder ?? (mapRecorder?.Data != null ? savedRecorder : null)) is { } data) recording.Recorder.Save(data);
                BindRecorder();
                Recorder = new C3RecorderDocument(recording.Recorder, process.Settings.Current.VideoInterface);
            }
            Opened?.Invoke();
        }

        // A saved map's recorder edits go to its working part until Save
        // (C3ReplayRecorderPart.BindWorking); an untitled one's wait for the
        // shared autosave. A match file's replay keeps its own binding.
        private void BindRecorder()
        {
            if (MatchFile != null || Play?.Replay?.Recorder is not { } part) return;
            if (SavedMapPath is not { } path || !File.Exists(path))
            {
                part.UnbindFile();
                return;
            }
            part.BindWorking(path, savedRecorder, () => C3MatchSave.LocalAutosaveSeconds(process) > 0);
            // Edits made while it was unbound, as during a Save.
            if (part.Data is { } latest && !latest.AsSpan().SequenceEqual(savedRecorder)) part.Save(latest);
            Recorder?.Flush();
        }

        // Authoring as the recorder writes it: none is its default, and a
        // file's as this build encodes it, so an edit undone leaves the map clean.
        private byte[] Normalized(byte[]? data)
        {
            bool interfaceShown = process.Settings.Current.VideoInterface;
            try
            {
                (C3PlacedCameras cameras, C3RecordingSegments segments) = C3RecorderCodec.Decode(data, interfaceShown);
                return C3RecorderCodec.Encode(cameras, segments);
            }
            catch (InvalidDataException)
            {
                (C3PlacedCameras cameras, C3RecordingSegments segments) = C3RecorderCodec.Decode(null, interfaceShown);
                return C3RecorderCodec.Encode(cameras, segments);
            }
        }

        // Where the session's autosave goes: its saved map, else the shared autosave.
        private string AutosaveTarget() => SavedMapPath is { } path && File.Exists(path)
                ? path
                : C3MapFiles.AutosavePath(process.UserData.Maps);

        private static C3SidTable Sids(OfflineMatch opened) =>
            C3WorldCatalogAccess.Get(opened.Server.World.EntityManager).Match.Table();
    }
}
