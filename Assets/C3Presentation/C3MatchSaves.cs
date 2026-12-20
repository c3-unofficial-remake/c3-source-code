// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Lobby;
using C3Replication;
using C3Runtime;
using C3UI.Localization;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // Who saves the match, or downloads its replay.
    internal enum C3SaveAccess
    {
        // Nothing to save: a replay, or a match recorded nowhere.
        None,
        // Into the match file this process owns, which every match a
        // launch path records has.
        Local,
        // On the match server, then downloaded, as the match's download
        // rules allow (C3MatchDownloads).
        Remote,
        // The rules leave it to the host.
        NotHost,
        // The rules let nobody download it.
        Nobody,
        // The rules let everyone download it once the match is decided.
        AfterMatch,
        // The rules let a player download it once its team is out.
        TeamOut
    }

    // A session's saves of its matches: who may save, the names Save Game
    // gave them, the quick save's checkpoint and a save on the match server
    // on its way down.
    public sealed class C3MatchSaves
    {
        private readonly C3Process process;
        private readonly C3MatchRuntime match;
        private readonly C3Rejoins rejoins;
        // By match file: the name Save Game gave the match.
        private readonly Dictionary<string, string> names = new();
        // F5's or the autosave's save in flight; Save Game waits for it.
        private Task? slotSave;
        // The name a match saved on its server was last saved under.
        private (C3Match Match, string Name)? remoteName;

        public C3MatchSaves(C3Process process, C3MatchRuntime match, C3Rejoins rejoins)
        {
            this.process = process;
            this.match = match;
            this.rejoins = rejoins;
        }

        // A Save Game on the match server still on its way down.
        internal bool SavingRemotely { get; private set; }

        // F5 waits for its own save, and for a Save as whose answer has not
        // come: until then the match may be in either file.
        internal bool QuickSaving => slotSave is { IsCompleted: false } || moving is { IsCompleted: false };

        // A Save as's flush the server has not answered yet.
        private Task? moving;

        internal C3SaveAccess AccessOf(C3Match? saved) => AccessOf(saved, rejoins.RejoinedHost?.Match);

        // rejoinedHostMatch: the match this process's host rejoined.
        internal static C3SaveAccess AccessOf(C3Match? saved, C3Match? rejoinedHostMatch)
        {
            if (saved?.ReplayPath != null) return C3SaveAccess.Local;
            if (saved is RemoteClientMatch remote)
            {
                C3ClientSession client = remote.Client;
                // A host back in the server its process left controls nothing
                // and still saves, as its credential would stop the server.
                bool host = client.Players.Player is int player && client.Roster.Players[player].IsHost ||
                    rejoinedHostMatch == saved;
                if ((client.LiveRules?.Downloads ?? client.Bootstrap?.Downloads) is not { } downloads)
                    return host ? C3SaveAccess.Remote : C3SaveAccess.NotHost;
                return C3MatchDownloads.Denial(downloads, host, client.Players.MatchDecided,
                        client.Players.WatchesAsSpectator) switch
                {
                    null => C3SaveAccess.Remote,
                    C3DownloadDenial.Nobody => C3SaveAccess.Nobody,
                    C3DownloadDenial.AfterMatch => C3SaveAccess.AfterMatch,
                    C3DownloadDenial.TeamOut => C3SaveAccess.TeamOut,
                    _ => C3SaveAccess.NotHost
                };
            }
            return C3SaveAccess.None;
        }

        // The name Save Game gave the match in this file, else empty.
        internal string NameOf(string recording) => names.GetValueOrDefault(recording, string.Empty);

        // The name a save on the match server last gave this match, if any.
        internal string? RemoteNameOf(C3Match saved) =>
            remoteName is { } named && named.Match == saved ? named.Name : null;

        // The name Save Game gave the match, which its next save keeps.
        internal async Task RememberNameAsync(string path, CancellationToken cancellationToken)
        {
            names[path] = await Task.Run(() => C3MatchContainer.ReadMeta(path, out _).name, cancellationToken);
        }

        // Into the match's own file when it keeps its name. Under another
        // name in the player's matches the match goes on in a file of that
        // name, replacing one there, and its own file stays at its save;
        // elsewhere (the editor's replay) a copy under the name. After any
        // quick save in flight.
        internal async Task SaveAsync(string recording, string name, UnitControlView? hud)
        {
            if (slotSave != null) await slotSave;
            if (moving is { IsCompleted: false })
                throw new System.IO.IOException("The previous save is still being written; try again in a moment.");
            C3Match? current = match.Current;
            C3ClientSession? client = current?.Sessions.OfType<C3ClientSession>()
                .FirstOrDefault();
            if (SavesInPlace(recording, name))
            {
                await C3MatchSave.SaveAsync(client, recording, C3SaveKind.Save, hud, name);
                names[recording] = name;
            }
            else if (client != null && InMatches(recording))
            {
                await SaveAsAsync(current, client, recording, name, hud);
            }
            else
            {
                await C3MatchSave.SaveAsync(client, recording, C3SaveKind.Copy, hud, name,
                    C3MatchFiles.SavedPath(name, process.UserData.Matches), requireSnapshot: client != null);
                // The editor's replay saves under the same name again.
                if (!InMatches(recording)) names[recording] = name;
            }
        }

        // The match goes on in the file the name gives, which replaces one
        // there: set aside first, as the server only ever adds a file, then
        // deleted once the match records there, or put back. The client
        // follows the file the server says it records into, also when the
        // save itself failed after the move; after a wait that gave up, a
        // file under the name that is not the set-aside save is the one the
        // server moved to, and a late answer is followed when it comes.
        private async Task SaveAsAsync(C3Match? current, C3ClientSession client, string recording, string name,
            UnitControlView? hud)
        {
            string destination = C3MatchFiles.SavedPath(name, process.UserData.Matches);
            string? replaced = await Task.Run(() => C3MatchFiles.SetAside(destination));
            Task<C3RecordingFlushed> flushing = client.Control.FlushAsync(new C3FlushRecording(C3SaveKind.SaveAs, name));
            moving = flushing;
            C3RecordingFlushed answer;
            try
            {
                answer = await C3MatchSave.AwaitSaveAsAsync(client, recording, flushing);
            }
            catch (System.IO.IOException)
            {
                if (!C3MatchFiles.PutBack(replaced, destination) && System.IO.File.Exists(destination))
                    Follow(current, recording, destination, name);
                else FollowWhenAnswered(flushing, current, recording, name);
                throw;
            }

            string into = answer.RecordsInto;
            if (into.Length == 0 || !InMatches(into) ||
                !into.EndsWith(C3MatchContainer.Extension, StringComparison.OrdinalIgnoreCase))
            {
                C3MatchFiles.PutBack(replaced, destination);
                throw new System.IO.InvalidDataException("The match could not go on in a file of that name; it was not saved.");
            }
            if (C3MatchFiles.SamePath(into, recording))
            {
                C3MatchFiles.PutBack(replaced, destination);
                names[recording] = name;
            }
            else
            {
                Follow(current, recording, into, name);
                if (replaced != null) C3MatchFiles.Delete(replaced);
            }
            if (answer.SnapshotTick is not { } tick)
                throw new System.IO.InvalidDataException(
                    $"The match records into {System.IO.Path.GetFileNameWithoutExtension(into)} now, but its save could not be written.");
            await C3MatchSave.AppendSaveImagesAsync(client, into, tick, hud);
        }

        // The match records into `into` now: later saves and a resume go
        // there.
        private void Follow(C3Match? current, string recording, string into, string name)
        {
            if (current == null || current.ReplayPath != recording) return;
            current.ReplayPath = into;
            names.Remove(recording);
            names[into] = name;
            Debug.Log($"C3 records the match into {into} now.");
        }

        private void FollowWhenAnswered(Task<C3RecordingFlushed> flushing, C3Match? current, string recording, string name)
        {
            TaskScheduler context = SynchronizationContext.Current != null
                ? TaskScheduler.FromCurrentSynchronizationContext()
                : TaskScheduler.Default;
            flushing.ContinueWith(answered =>
            {
                string into = answered.Result.RecordsInto;
                if (into.Length != 0 && InMatches(into) && !C3MatchFiles.SamePath(into, recording))
                    Follow(current, recording, into, name);
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, context);
        }

        // The server saves and sends the save, which lands in the saves
        // folder under the name; progress sees the download each moment.
        internal async Task<string> SaveRemotelyAsync(RemoteClientMatch saved, string name, UnitControlView? hud,
            bool replay, Action<C3RemoteSaveClient> progress)
        {
            SavingRemotely = true;
            C3RemoteSaveClient remote = saved.Client.RemoteSave;
            try
            {
                Task<string> saving = C3MatchSave.SaveRemotelyAsync(saved.Client, name, hud, process.UserData.Matches, replay);
                while (!saving.IsCompleted)
                {
                    progress(remote);
                    await Task.Delay(100);
                }

                string path = await saving;
                Debug.Log($"C3 saved the match on its server and received it as {path}.");
                remoteName = (saved, name);
                return path;
            }
            finally
            {
                SavingRemotely = false;
            }
        }

        // A saved match's statistics: its catalogs load from the install and
        // the file's statistics rows decode on a worker.
        internal static async Task<C3StatisticsReport> ReadStatisticsAsync(
            C3Process process, C3UiText text, string gameRoot, string path, CancellationToken cancellationToken)
        {
            var read = await Task.Run(() => C3MatchStatisticsEntries.ReadFile(path), cancellationToken);
            // The match's addons as its file recorded them.
            C3MatchRules rules = read.Rules.WithAddons(read.Meta.addons.Select(addon => addon.id));
            C3WorldCatalogs catalogs = await C3WorldCatalogLoader.LoadAsync(gameRoot, cancellationToken, rules, process.Install);
            return C3StatisticsReports.FromFile(process, text, read.Meta, read.Payloads, catalogs.Numbered(read.Sids),
                process.Settings.Current);
        }

        // F5 moves its checkpoint, unless a save is in flight already.
        // F5. A recording outside the player's matches goes to them under
        // the name its last save gave it, else a new one.
        internal void QuickSave(C3ClientSession? client, string recording, UnitControlView? hud) =>
            slotSave = InMatches(recording) ? QuickSaveAsync(client, recording, hud) : QuickCopyAsync(client, recording, hud);

        private bool InMatches(string recording) => string.Equals(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(recording)),
            System.IO.Path.GetFullPath(process.UserData.Matches).TrimEnd(System.IO.Path.DirectorySeparatorChar,
                System.IO.Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

        private async Task QuickCopyAsync(C3ClientSession? client, string recording, UnitControlView? hud)
        {
            string name = NameOf(recording);
            if (name.Length == 0) name = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
            try
            {
                await C3MatchSave.SaveAsync(client, recording, C3SaveKind.Copy, hud, name,
                    C3MatchFiles.SavedPath(name, process.UserData.Matches), requireSnapshot: true);
                names[recording] = name;
                Debug.Log($"C3 saved the match as {name}.");
            }
            catch (Exception exception) when (exception is System.IO.IOException or ArgumentException or
                UnauthorizedAccessException or System.IO.InvalidDataException)
            {
                Debug.LogException(exception);
            }
        }

        // The match keeps its name, or names itself the first time, in its
        // own file; another name, or a file that has it, is Save as.
        // A recording outside the player's matches (the editor's replay) is
        // always copied out to them.
        private bool SavesInPlace(string recording, string name)
        {
            if (!InMatches(recording)) return false;
            string current = NameOf(recording);
            string other = C3MatchFiles.SavedPath(name, process.UserData.Matches);
            return C3MatchFiles.SamePath(other, recording) ||
                (current.Length == 0 || current == name) && !System.IO.File.Exists(other);
        }

        private static async Task QuickSaveAsync(C3ClientSession? client, string recording, UnitControlView? hud)
        {
            try
            {
                await C3MatchSave.SaveAsync(client, recording, C3SaveKind.Save, hud);
                Debug.Log("C3 saved the match's save checkpoint.");
            }
            catch (Exception exception) when (exception is System.IO.IOException or ArgumentException or
                UnauthorizedAccessException or System.IO.InvalidDataException)
            {
                Debug.LogException(exception);
            }
        }
    }
}
