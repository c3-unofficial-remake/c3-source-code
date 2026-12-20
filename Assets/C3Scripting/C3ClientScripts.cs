// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Bot;
using C3Gameplay;
using C3Lua;
using C3Objects;
using C3Presentation;
using C3Replication;
using C3Terrain;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace C3Scripting
{
    // The client match runtime: one per presented
    // client match session, made at match start and gone at its end. It
    // sees what the player sees: the replica through fogged entity sets,
    // the selection and the camera; it commands as the local player through
    // the player's command gateway.
    // A ferry's landing (client.landings): the ferry, where its hull ends,
    // the shore spot it lands at or faces, and whether it moors there.
    [C3LuaRecord]
    internal sealed class C3ScriptLanding
    {
        public double Id;
        public float2 Hull;
        public float2 Spot;
        public bool Moors;
    }

    // What a client runtime reaches of its match's presentation, each null
    // while there is none: the camera rig, the HUD, the controller that
    // turns the player's pointer and keys into orders, the camera the
    // pointer looks through, the replay or spectator controls, and, for a
    // test, where its captures go.
    internal sealed class C3ClientView
    {
        public Func<C3TerrainCameraController?> Rig = () => null;
        public Func<C3SpectatorControlsPresenter?> Spectator = () => null;
        public Func<UnitControlView?> Hud = () => null;
        public Func<C3FormationCommandController?> Orders = () => null;
        public Func<Camera?> Screen = () => null;
        public Func<string, CancellationToken, Task<string?>>? Capture;
    }

    [C3ScriptGlobal("client", Enums = new[]
    {
        typeof(C3GameplayCapabilityFlags), typeof(C3ObjectUsage), typeof(C3ObjectMedium), typeof(C3GameplayMovementClassification),
        typeof(C3UnitActivityKind), typeof(C3LogMessage), typeof(C3ReplicatedEventKind), typeof(C3ExplosionMedium),
        typeof(C3SelectionGroup), typeof(C3EntityColumn), typeof(C3EntityComponent), typeof(C3EntityField), typeof(C3EntityOp)
    })]
    internal sealed partial class C3ClientScripts : IDisposable
    {
        private const long MemoryBytes = 128L << 20;
        // The most an addon's client entry may run.
        private const double EntrySeconds = 30;

        private C3ClientSession? client;
        private C3ClientView view = new();
        private C3Runtime.C3Process? process;
        private C3ScriptSets? sets;
        private C3ScriptHost? host;
        private bool owned;
        private string userScripts = string.Empty;
        private C3ScriptFrames? frames;
        // chosen: the living objects that can be selected, which a plan over
        // the selection reads by their bits of C3Selected.
        private EntityQuery living, selected, chosen, clocks;

        // The runtime of a presented match with its addons, reaching the
        // presentation through view; @pkg and exec's files are the user's
        // scripts folder. Made, it runs every package's client entry, the
        // core packages' first, then in load order. It slices once a frame by itself.
        public static C3ClientScripts Create(C3Runtime.C3Process process, C3ClientSession client, C3ClientView view)
        {
            string userScripts = process.UserData.Scripts;
            System.IO.Directory.CreateDirectory(userScripts);
            var scripts = new C3ClientScripts { owned = true, userScripts = userScripts };
            var sets = new C3ScriptSets();
            scripts.sets = sets;
            C3Runtime.C3AddonSet addons = ((C3ObjectCatalog)C3WorldCatalogAccess.Get(client.World.EntityManager).Objects).Assets.Addons;
            (string Alias, string Folder)[] mounted = C3LuaState.Packages(addons).ToArray();
            try
            {
                C3ScriptHost host = C3ScriptHost.Create("client", userScripts, MemoryBytes, scripts.Seconds, binder =>
                {
                    sets.Bind(binder);
                    scripts.Bind(binder);
                }, mounted);
                scripts.host = host;
                sets.Attach(host);
                scripts.Attach(host, sets, process, client, view);
                // An addon's UI failing leaves the match playing, and the later entries run.
                foreach (C3Runtime.C3Addon layer in addons.Layers)
                    if (layer.Manifest.Entry?.Client is { } entry)
                        try
                        {
                            host.Enter($"@{layer.Id}/{System.IO.Path.ChangeExtension(entry, null).Replace('\\', '/')}", EntrySeconds);
                        }
                        catch (C3LuaException exception)
                        {
                            Debug.LogError($"The addon {layer.Id}'s client entry failed: {exception.Message}");
                        }
                var driver = new GameObject("C3 Client Scripts");
                UnityEngine.Object.DontDestroyOnLoad(driver);
                scripts.frames = driver.AddComponent<C3ScriptFrames>();
                scripts.frames.Tick = scripts.Frame;
            }
            catch
            {
                scripts.Dispose();
                throw;
            }
            return scripts;
        }

        // Joins a runtime made apart and bound with Bind (the test
        // runtime's): the session it serves, and the runtime's sets.
        internal void Attach(C3ScriptHost runtime, C3ScriptSets runtimeSets, C3Runtime.C3Process game, C3ClientSession session,
            C3ClientView presentation)
        {
            host = runtime;
            sets = runtimeSets;
            process = game;
            Serve(session, presentation);
        }

        // Serves another client session from now on (a test's second client).
        internal void Serve(C3ClientSession session, C3ClientView presentation)
        {
            DisposeQueries();
            client = session;
            view = presentation;
            EntityManager entities = session.World.EntityManager;
            living = entities.CreateEntityQuery(
                ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<C3NationUnitIndex>());
            selected = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Selected>(), ComponentType.ReadOnly<WorldEntityIdentity>());
            chosen = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldEntityOwner, LocalTransform, C3NationUnitIndex>().WithAll<C3Selected>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState).Build(entities);
            clocks = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
        }

        // The reach of a scenario or a test over the player's camera,
        // screen, interface and input. An addon's runtime (Create) has none of
        // it: a room's host ships its common addons to every joiner, whose
        // client entries run there.
        private void Staged(string name)
        {
            if (owned) throw new C3LuaException($"client.{name} belongs to a scenario; an addon's runtime cannot use it.");
        }

        // A line the chat's /exec runs (C3ScriptHost.Execute).
        public void Execute(string line, Action<string> answer, Action<string> fail) =>
            host!.Execute("chat", line, userScripts, answer, fail);

        private C3ClientSession Client => client is { State: not WorldSessionState.Disposed } session
            ? session
            : throw new C3LuaException("The match's client is gone.");

        private EntityManager Entities => Client.World.EntityManager;

        // The client session these modules serve, if any.
        internal C3ClientSession? Serving => client is { State: not WorldSessionState.Disposed } session ? session : null;

        // The world of the client these modules serve, for the test runner.
        internal World ServedWorld => Client.World;

        // The client session these modules serve, for the test runner.
        internal C3ClientSession ServedSession => Client;

        // The pointer's orders and the HUD of the match these modules serve, for the test runner.
        internal C3FormationCommandController? ServedOrders => view.Orders();
        internal C3UI.Screens.UnitControl.UnitControlView? ServedHud => view.Hud();

        // The mission messages of the client these modules serve, for the test runner.
        internal C3MissionClient ServedMission => Client.Mission;

        private double TicksPerSecond => Client.Bootstrap?.Blueprint.Timing.SimulationTicksPerSecond
            ?? throw new C3LuaException("The match has not arrived yet.");

        // The presented tick: the runtime's clock counts its seconds.
        private double Tick() => client is { State: not WorldSessionState.Disposed } && client.World.IsCreated &&
            clocks.TryGetSingleton(out C3ReplicaClock clock)
            ? clock.ViewTick
            : 0;

        internal double Seconds() => client?.Bootstrap is { } bootstrap ? Tick() / bootstrap.Blueprint.Timing.SimulationTicksPerSecond : 0;

        [C3ScriptFunction("match.tick")]
        private double MatchTick() => Math.Floor(Tick());

        [C3ScriptFunction("match.seconds")]
        private double MatchSeconds() => Tick() / TicksPerSecond;

        // The local player's slot: the lowest it controls, 0 for none (a spectator).
        [C3ScriptFunction("match.slot")]
        private int Slot() => (int)Client.PrimarySlot.Value;

        private C3SetSight Sight() => new()
        {
            Fogged = true,
            Fog = Client.World.GetExistingSystemManaged<C3ClientFogSystem>()?.View ?? default,
            Own = (ulong)Client.ControlledSlots.Mask << 1
        };

        // A new set of every living object the player sees, its own and
        // what its fog shows, that passes the filter.
        [C3ScriptFunction("sets.query", Returns = "Set")]
        private C3ScriptObject Query(C3ScriptSetFilter? filter) => sets!.Query(Client.World, living, filter, Sight);

        // The living object with that world entity ID as the player sees
        // it, nil while it does not: its own, or where its fog shows it.
        [C3ScriptFunction("unit")]
        private C3ScriptUnit? Unit(double id) =>
            Seen(id, out C3ScriptUnitRow row) is var entity && entity != Entity.Null ? C3ScriptUnit.Of(Entities, entity, row) : null;

        // The replica of the object with that ID while client.unit answers
        // it, else Entity.Null: what a component read finds (C3ScriptComponent).
        private Entity Seen(double id) => Seen(id, out _);

        private Entity Seen(double id, out C3ScriptUnitRow row)
        {
            row = default;
            EntityManager entities = Entities;
            entities.CompleteAllTrackedJobs();
            if (!Client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().TryGetReplicaEntity((ulong)id, out Entity entity))
                return Entity.Null;
            using EntityQuery catalogs = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            ref C3NationUnitCatalogBlob catalog = ref catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value;
            if (!C3ScriptSets.Row(entities, entity, ref catalog, out row) ||
                entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive) return Entity.Null;
            C3SetSight sight = Sight();
            return row.Slot < 64 && (sight.Own & (1UL << row.Slot)) != 0 || sight.Fog.IsVisible(new float2(row.X, row.Z))
                ? entity
                : Entity.Null;
        }

        // The selection as a new set.
        [C3ScriptFunction("selection.get", Returns = "Set")]
        private C3ScriptObject Selection()
        {
            Entities.CompleteAllTrackedJobs();
            return sets!.Query(Client.World, selected, null, Sight);
        }

        // Selects the set's members, as a pick in the unit panel does.
        [C3ScriptFunction("selection.set")]
        private void Select(C3ScriptHandle units)
        {
            // The HUD the selection shows in, which a test makes on demand.
            view.Hud();
            using NativeArray<Entity> members = Own(units.Value).ToArray(Allocator.TempJob);
            C3SelectionSystem system = Client.World.GetExistingSystemManaged<C3SelectionSystem>()
                ?? throw new C3LuaException("This match has no selection.");
            system.ApplyViewerSelection(members, append: false);
        }

        // Where the set's ferries land if sent to the target, as the Ctrl
        // move preview shows it (C3FerryLandings): each ferry's hull, its
        // landing spot, and whether it moors there or waits behind; nil
        // when the move is no landing or the ferries get no spots.
        [C3ScriptFunction("landings")]
        private List<C3ScriptLanding>? Landings(C3ScriptHandle ferries, float2 target)
        {
            using NativeArray<Entity> members = Own(ferries.Value).ToArray(Allocator.Temp);
            Entities.CompleteAllTrackedJobs();
            var landings = C3FerryLandings.AssignLandings(Entities, members, target);
            if (landings == null) return null;
            var answer = new List<C3ScriptLanding>();
            foreach (var (id, landing) in landings)
                answer.Add(new C3ScriptLanding { Id = id, Hull = landing.Hull, Spot = landing.Spot, Moors = landing.Moors });
            return answer;
        }

        private NativeList<Entity> Own(long set)
        {
            (World world, NativeList<Entity> members) = sets!.Members(set);
            return world == Client.World ? members : throw new C3LuaException("The client takes a set of the client's.");
        }

        private C3TerrainCameraController Camera => view.Rig() is { } controller && controller != null
            ? controller
            : throw new C3LuaException("This match shows no camera.");

        // The ground point the camera looks at.
        [C3ScriptFunction("camera.focus")]
        private float2 Focus()
        {
            Transform view = Camera.transform;
            var ground = new Plane(Vector3.up, Vector3.up * Camera.OrbitPlaneHeight);
            return ground.Raycast(new Ray(view.position, view.forward), out float distance)
                ? ((float3)new Ray(view.position, view.forward).GetPoint(distance)).xz
                : ((float3)view.position).xz;
        }

        // Moves the camera to look at a point, at its height and angle.
        [C3ScriptFunction("camera.move")]
        private void Move(float2 point) => Center(point);

        // Moves the camera to look at the middle of the set's members.
        [C3ScriptFunction("camera.frame")]
        private void Frame(C3ScriptHandle units)
        {
            EntityManager entities = Entities;
            float2 sum = 0;
            int count = 0;
            foreach (Entity entity in Own(units.Value))
            {
                if (!entities.Exists(entity) || !entities.HasComponent<LocalTransform>(entity)) continue;
                sum += entities.GetComponentData<LocalTransform>(entity).Position.xz;
                count++;
            }
            if (count == 0) throw new C3LuaException("camera.frame takes a set with members.");
            Center(sum / count);
        }

        private void Center(float2 point)
        {
            C3TerrainCameraController controller = Camera;
            C3GroundProjection ground = controller.Ground ?? throw new C3LuaException("This match's camera has no ground.");
            var at = new Vector3(point.x, ground.Height(point.x, point.y), point.y);
            // A script's own move goes, even while it holds the camera.
            bool held = controller.Scripted;
            controller.Scripted = false;
            controller.CenterOnWorldPoint(at, ground.Heightmap.Width, ground.Heightmap.Height);
            controller.Scripted = held;
        }

        // A command as the local player, through the player's command path:
        // nil when it went, else why not. Given units, the set's members are
        // the units it names. Moves, attacks, gathers, deletes, combat
        // commands, squads, constructions (for the builders' slot), cancelled
        // sites, production, boarding, research and market trades.
        [C3ScriptFunction("submit")]
        private string? Submit(Command command, C3ScriptHandle? units)
        {
            PlayerCommandGateway commands = Client.Commands;
            WorldEntityId[] Ids(ulong[] given)
            {
                ulong[] ids = units is { } set ? C3ScriptSets.Ids(Entities, Own(set.Value)) : given;
                var answer = new WorldEntityId[ids.Length];
                for (int index = 0; index < ids.Length; index++) answer[index] = new WorldEntityId(ids[index]);
                return answer;
            }

            PlayerCommandSubmissionResult result;
            if (command.Move is { } move)
            {
                WorldEntityId[] ids = Ids(move.UnitIds);
                bool append = move.Queue != C3OrderQueueMode.Replace;
                float2 facing = math.lengthsq(move.Facing) > 0 ? math.normalize(move.Facing) : Facing(ids, move.To);
                result = move.Patrol ? commands.PatrolEntities(ids, move.To, append)
                    : move.AttackPoint ? commands.AttackPointFormation(ids, move.To, facing, append, move.Formation)
                    : move.AttackMove ? commands.AttackMoveFormation(ids, move.To, facing, append, move.Formation, move.FirstRow)
                    : commands.MoveFormation(ids, move.To, facing, append, move.Formation, move.FirstRow);
            }
            else if (command.Attack is { } attack)
                result = commands.AttackEntities(Ids(attack.UnitIds), new WorldEntityId(attack.TargetId),
                    attack.Queue != C3OrderQueueMode.Replace, attack.PreferLongRange);
            else if (command.Gather is { } gather)
                result = commands.GatherEntities(Ids(gather.UnitIds), new WorldEntityId(gather.TargetId),
                    gather.Queue != C3OrderQueueMode.Replace);
            else if (command.Delete is { } delete) result = commands.DeleteEntities(Ids(delete.EntityIds));
            else if (command.Construct is { } construct)
            {
                var record = (C3ConstructBuildingCommand)C3BotService.Record(command, C3WorldCatalogAccess.Get(Entities));
                WorldEntityId[] builders = Ids(construct.BuilderIds);
                if (builders.Length == 0) return PlayerCommandSubmissionResult.InvalidMemberList.ToString();
                result = commands.ConstructBuilding(commands.OwnerOf(builders[0]), builders, record.Definition, record.Target,
                    construct.Queue != C3OrderQueueMode.Replace);
            }
            else if (command.CancelConstruction is { } cancel) result = commands.CancelConstruction(new WorldEntityId(cancel.SiteId));
            else if (command.Production is { } production)
            {
                var record = (C3ProductionCommand)C3BotService.Record(command, C3WorldCatalogAccess.Get(Entities));
                WorldEntityId host = record.Producers[0];
                result = commands.SubmitProduction(commands.OwnerOf(host), host, record.Kind, record.Product, record.Amounts[0],
                    record.RallyPoint);
            }
            else if (Submit(commands, command, Ids) is { } other) result = other;
            else if (SubmitShips(commands, command, Ids) is { } ship) result = ship;
            else throw new C3LuaException("client.submit takes a move, attack, gather, delete, combat, create_squad, construct, cancel_construction or production command.");
            return result == PlayerCommandSubmissionResult.Queued ? null : result.ToString();
        }

        // The way from the units' middle to the point, as a drag-less right click faces.
        private float2 Facing(WorldEntityId[] ids, float2 to)
        {
            C3ClientReplicationReceiveSystem replication = Client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            float2 sum = 0;
            int count = 0;
            foreach (WorldEntityId id in ids)
            {
                if (!replication.TryGetReplicaEntity(id.Value, out Entity entity) || !Entities.HasComponent<LocalTransform>(entity)) continue;
                sum += Entities.GetComponentData<LocalTransform>(entity).Position.xz;
                count++;
            }
            float2 way = count == 0 ? 0 : to - sum / count;
            return math.lengthsq(way) > 1e-6f ? math.normalize(way) : new float2(0, 1);
        }

        public void Dispose()
        {
            if (frames != null) UnityEngine.Object.Destroy(frames.gameObject);
            ReleaseScreen();
            cursors?.Dispose();
            cursors = null;
            input?.Dispose();
            input = null;
            if (owned)
            {
                host?.Dispose();
                sets?.Dispose();
            }
            host = null;
            plans.Dispose();
            DisposeQueries();
        }

        private void DisposeQueries()
        {
            if (client is not { State: not WorldSessionState.Disposed } || !client.World.IsCreated) return;
            living.Dispose();
            selected.Dispose();
            chosen.Dispose();
            clocks.Dispose();
        }
    }
}
