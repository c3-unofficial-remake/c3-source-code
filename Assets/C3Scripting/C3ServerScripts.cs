// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Bot;
using C3Gameplay;
using C3Lua;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

namespace C3Scripting
{
    // A slot of the match, as the server's roster has it.
    [C3LuaRecord]
    internal sealed class C3ScriptSlot
    {
        public int Slot;
        public int Team;
        // The country it plays.
        public string Country = string.Empty;
    }

    // A slot's result as the match decides it (server.enums.PlayerResult).
    [C3LuaRecord]
    internal sealed class C3ScriptResult
    {
        public int Slot;
        public C3PlayerResult Result;
    }

    // What server.spawn places, where and for whom: a definition as
    // server.catalog.definition answers it, slot 1 and facing 0 (degrees
    // clockwise from +z) when left out.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptSpawn
    {
        public uint Definition;
        public int? Slot;
        public float X;
        public float Z;
        public float Facing;
    }

    // One object as server.unit and client.unit read it: C3ScriptUnitRow's
    // fields, how high it stands and the way it faces on the ground, a unit
    // vector. A client's knows no orders.
    [C3LuaRecord]
    internal sealed class C3ScriptUnit
    {
        public double Id;
        public double Squad;
        public double Target;
        public Unity.Mathematics.float2 Position;
        public float Height;
        public Unity.Mathematics.float2 Facing;
        public uint Definition;
        public int Health;
        public int Slot;
        public C3UnitActivityKind Activity;
        public int Orders;

        public static C3ScriptUnit Of(EntityManager entities, Entity entity, in C3ScriptUnitRow row) => new()
        {
            Id = row.Id, Squad = row.Squad, Target = row.Target, Position = new Unity.Mathematics.float2(row.X, row.Z),
            Height = entities.GetComponentData<LocalTransform>(entity).Position.y,
            Facing = C3UnitKinematics.Facing(entities.GetComponentData<LocalTransform>(entity).Rotation, new Unity.Mathematics.float2(0f, 1f)),
            Definition = row.Definition, Health = row.Health, Slot = row.Slot, Activity = row.Activity, Orders = row.Orders
        };
    }

    // The server runtime: a side's, made by its first
    // map, which its maps are generated in (@engine/gen), until a match
    // server takes it on and it lives as long as the match, running its
    // script. It sees the authoritative world whole through entity sets,
    // commands as any slot through the admission a player's command takes,
    // sets the match's time and saves.
    [C3ScriptGlobal("server", Enums = new[]
    {
        typeof(C3GameplayCapabilityFlags), typeof(C3ObjectUsage), typeof(C3ObjectMedium), typeof(C3GameplayMovementClassification),
        typeof(C3UnitActivityKind), typeof(C3UnitOrderKind), typeof(C3UnitOrderFlags), typeof(C3ResourceKind),
        typeof(C3TerrainBrushMode), typeof(C3ObjectStateField), typeof(C3CombatPolicyFlags), typeof(C3WeaponKind),
        typeof(C3ConstructionStatus), typeof(C3PlayerResult), typeof(C3ProjectilePropagation), typeof(C3UpgradeEffectType),
        typeof(C3EntityColumn), typeof(C3EntityComponent), typeof(C3EntityField), typeof(C3EntityOp)
    })]
    internal sealed partial class C3ServerScripts : IDisposable
    {
        // What a map's grids and the modules may hold: a map of the world
        // codec's largest size takes a fraction of it.
        private const long MemoryBytes = 2L << 30;

        private readonly Dictionary<int, C3BotSlot> slots = new();
        private C3ServerSession? server;
        private C3ScriptSets? sets;
        private C3ScriptHost? host;
        // Whether this made its runtime, which then ends with it; the test
        // runtime's is the test's.
        private bool owned;
        private bool disposed;
        // Where exec finds script files.
        private string userScripts = string.Empty;
        // Where server.save may write: the matches folder first, which a
        // relative path is under, then the scripts folders.
        private string[] saves = Array.Empty<string>();
        private EntityQuery living, clocks, maps;
        // Standing's index: the world and the order version it was built at.
        private readonly Dictionary<ulong, Entity> byId = new();
        private ulong? indexed;
        private int indexedVersion;

        // The match's runtime with package as @pkg (the folder of the script
        // that runs its modules, else the user's scripts folder), exec
        // finding files in userScripts; it slices once a frame by itself.
        // It is the one the match already runs where it has one, else the
        // side's idle runtime of the game root with the match's addons,
        // else a new one.
        public static C3ServerScripts Create(C3ServerSession server, string gameRoot, C3Runtime.C3AddonSet addons, string package,
            C3Runtime.C3UserData? userData)
        {
            Directory.CreateDirectory(package);
            string[] saves = userData == null ? Array.Empty<string>() : new[] { userData.Matches, userData.Scripts, package };
            if (server.Scripts is { } running)
            {
                running.host!.Repackage(package);
                running.userScripts = userData?.Scripts ?? string.Empty;
                running.saves = saves;
                return running;
            }
            C3ServerScripts? taken = gameRoot.Length == 0 ? null : TakeIdle(Key(gameRoot), addons);
            C3ServerScripts scripts = taken ?? Make(gameRoot, addons, package);
            scripts.userScripts = userData?.Scripts ?? string.Empty;
            scripts.saves = saves;
            try
            {
                if (taken != null) scripts.host!.Repackage(package);
                scripts.StartFrames();
                scripts.Attach(scripts.host!, scripts.sets!, server);
            }
            catch
            {
                scripts.Dispose();
                throw;
            }
            Debug.Log("C3 server scripts start.");
            return scripts;
        }

        // Joins a runtime made apart and bound with Bind (the test
        // runtime's): the session it serves, and the runtime's sets.
        internal void Attach(C3ScriptHost runtime, C3ScriptSets runtimeSets, C3ServerSession session)
        {
            if (disposed || server != null)
                throw new InvalidOperationException("The server script runtime cannot be attached again.");

            EntityManager entities = session.World.EntityManager;
            living = entities.CreateEntityQuery(
                ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<C3NationUnitIndex>());
            clocks = entities.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            maps = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            if (owned) session.AdoptScripts(this);
            host = runtime;
            sets = runtimeSets;
            server = session;
        }

        private void StartFrames()
        {
            // A test ticks it itself.
            if (!Application.isPlaying) return;
            var driver = new GameObject("C3 Server Scripts");
            UnityEngine.Object.DontDestroyOnLoad(driver);
            frames = driver.AddComponent<C3ScriptFrames>();
            frames.Tick = Tick;
        }

        private C3ServerSession Server => server ?? throw new C3LuaException("The match has not started.");

        // Joins a runtime that serves no match yet (a scenario's before its first).
        internal void Join(C3ScriptHost runtime, C3ScriptSets runtimeSets)
        {
            host = runtime;
            sets = runtimeSets;
        }

        // Serves no match until Attach is called again (a scenario between matches).
        internal void Detach()
        {
            foreach (C3BotSlot slot in slots.Values) slot.Dispose();
            slots.Clear();
            if (server is { State: not WorldSessionState.Disposed } && server.World.IsCreated)
            {
                living.Dispose();
                clocks.Dispose();
                maps.Dispose();
            }
            byId.Clear();
            indexed = null;
            server = null;
        }

        // Runs the match's script (-c3-script): its module returns a function,
        // run with the script's arguments. quit ends the run with its code,
        // asked by server.quit or by a script that fails.
        public static void Launch(C3ServerSession server, string gameRoot, string script,
            IReadOnlyDictionary<string, string> arguments, C3Runtime.C3UserData userData, Action<int> quit)
        {
            string path = Path.GetFullPath(script);
            if (!File.Exists(path) || !path.EndsWith(".luau", StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException($"-c3-script names no .luau file: {path}");
            C3ServerScripts scripts = Create(server, gameRoot, C3MatchAddons.Of(server), Path.GetDirectoryName(path)!, userData);
            scripts.quit = quit;
            scripts.host!.Run("@pkg/" + Path.GetFileNameWithoutExtension(path),
                stack => C3ScriptGlue.Push(stack, new Dictionary<string, string>(arguments, StringComparer.Ordinal)), null,
                _ => scripts.quitting = 1);
        }

        // A line the server console's exec runs (C3ScriptHost.Execute).
        public void Execute(string line, Action<string> answer, Action<string> fail) =>
            host!.Execute("console", line, userScripts, answer, fail);

        private Action<int>? quit;
        private C3ScriptFrames? frames;
        // The code the run ends with, once the slice that asked returned: the
        // quit disposes this runtime, which must not happen under its script.
        private int? quitting;

        // Ends the run: the match server quits with code.
        [C3ScriptFunction("quit")]
        private void Quit(int code)
        {
            Trusted("server.quit");
            quitting ??= code;
        }

        // What reaches the files or the process is the launch's script's and
        // the console's: an addon's module (a generator) in this runtime is
        // refused, and so is a coroutine of a script's own.
        private void Trusted(string call)
        {
            if (!missionCalling && host is not { CallerTrusted: true })
                throw new C3LuaException($"{call} is the match's script's and the console's alone: an addon's module cannot call it.");
        }

        // Where server.save writes path: a .c3match file inside one of the
        // folders (the first takes a relative path), never past them.
        internal static string SavePath(string path, IReadOnlyList<string> folders)
        {
            if (folders.Count == 0) throw new C3LuaException("server.save has no folder to write in here.");
            if (!path.EndsWith(".c3match", StringComparison.OrdinalIgnoreCase))
                throw new C3LuaException($"server.save writes only .c3match files, not {path}.");
            string? full = Path.IsPathRooted(C3Runtime.C3FileResolver.Normalise(path))
                ? C3Runtime.C3FileResolver.Inside(folders, path)
                : C3Runtime.C3FileResolver.Resolve(folders[0], path);
            return full ?? throw new C3LuaException($"server.save writes only inside the matches folder or the script's folder, not {path}.");
        }

        public void Tick()
        {
            if (disposed) return;
            host?.Tick();
            if (quitting is { } code)
            {
                quitting = null;
                quit?.Invoke(code);
            }
        }

        private EntityManager Entities => Server.World is { IsCreated: true } world
            ? world.EntityManager
            : throw new C3LuaException("The match's world is gone.");

        private C3SimulationClock Clock => clocks.GetSingleton<C3SimulationClock>();

        // Match time: the runtime's clock, which wait counts in.
        internal double Seconds() => server is { State: not WorldSessionState.Disposed } && server.World.IsCreated
            ? Clock.Tick / (double)server.Bootstrap.Blueprint.Timing.SimulationTicksPerSecond
            : 0;

        [C3ScriptFunction("match.tick")]
        private double MatchTick() => Clock.Tick;

        [C3ScriptFunction("match.seconds")]
        private double MatchSeconds() => Seconds();

        // Half the map's size: the bound unit movement is held to runs from
        // minus this to plus this on either axis.
        [C3ScriptFunction("match.half")]
        private double Half()
        {
            _ = Entities;
            ref C3NavigationMapBlob map = ref maps.GetSingleton<C3NavigationMap>().Blob.Value;
            return Math.Min(map.Width, map.Height) * map.CellSize * 0.5;
        }

        [C3ScriptFunction("match.slots")]
        private List<C3ScriptSlot> Slots()
        {
            List<C3ScriptSlot> answer = new();
            foreach (WorldParticipant participant in Server.Bootstrap.Blueprint.Participants)
                answer.Add(new C3ScriptSlot { Slot = (int)participant.SlotId.Value, Team = participant.Team, Country = participant.CountrySid });
            return answer;
        }

        // Each slot's result as the match decides it, by slot, playing until
        // it is out or the match ends; the mercenaries have none.
        [C3ScriptFunction("match.results")]
        private List<C3ScriptResult> Results()
        {
            List<C3ScriptResult> answer = new();
            C3MatchResultSystem? results = Server.World.GetExistingSystemManaged<C3MatchResultSystem>();
            if (results == null) return answer;
            foreach (C3PlayerResultEntry entry in results.Results)
                answer.Add(new C3ScriptResult { Slot = (int)entry.Slot.Value, Result = entry.Result });
            return answer;
        }

        // A new set of every living object a slot owns that passes the filter.
        [C3ScriptFunction("sets.query", Returns = "Set")]
        private C3ScriptObject Query(C3ScriptSetFilter? filter) => sets!.Query(Entities.World, living, filter, null);

        // Places a finished object for the slot, now, as the editor places
        // one; answers its world entity ID.
        [C3ScriptFunction("spawn")]
        private double Spawn(C3ScriptSpawn spawn)
        {
            C3ServerSession session = Server;
            C3NationUnitCatalog catalog = session.Bootstrap.Catalogs.NationUnits;
            if (spawn.Definition == 0 || spawn.Definition > catalog.Count)
                throw new C3LuaException($"server.spawn: no definition is numbered {spawn.Definition}.");
            C3NationUnit unit = catalog.DefinitionAt(new C3NationUnitIndex { Value = spawn.Definition });
            var placed = new List<ulong>();
            C3ObjectPlacementReply reply = C3ObjectPlacementAuthority.Place(Entities, session.Bootstrap,
                new C3ObjectPlacement(new PlayerSlotId((uint)(spawn.Slot ?? 1)), unit.Id,
                    new Unity.Mathematics.float2(spawn.X, spawn.Z), spawn.Facing), placed);
            return reply.Result == C3ObjectPlacementResult.Placed && placed.Count > 0
                ? placed[0]
                : throw new C3LuaException($"server.spawn: {unit.Id} was not placed: {reply.Result}.");
        }

        // The living object with that world entity ID, nil for none: a few
        // objects' reads; a set's rows read many at once.
        [C3ScriptFunction("unit")]
        private C3ScriptUnit? Unit(double id)
        {
            Entity entity = Find(id);
            if (entity == Entity.Null) return null;
            EntityManager entities = Entities;
            using EntityQuery catalogs = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            ref C3NationUnitCatalogBlob catalog = ref catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value;
            if (!C3ScriptSets.Row(entities, entity, ref catalog, out C3ScriptUnitRow row) ||
                entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive) return null;
            return C3ScriptUnit.Of(entities, entity, row);
        }

        // A command as slot, admitted as that slot's player's would be, for
        // the next tick: nil when admitted, else why not. Given units, the
        // set's members are the units the command names.
        [C3ScriptFunction("submit")]
        private string? Submit(int slot, Command command, C3ScriptHandle? units)
        {
            if (slot <= 0) throw new C3LuaException("server.submit takes a slot from 1.");
            if (units is { } given)
            {
                ulong[] ids = Members(given.Value);
                if (command.Move != null) command.Move.UnitIds = ids;
                else if (command.Attack != null) command.Attack.UnitIds = ids;
                else if (command.Combat != null) command.Combat.UnitIds = ids;
                else if (command.Gather != null) command.Gather.UnitIds = ids;
                else if (command.Delete != null) command.Delete.EntityIds = ids;
                else throw new C3LuaException("Only a move, attack, combat, gather or delete command takes a set.");
                if (ids.Length == 0) return "Empty";
            }
            if (!slots.TryGetValue(slot, out C3BotSlot? commanding))
                slots[slot] = commanding = new C3BotSlot(Server.World, new PlayerSlotId((uint)slot));
            object payload = C3BotService.Record(command, C3WorldCatalogAccess.Get(Entities));
            return commanding.Submit(payload, out _, out C3CommandRejectReason? rejection)
                ? null
                : (rejection ?? C3CommandRejectReason.Ineligible).ToString();
        }

        private ulong[] Members(long set)
        {
            (World world, NativeList<Entity> members) = sets!.Members(set);
            if (world != Server.World) throw new C3LuaException("server.submit takes a set of the server's.");
            return C3ScriptSets.Ids(world.EntityManager, members);
        }

        private Entity Find(double id) => Standing(id) is var entity && entity != Entity.Null && living.Matches(entity) ? entity : Entity.Null;

        private Entity Living(double id, string call) =>
            Find(id) is var entity && entity != Entity.Null ? entity : throw new C3LuaException($"{call}: no object {id}.");

        // Whether an object with that ID is in the match: anything with an
        // ID, scenery and a corpse or ruin until it goes included.
        [C3ScriptFunction("exists")]
        private bool Exists(double id) => Standing(id) != Entity.Null;

        // A script reads components an object at a time over whole sets: a
        // scan of every object per read makes that quadratic on a full map,
        // so the IDs are indexed until an object comes or goes.
        private Entity Standing(double id)
        {
            EntityManager entities = Entities;
            entities.CompleteAllTrackedJobs();
            int version = entities.GetComponentOrderVersion<WorldEntityIdentity>();
            if (indexed != entities.World.SequenceNumber || indexedVersion != version)
            {
                byId.Clear();
                using EntityQuery all = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>());
                using NativeArray<Entity> found = all.ToEntityArray(Allocator.Temp);
                using NativeArray<WorldEntityIdentity> ids = all.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
                for (int index = 0; index < ids.Length; index++) byId.TryAdd(ids[index].Id.Value, found[index]);
                indexed = entities.World.SequenceNumber;
                indexedVersion = version;
            }
            return byId.TryGetValue((ulong)id, out Entity entity) && entities.Exists(entity) &&
                   entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value == (ulong)id
                ? entity
                : Entity.Null;
        }

        // The object a component read finds (C3ScriptComponent): any with
        // that ID, as server.exists finds it.
        private Entity Seen(double id) => Standing(id);

        private void Edit(in C3WorldEdit change, string call)
        {
            if (!change.IsValidForAuthority) throw new C3LuaException($"{call}: the match takes no such change.");
            Server.Editing.Apply(change);
        }

        // Where terrain patches go besides the server's world: the clients'
        // that share its process (the test runtime's), which apply them as
        // the editor's do. Remote clients get none, so a match without one
        // takes no terrain edit.
        internal Action<C3TerrainPatch>? Patched;

        [C3ScriptFunction("time.pause")]
        private void Pause() => Server.Control.SetPaused(true);

        [C3ScriptFunction("time.resume")]
        private void Resume() => Server.Control.SetPaused(false);

        [C3ScriptFunction("time.speed")]
        private void Speed(double speed)
        {
            if (!C3MatchSpeeds.IsValid((float)speed))
                throw new C3LuaException($"server.time.speed takes {C3MatchSpeeds.Minimum} to {C3MatchSpeeds.Maximum}, not {speed}.");
            // A preview past the match's range runs at its edge.
            Server.Control.SetSpeed(Math.Clamp((float)speed * Preview, C3MatchSpeeds.Minimum, C3MatchSpeeds.Maximum));
            SpeedSet?.Invoke((float)speed);
        }

        // The speed a script set, before the preview: what Stop gives back.
        internal Action<float>? SpeedSet { get; set; }

        // What a scenario's author previews it at: the speeds the script
        // sets, times this.
        internal float Preview { get; set; } = 1f;

        // Saves the match as it stands into a new match file at path, as
        // Save as copies it: that checkpoint alone. Waits until it is
        // written, and answers the path. A relative path is under the
        // matches folder (SavePath).
        [C3ScriptFunction("save")]
        private Task<string> Save(string path, CancellationToken cancellationToken)
        {
            Trusted("server.save");
            string target = SavePath(path, saves);
            C3ReplayRecorder recorder = Server.Recorder ?? throw new C3LuaException("The match records no file to save from.");
            string name = Path.GetFileNameWithoutExtension(target);
            return SaveCopy();

            async Task<string> SaveCopy()
            {
                await recorder.CopyAsync(target, name, cancellationToken: cancellationToken).ConfigureAwait(false);
                return target;
            }
        }

        // The room or generation owns the runtime until a session takes it on.
        public void Dispose()
        {
            if (!owned || server == null) EndMatch();
        }

        internal void EndMatch()
        {
            if (disposed) return;
            disposed = true;
            if (frames != null) frames.Tick = null;
            if (owned)
            {
                host?.Dispose();
                sets?.Dispose();
            }
            if (frames != null) UnityEngine.Object.Destroy(frames.gameObject);
            frames = null;
            host = null;
            sets = null;
            quit = null;
            quitting = null;
            room = null;
            missionMethods.Clear();
            missionCustomRef = 0;
            plans.Dispose();
            foreach (C3BotSlot slot in slots.Values) slot.Dispose();
            slots.Clear();
            C3ServerSession? session = server;
            server = null;
            // A session releases its world's queries with the world.
            if (owned || session is not { State: not WorldSessionState.Disposed } || !session.World.IsCreated) return;
            living.Dispose();
            clocks.Dispose();
            maps.Dispose();
        }
    }

    // A runtime's frame: calls Tick once a frame, after the worlds updated.
    internal sealed class C3ScriptFrames : MonoBehaviour
    {
        public Action? Tick;

        private void LateUpdate() => Tick?.Invoke();
    }
}
