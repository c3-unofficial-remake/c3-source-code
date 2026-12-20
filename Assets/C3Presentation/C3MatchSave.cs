// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Threading.Tasks;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Entities;
using UnityEngine;

namespace C3Presentation
{
    // Save Game and F5 share one path: the server adds a checkpoint to the
    // match's own file; F5 saves without a dialog, as
    // in the original. The server autosaves by itself, asked by nobody
    // (C3ReplayRecorder). The original pauses while it saves and restores the
    // pause after; here the server snapshots between ticks, so the match
    // plays on and its pause state is never touched.
    internal static class C3MatchSave
    {
        // The server writes what it has recorded so far and a world
        // snapshot as a checkpoint of this kind, wherever it runs; the client
        // adds its screenshot and minimap to the match file. A Save names
        // the match unless name is empty. A Copy goes on to copy the match
        // file to destination (Save as). A
        // server that does not answer leaves no checkpoint: a Save or a Copy
        // that must continue (`requireSnapshot`) then fails, keeping the
        // file it would replace.
        internal static async Task<C3RecordingFlushed> SaveAsync(C3ClientSession? client, string matchFile, C3SaveKind kind,
            UnitControlView? hud, string name = "", string? destination = null, bool requireSnapshot = false)
        {
            ulong? snapshotTick = null;
            uint minimapPlayer = 0;
            if (client != null)
            {
                minimapPlayer = client.Players.IsSpectator ? client.Players.Watched.Value : client.Players.PrimarySlot.Value;
                Task<C3RecordingFlushed> flushed = client.Control.FlushAsync(new C3FlushRecording(kind, name));
                if (await Task.WhenAny(flushed, Task.Delay(TimeSpan.FromSeconds(10))) != flushed)
                {
                    Debug.LogWarning("C3 saves the match without the server writing its last seconds.");
                }
                else
                {
                    snapshotTick = flushed.Result.SnapshotTick;
                }
            }

            byte[]? screenshot = C3ReplayImages.Screenshot();
            byte[]? minimap = C3ReplayImages.Minimap(hud);
            byte[]? preview = C3ReplayImages.Preview(minimap);
            if (destination != null)
            {
                // A recorder keeps the checkpoint it handed out in a flush reply.
                await Task.Run(() => C3MatchFiles.Save(matchFile, destination, screenshot, minimap, snapshotTick, minimapPlayer,
                    requireSnapshot, name, preview, retainSourceCheckpoint: client != null));
            }
            else
            {
                if (snapshotTick == null && kind == C3SaveKind.Save)
                    throw new InvalidDataException("The server wrote no world snapshot; the match was not saved.");
                await Task.Run(() => C3MatchFiles.AppendImages(matchFile, screenshot, minimap, snapshotTick, minimapPlayer, preview));
                if (kind == C3SaveKind.Save) C3MatchFiles.Keep(matchFile);
            }

            if (snapshotTick == null)
                Debug.LogWarning("C3 saved the match without a snapshot; it can only be watched.");
            return new C3RecordingFlushed(snapshotTick);
        }

        // A Save as another name in the player's matches (C3MatchSaves):
        // the server answers once it has copied the match file so far and
        // records into the new file. The wait ends when the server's
        // connection does, or after a time that grows with the file, with
        // an IOException; the flush may still be answered after that.
        internal static async Task<C3RecordingFlushed> AwaitSaveAsAsync(C3ClientSession client, string matchFile,
            Task<C3RecordingFlushed> flushing)
        {
            DateTime deadline = DateTime.UtcNow + SaveAsWait(matchFile);
            while (!flushing.IsCompleted)
            {
                if (!C3ClientTransportBridge.TryGet(client.World, out C3ClientTransportControl? transport) ||
                    !transport!.IsConnected)
                    throw new IOException("The match server stopped before the save was written.");
                if (DateTime.UtcNow > deadline)
                    throw new IOException("The match server took too long to write the save; it was not saved.");
                await Task.WhenAny(flushing, Task.Delay(250));
            }
            return await flushing;
        }

        // The screenshot and minimap of a save the server wrote into path
        // at tick, which keep the file.
        internal static async Task AppendSaveImagesAsync(C3ClientSession client, string path, ulong tick, UnitControlView? hud)
        {
            uint minimapPlayer = client.Players.IsSpectator ? client.Players.Watched.Value : client.Players.PrimarySlot.Value;
            byte[]? screenshot = C3ReplayImages.Screenshot();
            byte[]? minimap = C3ReplayImages.Minimap(hud);
            byte[]? preview = C3ReplayImages.Preview(minimap);
            await Task.Run(() => C3MatchFiles.AppendImages(path, screenshot, minimap, tick, minimapPlayer, preview));
            C3MatchFiles.Keep(path);
        }

        // The server copies the match file so far before it answers: a
        // floor for its queue, and the slowest copy rate a disk should give.
        private static readonly TimeSpan SaveAsFloor = TimeSpan.FromSeconds(30);
        private const double SaveAsBytesPerSecond = 8 * 1024 * 1024;

        internal static TimeSpan SaveAsWait(string matchFile)
        {
            long bytes = 0;
            foreach (string path in new[] { matchFile, matchFile + "-wal" })
            {
                try { if (File.Exists(path)) bytes += new FileInfo(path).Length; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            return SaveAsFloor + TimeSpan.FromSeconds(bytes / SaveAsBytesPerSecond);
        }

        // A save or replay made on the match server (C3RemoteSaveClient): it
        // lands in the saves folder under its name with this client's
        // screenshot and minimap, taken as the save is asked for. Returns its
        // path.
        internal static async Task<string> SaveRemotelyAsync(C3ClientSession client, string name, UnitControlView? hud,
            string matches, bool replay = false)
        {
            string destination = C3MatchFiles.SavedPath(name, matches);
            uint minimapPlayer = client.Players.IsSpectator ? client.Players.Watched.Value : client.Players.PrimarySlot.Value;
            byte[]? screenshot = C3ReplayImages.Screenshot();
            byte[]? minimap = C3ReplayImages.Minimap(hud);
            await client.RemoteSave.SaveToAsync(name, destination, screenshot, minimap, minimapPlayer, replay);
            return destination;
        }

        // Whoever Save Game serves: the host, whose server answers the
        // flush, in any match and after a result. The original allows F5
        // only offline or alone in the room, before a result; saving here
        // always works.
        internal static bool MayQuickSave(C3ClientSession client) =>
            client.Players.Player is int player && client.Roster.Players[player].IsHost;

        // The server of a match this process hosts, in process or as its
        // child, autosaves as its config says (autosaveSeconds) unless the
        // player turned Autosave off.
        internal static int LocalAutosaveSeconds(C3Runtime.C3Process process) =>
            process.Settings.Current.Autosave ? process.Config.Server.AutosaveSeconds : 0;

        // The server's game time, as the original's GetGameTime: a
        // continued match goes on from its saved tick.
        internal static double GameSeconds(C3ClientSession client)
        {
            using EntityQuery clocks = client.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
            if (clocks.IsEmptyIgnoreFilter) return 0;
            C3ReplicaClock clock = clocks.GetSingleton<C3ReplicaClock>();
            return clock.TicksPerSecond == 0 ? 0 : (double)clock.LatestServerTick / clock.TicksPerSecond;
        }
    }
}
