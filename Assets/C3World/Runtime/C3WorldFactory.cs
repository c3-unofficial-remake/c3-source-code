// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using C3Bot;
using C3Navigation;
using C3Runtime;
using Unity.Collections;
using Unity.Entities;
using C3Net;
using C3Replication;

namespace C3World
{
    internal static class C3WorldFactory
    {
        // A continued match materializes the snapshot's genesis and
        // restores the snapshot before anything runs.
        public static C3ServerSession PrepareServer(
            MatchId matchId,
            WorldBootstrap bootstrap,
            C3MatchRoster roster,
            C3ReplayRecording? recording = null,
            C3WorldSnapshot? continued = null,
            C3ServerOptions? options = null,
            C3LoadProgress? progress = null)
            => PrepareServerAsync(matchId, bootstrap, roster, budget: null,
                CancellationToken.None, recording, continued, options, progress).GetAwaiter().GetResult();

        // Its materialization reports to progress, else to the budget's.
        public static async ValueTask<C3ServerSession> PrepareServerAsync(
            MatchId matchId,
            WorldBootstrap bootstrap,
            C3MatchRoster roster,
            C3FrameBudget? budget,
            CancellationToken cancellationToken,
            C3ReplayRecording? recording = null,
            C3WorldSnapshot? continued = null,
            C3ServerOptions? options = null,
            C3LoadProgress? progress = null,
            bool replacing = false)
        {
            options ??= new C3ServerOptions();
            roster = roster.WithBotAddons(options.OfferedBots);
            CanonicalWorldGenesis worldGenesis = bootstrap.Baseline;
            bootstrap = continued?.Bootstrap(bootstrap, keepTerrain: replacing) ?? bootstrap;
            if (recording != null) recording.ContinuedTick = continued?.Tick;
            World world = CreateWorld(
                $"C3 Server {matchId}",
                WorldFlags.GameServer,
                WorldSystemFilterFlags.ServerSimulation);
            C3ServerSession? session = null;
            try
            {
                DetachFromGlobalState(world);
                ConfigureCatalogs(world, bootstrap.Catalogs);
                ConfigureServerTiming(world, bootstrap.Blueprint.Timing);
                C3Gameplay.C3SimulationOptions.Set(world.EntityManager, options.Simulation);
                session = new(
                    NewSessionId(),
                    world,
                    bootstrap,
                    options,
                    worldGenesis);
                C3NavigationMapInstance navigation = await C3CanonicalWorldMaterializer
                    .MaterializeServerAsync(
                    world,
                    bootstrap,
                    budget,
                    progress ?? budget?.Progress,
                    cancellationToken);
                session.AttachNavigation(navigation);
                MarkMaterialized(world, continued, bootstrap);
                AttachServerEndpoints(session, matchId, bootstrap, roster, recording, continued, replacing);
                session.CollectTickTimings();
                if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
                if (!replacing && continued?.Terrain != null) options.Map.MarkTerrainEdited();
                return session;
            }
            catch (Exception failure)
            {
                try
                {
                    if (session != null) await session.DisposeAsync();
                    else DisposeFailedWorld(world);
                }
                catch (Exception disposal)
                {
                    throw new AggregateException(failure, disposal);
                }
                throw;
            }
        }

        public static C3ClientSession PrepareClient(
            MatchId matchId,
            C3WorldCatalogs catalogs,
            C3JoinCredential credential,
            C3Process process)
        {
            World world = CreateWorld(
                $"C3 Client {matchId}",
                WorldFlags.GameClient,
                WorldSystemFilterFlags.ClientSimulation |
                    WorldSystemFilterFlags.Presentation);
            try
            {
                DetachFromGlobalState(world);
                world.CreateSystemManaged<C3Objects.C3ClientRootsSystem>().Initialize(process);
                ConfigureCatalogs(world, catalogs);
                world.EntityManager.CreateSingleton(C3MatchTime.RealTime);
                world.EntityManager.CreateSingleton(new C3MatchElapsedTime());
                world.GetExistingSystemManaged<C3ClientContentStreamingSystem>().ConfigureClient(Transport(world));
                return C3ClientSession.Start(NewSessionId(), world, credential, process.UserData.Working);
            }
            catch
            {
                DisposeFailedWorld(world);
                throw;
            }
        }

        public static void ConnectOffline(
            C3ServerSession server,
            C3ClientSession client)
        {
            Transport(server.World).ConnectInProcess(Transport(client.World));
        }

        // A client's in-process server replaced by one built from snapshot
        // (Continue's server, on origin, the bootstrap the match opened
        // with). The client keeps its world: its replica waits for a snapshot
        // as a seeking replay's does, keeping drawn what it still holds, and
        // it joins the new server, which sends that snapshot without the
        // bootstrap the client already holds.
        // A transaction: previous serves until the client joined the next,
        // and stays the caller's to dispose last, once it took the next in
        // its place. A failure or cancellation before that disposes the next
        // and leaves the client joined to previous again.
        internal static async ValueTask<(C3ServerSession Server, double[] Timings)> ReplaceServerAsync(MatchId matchId,
            C3ServerSession previous, C3ClientSession client, WorldBootstrap origin, C3WorldSnapshot snapshot,
            CancellationToken cancellationToken, Action? committing = null, Action<bool>? moved = null)
        {
            // The swap's phases in milliseconds: edited terrain read, server
            // built from the snapshot, client reset, client moved over
            // (C3Scenarios.EditorPlayMode reports them).
            var phases = System.Diagnostics.Stopwatch.StartNew();
            var timings = new double[4];
            C3JoinCredential credential = client.Players.Credential;
            string name = client.Players.Player is int player ? client.Roster.Players[player].Name : C3MatchRoster.DefaultPlayerName;
            // The replacement server stands on previous's edited terrain, which
            // the client keeps too; any saved terrain difference is applied
            // through the local callback after the swap.
            WorldTerrainBlueprint terrain = C3MapFiles.Edited(previous.World.EntityManager, previous.Bootstrap.Blueprint.Terrain);
            timings[0] = phases.Elapsed.TotalMilliseconds;
            CanonicalWorldBlueprint blueprint = origin.Blueprint;
            var edited = new WorldBootstrap(origin.Catalogs, origin.Catalog,
                new CanonicalWorldBlueprint(blueprint.Timing, terrain, blueprint.Environment, blueprint.Participants),
                previous.WorldGenesis, origin.StartRules, origin.StartingGrants, origin.Territory, origin.StartingResources,
                origin.Elimination, origin.Preview, startingResearch: origin.StartingResearch, mission: origin.Mission);
            C3ServerSession next = await PrepareServerAsync(matchId, edited, snapshot.Seat(credential, name), budget: null,
                cancellationToken, continued: snapshot, options: previous.Options, replacing: true);
            timings[1] = phases.Elapsed.TotalMilliseconds - timings[0];
            bool left = false;
            C3WorldSky sky = default;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                committing?.Invoke();
                sky = previous.Editing.Map.Sky;
                // Apply any queued in-process terrain patches so client terrain
                // matches previous's before SwitchSource clears the queue.
                client.World.GetExistingSystemManaged<C3ClientTemporalSamplingSystem>()?.FlushTerrainPatches();
                double reset = phases.Elapsed.TotalMilliseconds;
                // Packets already queued on Play's link belong to the retired
                // server: they go with the link, before the replica resets.
                left = true;
                try { Transport(previous.World).Disconnect(Transport(client.World).InProcessPeerId); }
                finally { moved?.Invoke(true); }
                client.SwitchSource();
                timings[2] = phases.Elapsed.TotalMilliseconds - reset;
                double joined = phases.Elapsed.TotalMilliseconds;
                // The joining client is sent the sky at once: rebased first.
                next.Editing.RebaseSky();
                Rejoin(next, client, "the replaced server");
                timings[3] = phases.Elapsed.TotalMilliseconds - joined;
                return (next, timings);
            }
            catch (Exception failure)
            {
                Exception? disposal = null;
                try { await next.DisposeAsync(); }
                catch (Exception exception) { disposal = exception; }
                if (left)
                {
                    try
                    {
                        previous.Editing.Map.RestoreSky(sky);
                        client.SwitchSource();
                        Rejoin(previous, client, "its server again");
                        // The same client, loaded as before: the seat is not
                        // a reconnect that waits for a new load.
                        client.Control.ReportLoadedAgain();
                        moved?.Invoke(false);
                    }
                    catch (Exception restore)
                    {
                        throw new AggregateException("The replaced server failed and the client could not rejoin its own.",
                            disposal == null ? new[] { failure, restore } : new[] { failure, restore, disposal });
                    }
                }

                if (disposal != null) throw new AggregateException(failure, disposal);
                throw;
            }
        }

        // The client, whose replica a recording played in place took, joins
        // its own server again as a new peer, sent a whole snapshot: nothing
        // its old link still had for it reaches the reset replica.
        internal static void RejoinOwn(C3ServerSession server, C3ClientSession client)
        {
            Transport(server.World).ClearInProcessPacketHook();
            Transport(server.World).Disconnect(Transport(client.World).InProcessPeerId);
            client.SwitchSource();
            Rejoin(server, client, "its server again");
            client.Control.ReportLoadedAgain();
        }

        // The client joins server in process with the bootstrap it holds,
        // and is sent a whole snapshot.
        private static void Rejoin(C3ServerSession server, C3ClientSession client, string what)
        {
            ConnectOffline(server, client);
            int peer = Transport(client.World).InProcessPeerId;
            if (!server.Players.IsJoined(peer) || !Transport(server.World).TryGetConnection(peer, out Entity connection))
                throw new InvalidOperationException($"The client could not join {what}.");
            server.World.EntityManager.RemoveComponent<C3NetworkBootstrapSendState>(connection);
            server.World.EntityManager.AddComponent<C3NetworkNeedsEntitySnapshot>(connection);
        }

        // signals: what its peer-to-peer connections signal through.
        public static ushort Listen(
            C3ServerSession server,
            NetworkListenEndpoint endpoint,
            C3PeerSignals? signals = null,
            bool peers = false)
        {
            if (!endpoint.IsValid)
            {
                throw new ArgumentException(
                    "The listen endpoint is invalid.",
                    nameof(endpoint));
            }

            return Transport(server.World).Listen(endpoint, signals: signals, peers: peers);
        }

        // The pre-join connection becomes the client's match connection.
        public static void Adopt(C3ClientSession client, C3PreJoinClient connection) =>
            Transport(client.World).Adopt(connection);

        public static void Connect(
            C3ClientSession client,
            NetworkConnectEndpoint endpoint,
            C3PeerSignals? signals = null)
        {
            if (!endpoint.IsValid)
            {
                throw new ArgumentException(
                    "The connect endpoint is invalid.",
                    nameof(endpoint));
            }

            Transport(client.World).Connect(endpoint, signals: signals);
        }

        private static WorldSessionId NewSessionId() => new(Guid.NewGuid());

        // What a save may name instead of saving starts here: whatever is
        // written after, staging and server hooks included, is newer.
        private static void MarkMaterialized(World world, C3WorldSnapshot? continued, WorldBootstrap bootstrap)
        {
            world.EntityManager.CreateSingleton(
                new C3WorldSnapshotBaseline { Version = world.EntityManager.GlobalSystemVersion },
                "C3 World Snapshot Baseline");
            C3SnapshotVersionSystem.Advance(world);
            if (continued == null) return;
            continued.Restore(world);
            // The fog groups are the match's participants', as its clients
            // derive them: a side the snapshot lacks (the editor's on a
            // save) gets its own, and each side keeps its saved balloon.
            using (EntityQuery visionTeams = world.EntityManager.CreateEntityQuery(ComponentType.ReadWrite<C3Gameplay.C3VisionTeam>()))
            {
                DynamicBuffer<C3Gameplay.C3VisionTeam> teams =
                    world.EntityManager.GetBuffer<C3Gameplay.C3VisionTeam>(visionTeams.GetSingletonEntity());
                var revealed = new System.Collections.Generic.HashSet<uint>();
                foreach (C3Gameplay.C3VisionTeam team in teams)
                    if (team.Revealed) revealed.Add(team.PlayerSlot);
                teams.Clear();
                foreach (C3Gameplay.C3VisionTeam team in C3Gameplay.C3VisionTeam.Assign(bootstrap.Blueprint.Participants))
                {
                    C3Gameplay.C3VisionTeam kept = team;
                    kept.Revealed = revealed.Contains(team.PlayerSlot);
                    teams.Add(kept);
                }
            }
            // A map keeps the objects of a side without a start (C3MapFiles.Capture);
            // that side is no player of the match, so they sit it out.
            EntityManager manager = world.EntityManager;
            var players = new System.Collections.Generic.HashSet<PlayerSlotId>();
            foreach (WorldParticipant participant in bootstrap.Blueprint.Participants) players.Add(participant.SlotId);
            using EntityQuery owned = manager.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityOwner>());
            using NativeArray<Entity> entities = owned.ToEntityArray(Allocator.Temp);
            using NativeArray<WorldEntityOwner> owners = owned.ToComponentDataArray<WorldEntityOwner>(Allocator.Temp);
            using var off = new NativeList<Entity>(Allocator.Temp);
            for (int index = 0; index < owners.Length; index++)
                if (owners[index].SlotId.IsValid && !players.Contains(owners[index].SlotId)) off.Add(entities[index]);
            if (off.IsEmpty) return;

            // An occupant can still belong to a side in play when its host is omitted.
            int omitted = off.Length;
            C3ObjectEditAuthority.AddOccupants(manager, off);
            for (int index = omitted; index < off.Length; index++)
            {
                Entity unit = off[index];
                if (manager.GetComponentData<C3Gameplay.C3LifeState>(unit).IsAlive)
                    C3Gameplay.C3EconomyAuthority.Counted(manager, unit, continued.Tick, -1);
            }
            manager.DestroyEntity(off.AsArray());
        }

        private static void AttachServerEndpoints(
            C3ServerSession session,
            MatchId matchId,
            WorldBootstrap bootstrap,
            C3MatchRoster roster,
            C3ReplayRecording? recording,
            C3WorldSnapshot? continued,
            bool replacing = false)
        {
            C3NetworkTransportSystem transport = Transport(session.World);
            C3ServerContentStreamingSystem streaming =
                session.World.GetExistingSystemManaged<C3ServerContentStreamingSystem>();
            streaming.ConfigureServer(bootstrap, transport.Disconnect, transport);
            session.WatchTerrain(() => streaming.TerrainEdited(
                () => C3MapFiles.Edited(session.World.EntityManager, bootstrap.Blueprint.Terrain)));
            session.World.GetExistingSystemManaged<C3ServerReplicationSystem>().Pacing = transport;
            C3MatchPlayersServer players = C3MatchPlayersServer.Start(
                session,
                transport,
                roster,
                bootstrap.Blueprint.Participants);
            var views = session.World.GetExistingSystemManaged<C3ServerPlayerViewSystem>();
            views.Configure(players);
            // Before the recorder, whose observer is sent the backlog at once.
            if (continued != null && views.Chat.Count > 0) views.SeatChat(continued.SavedSeats(), players.RestoredWriter);
            C3CommandSet commands = C3CommandSet.Create(C3CommandSide.Server, "/");
            C3ServerCommands.Register(commands,
                new C3ServerCommandContext(session.World, () => session.Recorder, session.Options.Install?.Addons));
            C3MatchControlServer control = C3MatchControlServer.Start(
                session,
                transport,
                players,
                matchId,
                bootstrap.Blueprint.Timing.SimulationTicksPerSecond,
                bootstrap.StartRules,
                bootstrap.Catalogs.Presets.Speeds[bootstrap.StartRules.GameSpeed].Speed,
                commands);
            session.World.GetExistingSystemManaged<C3PreJoinServerSystem>().Configure(players, control, session.Options.Map);
            session.World.GetExistingSystemManaged<C3AbsenceTimeoutSystem>().Configure(players, control);
            session.AttachMatchControl(players, control, C3DebugServer.Start(session, transport), replacing);
            if (session.Options.Scripts is { } roomScripts)
            {
                roomScripts.Serve(session);
                session.Options.Scripts = null;
            }
            C3MissionRuntimeSystem missionRuntime = session.World.GetExistingSystemManaged<C3MissionRuntimeSystem>();
            missionRuntime.Configure(session, bootstrap, transport, players, control, session.Options.MissionDifficulty);
            missionRuntime.CheckpointSaveRequested += () => session.Recorder?.RequestAutosave();
            missionRuntime.CheckpointLoadRequested += () =>
            {
                if (session.Recorder is { } recorder) recorder.RequestCheckpointLoad(missionRuntime.CompleteCheckpointLoad);
                else missionRuntime.CompleteCheckpointLoad(null);
            };
            C3BotSystem bots = session.World.GetExistingSystemManaged<C3BotSystem>();
            if (session.Options.BotOrderDelayTicks is { } delay)
                bots.OrderDelayTicks = delay;
            bots.ServeSeats(roster, players, bootstrap.Blueprint.Participants, bootstrap.Preview,
                session.Options.Install?.Addons, session.Options.Settings, session.Options.BotSeed, () => session.Recorder,
                skipAutoSeat: bootstrap.Mission is { IsBattle: false });
            missionRuntime.SyncAiSeats();
            if (recording?.World != null)
            {
                // Recording never stops a match.
                try
                {
                    session.AttachRecorder(C3ReplayRecorder.Start(session, transport, players, recording));
                }
                catch (Exception exception)
                {
                    UnityEngine.Debug.LogError($"C3 plays this match without recording it: {exception}");
                }
            }
            C3SpectatorStreamServerSystem spectatorStream =
                session.World.GetExistingSystemManaged<C3SpectatorStreamServerSystem>();
            spectatorStream.Configure(session, players, control);
            session.AttachSpectatorStream(spectatorStream);
        }

        private static void ConfigureCatalogs(
            World world,
            C3WorldCatalogs catalogs)
        {
            if (catalogs == null)
            {
                throw new ArgumentNullException(nameof(catalogs));
            }

            C3WorldCatalogAccess.Set(world, catalogs);
            Entity entity = world.EntityManager.CreateEntity();
            world.EntityManager.AddComponentData(
                entity,
                new C3Gameplay.C3NationUnitCatalogReference
                {
                    Blob = world.GetOrCreateSystemManaged<C3Gameplay.C3WorldCatalogLifetimeSystem>()
                        .Hold(catalogs.NationUnits)
                });
            world.EntityManager.SetName(entity, "C3 World Catalogs");
        }

        private static void ConfigureServerTiming(
            World world,
            SimulationTimingPolicy timing)
        {
            world.EntityManager.CreateSingleton(new C3SimulationClock
            {
                Tick = 0,
                TicksPerSecond = timing.SimulationTicksPerSecond,
                ReplicationTicksPerSecond = timing.SnapshotsPerSecond
            });
            world.EntityManager.CreateSingleton(C3MatchTime.RealTime);
            world.EntityManager.CreateSingleton(new C3MatchElapsedTime());
            world.EntityManager.CreateSingleton(new C3MatchSky());
            SimulationSystemGroup simulation =
                world.GetExistingSystemManaged<SimulationSystemGroup>();
            float fixedTimestep = 1f / timing.SimulationTicksPerSecond;
            world.MaximumDeltaTime = C3WorldSession.ServerMaximumDeltaTime(
                timing.SimulationTicksPerSecond, C3MatchSpeeds.RealTime);
            simulation.RateManager = new C3FixedRateManager(fixedTimestep);
        }

        private static World CreateWorld(
            string name,
            WorldFlags flags,
            WorldSystemFilterFlags systemFilter)
        {
            World world = new(name, flags);
            try
            {
                NativeList<SystemTypeIndex> systems =
                    DefaultWorldInitialization.GetAllSystemTypeIndices(systemFilter);
                DefaultWorldInitialization.AddSystemsToRootLevelSystemGroups(world, systems);
                return world;
            }
            catch
            {
                DisposeFailedWorld(world);
                throw;
            }
        }

        private static C3NetworkTransportSystem Transport(World world) =>
            world.GetExistingSystemManaged<C3NetworkTransportSystem>() ??
            throw new InvalidOperationException(
                $"World {world.Name} has no network transport system.");

        private static void DetachFromGlobalState(World world)
        {
            if (ScriptBehaviourUpdateOrder.IsWorldInCurrentPlayerLoop(world))
            {
                ScriptBehaviourUpdateOrder.RemoveWorldFromCurrentPlayerLoop(world);
            }

            if (ReferenceEquals(World.DefaultGameObjectInjectionWorld, world))
            {
                World.DefaultGameObjectInjectionWorld = null!;
            }
        }

        private static void DisposeFailedWorld(World world)
        {
            if (world == null || !world.IsCreated)
            {
                return;
            }

            DetachFromGlobalState(world);
            world.Dispose();
        }
    }
}
