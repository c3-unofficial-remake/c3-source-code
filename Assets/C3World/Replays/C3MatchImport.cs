// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using Unity.Entities;

namespace C3World
{
    // An original battle, mission or map, or one of our maps, as a match
    // file a room or Custom Game continues: the map's
    // world at tick 0 with its world snapshot, every one of the map's players
    // a country nobody plays yet. It is made on the picking player's
    // machine, by a server world in this process that never ticks; nobody
    // else reads the original map.
    internal static class C3MatchImport
    {
        // Imports go among the working files (C3UserData.Imported).
        // Each pick makes a file of its own and removes the older imports: a
        // room or Custom Game continues one as a new match, a copy in the
        // match files folder (C3MatchFiles.Fork), and a hosted room's server
        // records into a file of its own.
        // The imported file's path, in directory (C3UserData.Imported unless
        // a test names its own), named title (the battle's or mission's, else the
        // map file's). A country is named its battle side's name in sides,
        // by its map player's (C3MissionFile.Sides), else nothing: the
        // map's player names are no names. minimap: the map's minimap
        // terrain as a PNG, as a save keeps its minimap, for the room's
        // preview. Call it on the main thread: the server world is built
        // here. A failed import leaves no file behind. install: the
        // installation whose addons the map's must be among.
        public static async Task<string> ImportAsync(string gameRoot, C3GameInstallation install, string mapPath,
            string? title, string directory, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string>? sides = null, byte[]? minimap = null, byte[]? preview = null)
        {
            string file = Path.GetFileNameWithoutExtension(mapPath);
            string name = string.IsNullOrWhiteSpace(title) ? file : title;
            string path = Path.Combine(directory,
                file + " " + Guid.NewGuid().ToString("N")[..8] + C3MatchContainer.Extension);
            // Our own map continues its world snapshot; nothing else reads it.
            IWorldSource source;
            C3WorldSnapshot? continued = null;
            if (C3MapFiles.IsMap(mapPath))
                (source, continued) = await C3WorldSnapshot.OpenAsync(gameRoot, install, mapPath, cancellationToken);
            else throw new NotSupportedException("This build imports no original .map files.");
            using C3WorldSnapshot? map = continued;
            var steps = new C3StepTimes();
            WorldBootstrap bootstrap = await source.OpenAsync(cancellationToken);
            if (continued != null && bootstrap.Blueprint.Participants.Count(player => !C3MercenaryPlayer.Is(player)) < 2)
                throw new C3MapUnplayableException();
            steps.Mark("open");
            await Task.Run(() => RemoveOlder(directory), cancellationToken);
            steps.Mark("remove older");
            try
            {
                await WriteAsync(gameRoot, source, bootstrap, continued, path, name, install, steps, cancellationToken);
                await Task.Run(() => Finish(path, bootstrap, sides, minimap, preview), cancellationToken);
                steps.Mark("names and minimap");
            }
            catch
            {
                try
                {
                    C3MatchFiles.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    UnityEngine.Debug.LogWarning($"C3 cannot remove the failed import {path}: {exception.Message}");
                }

                throw;
            }

            UnityEngine.Debug.Log(FormattableString.Invariant(
                $"C3 import: {name} ({new FileInfo(path).Length / 1e6:0.00} MB) in {steps}."));
            return path;
        }

        private static async Task WriteAsync(string gameRoot, IWorldSource source, WorldBootstrap bootstrap, C3WorldSnapshot? continued,
            string path, string name, C3GameInstallation install, C3StepTimes steps, CancellationToken cancellationToken)
        {
            var recording = new C3ReplayRecording(path);
            recording.Attach(source, bootstrap);
            var roster = new C3MatchRoster(bootstrap.Blueprint.Participants
                .Where(participant => !C3MatchRoster.IsNeutral(participant))
                .Select(participant => new C3RosterCountry(participant.SlotId, null)).ToArray(),
                Array.Empty<C3MatchPlayer>(), hosted: true);
            // Within each frame's budget, so the paper over the list stays alive.
            C3ServerSession server = await C3WorldFactory.PrepareServerAsync(new MatchId(Guid.NewGuid()), bootstrap, roster,
                C3FrameBudget.ForLoading(null), cancellationToken, recording, continued,
                // The map's own sky, which a match on it starts from.
                new C3ServerOptions { Install = install, Map = new C3MapState { Authoring = true } });
            steps.Mark("materialize");
            try
            {
                // The one step that holds the main thread; the
                // materialization yields between frames.
                server.World.GetExistingSystemManaged<InitializationSystemGroup>()?.Update();
                server.World.EntityManager.CompleteAllTrackedJobs();
                steps.Mark("first update");
                C3StartingSet.Add(server.World.EntityManager, server.Bootstrap, server.Bootstrap.StartRules, gameRoot, install,
                    server.Bootstrap.Territory.Starts);
                // Custom Game and rooms keep the map's own resources (From map) or replace them.
                C3Rules.Change(server.World.EntityManager,
                    bootstrap.StartRules.WithResources(bootstrap.Catalogs.Presets.FromMap.Id));
                C3ReplayRecorder recorder = server.Recorder ??
                    throw new InvalidDataException("The map's world cannot be recorded.");
                var written = new TaskCompletionSource<ulong?>(TaskCreationOptions.RunContinuationsAsynchronously);
                recorder.Snapshot(C3SaveKind.Save, name, answer => written.TrySetResult(answer.SnapshotTick));
                if (await written.Task is null) throw new InvalidDataException("The map's world snapshot could not be written.");
                steps.Mark("snapshot");
            }
            finally
            {
                await server.DisposeAsync();
                steps.Mark("dispose");
            }
        }

        private static void Finish(string path, WorldBootstrap bootstrap, IReadOnlyDictionary<string, string>? sides,
            byte[]? minimap, byte[]? preview)
        {
            using var file = new C3MatchDatabase(path, writable: true);
            file.Transaction(() =>
            {
                foreach (WorldParticipant participant in bootstrap.Blueprint.Participants)
                {
                    string side = sides != null && sides.TryGetValue(participant.DisplayName, out string? named)
                        ? named
                        : string.Empty;
                    file.Execute("UPDATE players SET name=@p1 WHERE slot=@p2", side, (long)participant.SlotId.Value);
                }

                if (minimap != null) C3MatchContainer.AppendImage(file, "minimap", 0, minimap);
                if (preview != null) C3MatchContainer.WritePreview(file, preview);
            });
        }

        // Imports an earlier pick made; one still open (a match continuing
        // it, a file still being sent) stays for the next.
        private static void RemoveOlder(string directory)
        {
            System.IO.Directory.CreateDirectory(directory);
            foreach (string file in System.IO.Directory.EnumerateFiles(directory))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    UnityEngine.Debug.Log($"C3 keeps the earlier import {Path.GetFileName(file)}: {exception.Message}");
                }
            }
        }
    }
}
