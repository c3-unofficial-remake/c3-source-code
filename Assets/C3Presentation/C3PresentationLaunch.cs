// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3World;
using C3Net;

namespace C3Presentation
{
    public static class C3PresentationLaunch
    {
        // Local play records the profile's name, the one rooms match a
        // save's humans by.
        private static string ProfileName(C3Process process) =>
            C3Lobby.C3LobbyState.ClipName(process.Settings.Current.EffectivePlayerName);

        // A new match file, one per match; null when
        // the folder cannot be prepared, and the match plays unrecorded.
        public static C3ReplayRecording? NewRecording(C3Process process) =>
            C3MatchFiles.NewMatchFile(process.UserData) is { } path ? Recording(process, path) : null;

        // The recording of a match this process serves in process.
        public static C3ReplayRecording Recording(C3Process process, string path) =>
            new(path)
            {
                AutosaveSeconds = C3MatchSave.LocalAutosaveSeconds(process),
                CheckpointsKept = process.Config.Server.CheckpointsKept,
                SavesAs = true
            };


        public static OfflineMatchLaunch CreateOffline(C3Process process,
            C3MatchWorldSource source, bool record = true)
        {
            return new OfflineMatchLaunch(
                source,
                input => C3PresentationAttachment.PrepareAsync(process, source, input))
            {
                LocalName = ProfileName(process),
                Recording = record ? NewRecording(process) : null,
                ServerOptions = C3ServerOptions.From(process)
            };
        }

        public static OfflineMatchLaunch CreateOffline(C3Process process,
            C3GeneratedWorldSource source, bool record = true)
        {
            return new OfflineMatchLaunch(
                source,
                input => C3PresentationAttachment.PrepareAsync(process, source, input))
            {
                LocalName = ProfileName(process),
                Recording = record ? NewRecording(process) : null,
                ServerOptions = C3ServerOptions.From(process)
            };
        }


        // The child generates the map from the setup.
        // The client joins as the local player with a credential it generates.
        public static C3ServerProcessLaunch CreateServerProcess(C3Process process,
            string gameRoot,
            C3MatchSetup setup,
            C3ServerProcessOptions server,
            bool record = true)
        {
            if (record) server.ReplayPath ??= C3MatchFiles.NewMatchFile(process.UserData);
            server.AutosaveSeconds ??= C3MatchSave.LocalAutosaveSeconds(process);
            server.CheckpointsKept ??= process.Config.Server.CheckpointsKept;
            C3JoinCredential credential = C3JoinCredential.Generate();
            return FromChild(process, C3ServerProcessStartInfo.ForSetup(server, gameRoot, setup, credential,
                ProfileName(process)), credential, gameRoot);
        }

        // The client loads the match's world from its child, as every player
        // loads it from the match server. rules: those
        // a continued save goes on under. process: a child already started;
        // else the menu's standby child takes the match when it can, or the
        // launch starts one of its own.
        internal static C3ServerProcessLaunch FromChild(C3Process process, C3ServerProcessStartInfo server,
            C3JoinCredential credential, string gameRoot, C3MatchRules? rules = null, C3ServerProcess? child = null)
        {
            server = server.With(C3ServerProcessSettings.AddonArguments(process));
            if (child == null && process.Standby.Take(server) is { } standby)
            {
                standby.Begin(server);
                child = standby;
            }

            return new C3ServerProcessLaunch(server, credential, async (started, cancellationToken) =>
            {
                IWorldSource source = await C3LanMatchLaunch.FetchWorldAsync(process, gameRoot, started, credential, rules,
                    cancellationToken);
                return (source, input => C3PresentationAttachment.PrepareAsync(process, source, input));
            }, child) { ServerOptions = C3ServerOptions.From(process) };
        }

        // The world a replay was recorded on, from its file alone; never the
        // maps folder or the generator.
        public static async Task<C3MatchWorldSource> OpenReplayWorldAsync(C3Process process, string gameRoot,
            string replayPath,
            CancellationToken cancellationToken)
        {
            using C3MatchContainerReader archive = await Task.Run(() => C3MatchContainerReader.Open(replayPath),
                cancellationToken);
            C3ReplayFeed.RequireReplay(archive.Meta);
            return await OpenWorldAsync(process, gameRoot, archive);
        }

        // The world of any match file, a map-only one included. The world
        // format is our own schema, so any build that reads its version
        // opens it.
        public static async Task<C3MatchWorldSource> OpenMatchWorldAsync(C3Process process, string gameRoot, string path,
            CancellationToken cancellationToken)
        {
            using C3MatchContainerReader archive = await Task.Run(() => C3MatchContainerReader.Open(path),
                cancellationToken);
            return await OpenWorldAsync(process, gameRoot, archive);
        }

        // A saved match continued from a checkpoint (the last saved without
        // a tick), on the world its file carries. rules: the chosen rules,
        // of which it takes those a continued match may change; null keeps
        // the checkpoint's.
        public static async Task<OfflineMatchLaunch> OpenContinuedAsync(C3Process process, string gameRoot, string path,
            CancellationToken cancellationToken, ulong? tick = null, C3MatchRules? rules = null)
        {
            (C3MatchWorldSource source, C3WorldSnapshot snapshot) = await C3WorldSnapshot.OpenAsync(gameRoot, process.Install, path,
                cancellationToken, tick, rules: rules?.ContinueMap());
            return new OfflineMatchLaunch(source, input => C3PresentationAttachment.PrepareAsync(process, source, input))
            {
                Continued = snapshot,
                LocalName = ProfileName(process),
                ServerOptions = C3ServerOptions.From(process)
            };
        }

        // The child continues the save itself; this client loads the save's
        // world from it and joins with a credential it generates. countries:
        // the save's countries as Custom Game seated them, else its saved
        // roster.
        public static async Task<C3ServerProcessLaunch> CreateContinuedServerProcessAsync(C3Process process,
            string gameRoot, string path,
            C3ServerProcessOptions server, CancellationToken cancellationToken,
            IReadOnlyList<C3RosterCountry>? countries = null, ulong? tick = null, C3MatchRules? rules = null)
        {
            server.AutosaveSeconds ??= C3MatchSave.LocalAutosaveSeconds(process);
            server.CheckpointsKept ??= process.Config.Server.CheckpointsKept;
            (C3MatchRules saved, C3AddonNeed[] addons, bool unplayed) = await Task.Run(() =>
            {
                using C3MatchContainerReader archive = C3MatchContainerReader.Open(path);
                return (C3WorldSnapshot.ReadRules(archive, tick), C3MatchAddons.Needs(archive.Meta.addons), !archive.Meta.played);
            }, cancellationToken);
            C3JoinCredential credential = C3JoinCredential.Generate();
            return FromChild(process,
                countries != null
                    ? C3ServerProcessStartInfo.ForContinue(server, gameRoot, path,
                        C3MatchRoster.Local(countries, credential, ProfileName(process)), tick: tick, rules: rules)
                    : C3ServerProcessStartInfo.ForContinue(server, gameRoot, path, credential, ProfileName(process), tick),
                credential, gameRoot, rules is { } chosen
                    ? saved.Continued(chosen,
                        (await C3WorldCatalogLoader.SavedPresetsAsync(process.Install, addons, cancellationToken)).IsFromMap(saved),
                        unplayed)
                    : saved);
        }

        private static Task<C3MatchWorldSource> OpenWorldAsync(C3Process process, string gameRoot,
            C3MatchContainerReader archive) =>
            C3MatchWorldSource.OpenAsync(gameRoot, process.Install, archive);

        public static ReplayLaunch CreateReplay(C3Process process, string replayPath, C3MatchWorldSource source) =>
            new(replayPath, source, input => C3PresentationAttachment.PrepareAsync(process, source, input));

        public static SpectatorStreamLaunch CreateSpectatorStream(C3Process process, C3SpectatorStreamClient stream,
            IWorldSource source) =>
            new(stream, source, input => C3PresentationAttachment.PrepareAsync(process, source, input));

        public static RemoteClientLaunch CreateRemote(C3Process process,
            IWorldSource source,
            NetworkConnectEndpoint endpoint,
            C3JoinCredential credential)
        {
            return new RemoteClientLaunch(
                source,
                endpoint,
                credential,
                input => C3PresentationAttachment.PrepareAsync(process, source, input));
        }
    }
}
