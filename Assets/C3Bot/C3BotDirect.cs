// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using C3Gameplay;
using C3Lua;
using C3Navigation;
using C3Perception;
using C3World;
using Newtonsoft.Json.Linq;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Bot
{
    // A think's immutable inputs, prepared on the main thread when the turn
    // starts: the economy and menus of the slot, the rules, the clock.
    internal sealed class C3BotBrief
    {
        public ulong Tick;
        public ulong Turn;
        public int TicksPerSecond;
        public int[] Stock = new int[6];
        public int Population;
        public int Housing;
        public bool Famine;
        public bool Peace;
        public C3PlayerResult Result;
        // Every slot's result, as the players see it.
        public Dictionary<uint, C3PlayerResult> Results = new();
        // The scores the slot's player sees in the score table, by slot.
        public Dictionary<uint, int> Scores = new();
        public double[] Buy = Array.Empty<double>();
        public double[] Sell = Array.Empty<double>();
        // By definition: all, completed and queued in production.
        public Dictionary<int, int3> Counts = new();
        // By host definition: what it produces and researches, and what a
        // builder of it builds.
        public readonly Dictionary<int, HostOptions> Menus = new();
        public readonly Dictionary<int, HostOptions> BuildMenus = new();
        // By building ID: its own production and research options.
        public readonly Dictionary<ulong, HostOptions> HostMenus = new();
        // The seat's ferries a land command sent to a shore, by ferry.
        public Dictionary<ulong, int> Bound = new();
        // The slot's squads, and each one's members by the same index.
        public List<SquadRow> Squads = new();
        public List<List<double>> SquadMembers = new();
        // The slot's hosts' queues, host by host, each head first.
        public List<QueueRow> Queue = new();
        public RuleSet Rules = new();
        public BlobAssetReference<C3NavigationMapBlob> Navigation;
        public BlobAssetReference<C3CombatTerrainBlob> Terrain;
    }

    // Every definition's facts by index and name: the match's catalogs are
    // immutable once loaded, so this is built once a world.
    internal sealed class C3BotDefinitions
    {
        internal readonly struct Definition
        {
            public readonly string Name;
            public readonly float Speed;
            public readonly int AiForce;
            public readonly bool CanCapture, Building, Wall, Healer;
            public readonly C3ObjectMedium Medium;

            public Definition(string name, float speed, int aiForce, bool canCapture, bool building, bool wall,
                C3ObjectMedium medium, bool healer)
            {
                Name = name;
                Speed = speed;
                AiForce = aiForce;
                CanCapture = canCapture;
                Building = building;
                Wall = wall;
                Medium = medium;
                Healer = healer;
            }
        }

        internal C3BotDefinitions(Definition[] byIndex, Dictionary<string, int> byName, C3RuleCatalog rules)
        {
            ByIndex = byIndex;
            ByName = byName;
            Rules = rules;
        }

        public Definition[] ByIndex { get; }
        public Dictionary<string, int> ByName { get; }
        public C3RuleCatalog Rules { get; }

        public static C3BotDefinitions Create(C3WorldCatalogs catalogs)
        {
            int count = catalogs.NationUnits.Count;
            Definition[] byIndex = new Definition[count + 1];
            Dictionary<string, int> byName = new(StringComparer.Ordinal);
            byIndex[0] = new Definition(string.Empty, 0, 0, false, false, false, default, false);
            for (int offset = 0; offset < count; offset++)
            {
                C3NationUnit unit = catalogs.NationUnits.DefinitionAt(offset);
                C3GameplayDefinition definition = unit.Definition;
                string name = C3BotNames.Of(unit.Id);
                float speed = definition.UnitMotion is { } motion
                    ? motion.MoveDistancePerStep * 1000f / motion.MoveStepIntervalMilliseconds : 0;
                bool healer = false;
                foreach (C3WeaponMountDefinition weapon in definition.Combat.Weapons)
                    healer |= weapon.Kind == C3WeaponKind.Heal;
                byIndex[offset + 1] = new Definition(name, speed, definition.AiForce, definition.CanCapture,
                    definition.Building, definition.Wall, definition.Medium, healer);
                byName.TryAdd(name, offset + 1);
            }

            return new C3BotDefinitions(byIndex, byName, catalogs.Rules);
        }
    }

    // A command a think sent, with the number submit gave it: shaped, or a
    // gather at a patch the drain resolves.
    internal sealed class C3BotOrder
    {
        public double Number;
        public object? Payload;
        public ulong[] Units = Array.Empty<ulong>();
        public int Patch;
        // A land command's shore, resolved to landing points when admitted.
        public int Shore;
        public C3OrderQueueMode Queue;
    }

    internal enum C3BotShape : byte
    {
        Text = 1,
        Line,
        Circle,
        // Numbers by perception cell.
        Cells
    }

    // A shape a think draws for the people watching (c3.draw), in world
    // coordinates; it lasts until the seat's next think.
    internal sealed class C3BotDrawing
    {
        public C3BotShape Shape;
        public float X;
        public float Z;
        // A line's other end.
        public float ToX;
        public float ToZ;
        public float Radius;
        // 0xRRGGBB.
        public int Color = 0xffffff;
        public string? Text;
        public float[]? Cells;
    }

    // What one think hands back: its commands, log lines, reports and
    // drawings.
    internal sealed class C3BotOutbox
    {
        public readonly List<C3BotOrder> Orders = new();
        public readonly List<(bool Error, string Text)> Logs = new();
        public readonly List<(string Kind, string Fields)> Reports = new();
        public readonly List<C3BotDrawing> Drawings = new();
        public int Logged;

        public void Clear()
        {
            Orders.Clear();
            Logs.Clear();
            Reports.Clear();
            Drawings.Clear();
            Logged = 0;
        }
    }

    // The direct bot API of one seat: host functions that
    // answer in place from the pinned index, the brief and the outbox. A
    // think's context is handed over whole with the seat: the thread that
    // runs the think owns it, and nothing here reaches a world.
    internal sealed class C3BotDirect : IC3LuaHost
    {
        internal enum Function
        {
            Economy,
            Count,
            Own,
            Object,
            Known,
            WeightedSum,
            Revealed,
            Census,
            Armies,
            Army,
            ArmyUnits,
            Squads,
            SquadUnits,
            Queue,
            Patches,
            Deposits,
            Map,
            Starts,
            Shores,
            Areas,
            Chokes,
            BaseSpots,
            Route,
            Distances,
            GroundHeight,
            Danger,
            DangerArea,
            FireSources,
            Cluster,
            SafePoint,
            Layer,
            BuildPoints,
            Placement,
            Events,
            Turn,
            Data,
            Menu,
            Rules,
            Engine,
            Submit,
            Report,
            Log,
            Draw
        }

        // What one row set may hold, and how far a circle and a placement
        // search reach: every query is bounded by construction.
        private const int MaximumRows = 1 << 17;
        private const float MaximumBuildRadius = 128;
        private const int MaximumBuildPoints = 64;
        // The most free ground, in world units, build_points keeps round a site.
        private const float MaximumBuildClearance = 16;
        // The sites or wall cells one placement query checks.
        internal const int MaximumPlacementCells = 4096;
        // How far past its sites a placement query reads what the team
        // knows: a wall piece's neighbour scan and the widest footprint.
        private const float PlacementReach = 16;

        private readonly struct FieldKey
        {
            public readonly string Name;
            public readonly IntPtr Pointer;

            public FieldKey(string name)
            {
                Name = name;
                Pointer = C3Luau.Key(name);
            }
        }

        private static readonly FieldKey K_activity = new("activity");
        private static readonly FieldKey K_area = new("area");
        private static readonly FieldKey K_areas = new("areas");
        private static readonly FieldKey K_army = new("army");
        private static readonly FieldKey K_artillery = new("artillery");
        private static readonly FieldKey K_at = new("at");
        private static readonly FieldKey K_below = new("below");
        private static readonly FieldKey K_buildings = new("buildings");
        private static readonly FieldKey K_cell_size = new("cell_size");
        private static readonly FieldKey K_cells = new("cells");
        private static readonly FieldKey K_changed = new("changed");
        private static readonly FieldKey K_class = new("class");
        private static readonly FieldKey K_clearance = new("clearance");
        private static readonly FieldKey K_color = new("color");
        private static readonly FieldKey K_columns = new("columns");
        private static readonly FieldKey K_count = new("count");
        private static readonly FieldKey K_danger = new("danger");
        private static readonly FieldKey K_danger_weight = new("danger_weight");
        private static readonly FieldKey K_definition = new("definition");
        private static readonly FieldKey K_free = new("free");
        private static readonly FieldKey K_gathered = new("gathered");
        private static readonly FieldKey K_hostile = new("hostile");
        private static readonly FieldKey K_idle = new("idle");
        private static readonly FieldKey K_kind = new("kind");
        private static readonly FieldKey K_known_buildings = new("known_buildings");
        private static readonly FieldKey K_landmass = new("landmass");
        private static readonly FieldKey K_limit = new("limit");
        private static readonly FieldKey K_max_radius = new("max_radius");
        private static readonly FieldKey K_medium = new("medium");
        private static readonly FieldKey K_melee = new("melee");
        private static readonly FieldKey K_min_radius = new("min_radius");
        private static readonly FieldKey K_narrowest = new("narrowest");
        private static readonly FieldKey K_nearest = new("nearest");
        private static readonly FieldKey K_number = new("number");
        private static readonly FieldKey K_origin = new("origin");
        private static readonly FieldKey K_own = new("own");
        private static readonly FieldKey K_owner = new("owner");
        private static readonly FieldKey K_radius = new("radius");
        private static readonly FieldKey K_ranged = new("ranged");
        private static readonly FieldKey K_regions = new("regions");
        private static readonly FieldKey K_relation = new("relation");
        private static readonly FieldKey K_resources = new("resources");
        private static readonly FieldKey K_rims = new("rims");
        private static readonly FieldKey K_route = new("route");
        private static readonly FieldKey K_rows = new("rows");
        private static readonly FieldKey K_ships = new("ships");
        private static readonly FieldKey K_sites = new("sites");
        private static readonly FieldKey K_speed = new("speed");
        private static readonly FieldKey K_squad = new("squad");
        private static readonly FieldKey K_strength = new("strength");
        private static readonly FieldKey K_text = new("text");
        private static readonly FieldKey K_to = new("to");
        private static readonly FieldKey K_total = new("total");
        private static readonly FieldKey K_units = new("units");
        private static readonly FieldKey K_visible = new("visible");
        private static readonly FieldKey K_wall = new("wall");
        private static readonly FieldKey K_water = new("water");
        private static readonly FieldKey K_waypoints = new("waypoints");

        private readonly uint slot;
        private readonly C3WorldCatalogs catalogs;
        private readonly C3BotDefinitions definitions;
        private readonly C3PerceptionRoutes routes = new();
        private readonly List<C3ConstructionPlacementBlocker> blockers = new();
        // The ground points build_points tries, and where they fit.
        private readonly C3ConstructionPlacementField placementField = new();
        private float2[] candidates = new float2[256];
        private readonly HashSet<int> occupied = new();
        private readonly C3WallPlacementContext wallContext = new();
        private readonly List<int2> wallCells = new();
        private readonly List<int> wallSprites = new();
        private readonly List<C3ConstructionPlacementResult> wallResults = new();
        private OwnRow[] owns = new OwnRow[64];
        private int[] rowIndices = new int[64];
        private SeenRow[] knowns = new SeenRow[64];
        private float[] keys = new float[64];
        private double nextNumber;

        public C3BotDirect(uint slot, C3WorldCatalogs catalogs, C3BotDefinitions definitions)
        {
            this.slot = slot;
            this.catalogs = catalogs;
            this.definitions = definitions;
        }

        public C3WorldCatalogs Catalogs => catalogs;
        public C3BotDefinitions Definitions => definitions;
        internal int KnownCount => Section.Known.Count;

        // The think's context, set before it starts and read by its thread.
        public C3PerceptionIndex? Index;
        public C3BotBrief Brief = new();
        public EventRow[] Events = Array.Empty<EventRow>();
        public readonly C3BotOutbox Outbox = new();
        // The tick the server plays now, updated by the main thread.
        public Func<ulong>? Now;
        // What the room's preview showed of the starts, and every slot's
        // team as the roster shows it; set when the seat is taken.
        public C3MapPreview Preview;
        public readonly Dictionary<uint, int> Teams = new();
        // A fault of the host's own: the think fails whatever the script does.
        public Exception? Fault;

        private C3TeamSection Section =>
            Index != null && Index.TeamOfSlot[(int)slot] is var team and >= 0 && Index.TryGetSection(team, out C3TeamSection section)
                ? section
                : default;

        public void Faulted(Exception error) => Fault = error;

        private readonly long[] calls = new long[Enum.GetValues(typeof(Function)).Length];

        // How often each call was made, of every think; main thread, between thinks.
        public Dictionary<string, long> CallCounts()
        {
            Dictionary<string, long> counts = new();
            for (int function = 0; function < calls.Length; function++)
                if (calls[function] != 0) counts[((Function)function).ToString()] = calls[function];
            return counts;
        }

        public int Call(IntPtr stack, int function)
        {
            if ((uint)function < (uint)calls.Length) calls[function]++;
            try
            {
                return Answer(stack, (Function)function);
            }
            catch (C3BotCallException error)
            {
                C3Luau.SetTop(stack, 0);
                C3Luau.Push(stack, error.Message);
                return C3Luau.HostFailed;
            }
        }

        // The calls that take a filter or options table: the call as a script
        // names it, the table's argument and its fields as c3.d.luau declares
        // them. Any other field is refused before the call reads one.
        private static readonly IReadOnlyDictionary<Function, (string Call, int Argument, IReadOnlyList<string> Fields)> Tables =
            new Dictionary<Function, (string Call, int Argument, IReadOnlyList<string> Fields)>
        {
            [Function.Own] = ("c3.own.objects", 1, new[]
            {
                "class", "definition", "idle", "activity", "gathered", "army", "squad", "landmass", "changed", "at", "radius",
                "nearest", "limit"
            }),
            [Function.Known] = ("c3.seen.objects", 1, new[] { "owner", "hostile", "class", "visible", "at", "radius", "nearest", "limit" }),
            [Function.WeightedSum] = ("c3.seen.weighted_sum", 1, new[] { "owner", "hostile", "class", "visible", "at", "radius", "nearest", "limit" }),
            [Function.Cluster] = ("c3.query.cluster", 1, new[]
            {
                "own", "class", "definition", "idle", "activity", "army", "squad", "landmass", "owner", "hostile", "visible", "at",
                "radius", "limit"
            }),
            [Function.Armies] = ("c3.seen.armies", 1, new[] { "owner", "relation", "medium", "strength", "at", "radius", "nearest", "limit" }),
            [Function.Patches] = ("c3.seen.patches", 1, new[] { "kind", "landmass", "resources", "at", "radius", "nearest", "route", "limit" }),
            [Function.Deposits] = ("c3.seen.deposits", 1, new[] { "kind", "landmass", "free", "at", "radius", "nearest", "limit" }),
            [Function.Shores] = ("c3.map.shores", 1, new[] { "landmass", "water", "at", "radius", "nearest", "limit" }),
            [Function.Chokes] = ("c3.map.chokes", 1, new[] { "area", "landmass", "narrowest", "at", "radius", "nearest", "limit" }),
            [Function.BaseSpots] = ("c3.query.base_spots", 1, new[]
            {
                "landmass", "area", "danger", "at", "radius", "nearest", "route", "limit"
            }),
            // max_radius first: a bare radius means the reach.
            [Function.BuildPoints] = ("c3.query.build_points", 1, new[]
            {
                "definition", "at", "max_radius", "min_radius", "clearance", "landmass", "danger", "limit"
            }),
            [Function.Placement] = ("c3.query.placement", 1, new[] { "definition", "sites", "wall" }),
            [Function.SafePoint] = ("c3.query.safe_point", 1, new[] { "at", "radius", "below", "medium", "landmass" }),
            [Function.Route] = ("c3.query.route", 4, new[] { "medium", "danger_weight", "known_buildings", "waypoints" }),
            [Function.Draw] = ("c3.draw", 1, new[] { "at", "text", "to", "radius", "cells", "color" })
        };

        private int Answer(IntPtr stack, Function call)
        {
            if (Tables.TryGetValue(call, out (string Call, int Argument, IReadOnlyList<string> Fields) table))
                C3Luau.CheckFields(stack, table.Argument, table.Call, table.Fields);
            C3TeamSection section = Section;
            switch (call)
            {
                case Function.Economy: return Economy(stack, section);
                case Function.Count:
                {
                    int3 count = Brief.Counts.TryGetValue(DefinitionArgument(stack, 1), out int3 found) ? found : default;
                    C3Luau.SetTop(stack, 0);
                    C3Luau.PushNumber(stack, count.x);
                    C3Luau.PushNumber(stack, count.y);
                    C3Luau.PushNumber(stack, count.z);
                    return 3;
                }
                case Function.Own: return Rows<OwnRow>(stack, Own(stack, section));
                case Function.Object: return Object(stack, section);
                case Function.Known: return Rows<SeenRow>(stack, Known(stack, section));
                case Function.WeightedSum: return WeightedSum(stack, section);
                case Function.Revealed:
                    C3Luau.SetTop(stack, 0);
                    C3Luau.PushBoolean(stack, section.Revealed ? 1 : 0);
                    return 1;
                case Function.Census: return Census(stack, section);
                case Function.Armies: return Armies(stack, section);
                case Function.Army: return Army(stack, section);
                case Function.ArmyUnits: return ArmyUnits(stack, section);
                case Function.Squads: return Push(stack, Brief.Squads.ToArray().AsSpan());
                case Function.SquadUnits:
                {
                    double id = Number(stack, 1, 0);
                    int squad = Brief.Squads.FindIndex(row => row.Id == id);
                    return Push(stack, squad < 0 ? Span<double>.Empty : Brief.SquadMembers[squad].ToArray().AsSpan());
                }
                case Function.Queue:
                {
                    double host = Number(stack, 1, 0);
                    return Push(stack, Brief.Queue.FindAll(row => host == 0 || row.Host == host).ToArray().AsSpan());
                }
                case Function.Patches: return Patches(stack, section);
                case Function.Deposits: return Deposits(stack, section);
                case Function.Map: return Map(stack);
                case Function.Starts:
                {
                    int count = Starts(section);
                    return Push(stack, starts.AsSpan(0, count));
                }
                case Function.Shores: return Shores(stack, section);
                case Function.Areas: return Areas(stack);
                case Function.Chokes: return Chokes(stack);
                case Function.BaseSpots: return BaseSpots(stack, section);
                case Function.Route: return Route(stack, section);
                case Function.Distances:
                {
                    float[] costs = routes.Flood(Public, Point(stack, 1), Medium(stack, 2));
                    C3Luau.SetTop(stack, 0);
                    C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(costs.AsSpan()));
                    return 1;
                }
                case Function.GroundHeight:
                {
                    float2 point = Point(stack, 1);
                    if (!math.all(math.isfinite(point))) throw new C3BotCallException("Ground coordinates must be finite.");
                    if (!Brief.Terrain.IsCreated) throw new C3BotCallException("The match terrain is unavailable.");
                    float height = C3CombatMath.TerrainHeight(ref Brief.Terrain.Value, point);
                    C3Luau.SetTop(stack, 0);
                    C3Luau.PushNumber(stack, height);
                    return 1;
                }
                case Function.Danger: return Danger(stack, section);
                case Function.DangerArea: return DangerArea(stack, section);
                case Function.FireSources: return FireSources(stack, section);
                case Function.Cluster: return Cluster(stack, section);
                case Function.SafePoint: return SafePoint(stack, section);
                case Function.Layer: return Layer(stack, section);
                case Function.BuildPoints: return BuildPoints(stack, section);
                case Function.Placement: return Placement(stack, section);
                case Function.Events:
                    C3Luau.SetTop(stack, 0);
                    C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(Events.AsSpan()));
                    C3Luau.PushNumber(stack, Events.Length);
                    return 2;
                case Function.Turn:
                    C3Luau.SetTop(stack, 0);
                    C3Luau.PushNumber(stack, Now?.Invoke() ?? Brief.Tick);
                    C3Luau.PushNumber(stack, Brief.Turn);
                    C3Luau.PushNumber(stack, Index?.Tick ?? 0);
                    C3Luau.PushNumber(stack, Brief.TicksPerSecond);
                    C3Luau.PushNumber(stack, C3BotSystem.TurnTicks);
                    return 5;
                case Function.Data: return Data(stack);
                case Function.Menu: return Menu(stack, section);
                case Function.Rules:
                    C3Luau.SetTop(stack, 0);
                    C3LuaRecords.Push(stack, Brief.Rules);
                    return 1;
                case Function.Engine:
                    C3Luau.SetTop(stack, 0);
                    C3LuaRecords.Push(stack, new EngineRules
                    {
                        EndlessFoodReserve = definitions.Rules.InfiniteOrderFoodReserve, StandingSeconds = definitions.Rules.SquadHoldSeconds,
                        MarketAiRole = definitions.Rules.MarketAiRole, MillFieldReach = C3MillSeedingSystem.FieldReach(definitions.Rules.Sowing)
                    });
                    return 1;
                case Function.Submit: return Submit(stack, section);
                case Function.Report:
                {
                    string kind = C3Luau.Text(stack, 1) ?? throw new C3BotCallException("kind must be a string.");
                    string fields = Fields(stack, 2);
                    Outbox.Reports.Add((kind, fields));
                    C3Luau.SetTop(stack, 0);
                    return 0;
                }
                case Function.Draw:
                    Draw(stack);
                    C3Luau.SetTop(stack, 0);
                    return 0;
                case Function.Log:
                {
                    string text = C3Luau.Text(stack, 1) ?? throw new C3BotCallException("text must be a string.");
                    if (Outbox.Logged < C3LuaBot.MaximumCallLogLines) Outbox.Logs.Add((false, text));
                    else if (Outbox.Logged == C3LuaBot.MaximumCallLogLines) Outbox.Logs.Add((true, "(this call logs no more lines)"));
                    Outbox.Logged++;
                    C3Luau.SetTop(stack, 0);
                    return 0;
                }
                default:
                    throw new C3BotCallException($"c3 has no direct call {call}.");
            }
        }

        // One record of the gameplay data a script reads (c3.luau keeps it):
        // data(field, key) as C3BotGameplayData.Push answers it, with
        // "definitions" the definitions rows name, by index or name.
        private int Data(IntPtr stack)
        {
            string field = C3Luau.Text(stack, 1) ?? throw new C3BotCallException("A data field is a string.");
            int type = C3Luau.Type(stack, 2);
            object? key = type == C3Luau.Number ? C3Luau.ToNumber(stack, 2) : type == C3Luau.String ? C3Luau.Text(stack, 2) : null;
            object data = catalogs.Data ?? throw new C3BotCallException("The match has no gameplay data.");
            C3Luau.SetTop(stack, 0);
            if (field == "definitions")
            {
                if (key == null)
                {
                    C3Luau.PushNumber(stack, definitions.ByIndex.Length - 1);
                    return 1;
                }

                int index = DefinitionArgument(stack, key);
                if (index == 0 || !C3BotGameplayData.PushDefinition(stack, data, definitions.ByIndex[index].Name, index))
                {
                    C3Luau.PushNil(stack);
                    return 1;
                }

                Stamp(stack, K_speed, definitions.ByIndex[index].Speed);
                C3Luau.PushNumber(stack, index);
                return 2;
            }

            if (!C3BotGameplayData.Push(stack, data, field, key))
            {
                C3Luau.SetTop(stack, 0);
                C3Luau.PushNil(stack);
                return 1;
            }

            // A formation's record carries the number squads and commands name it by.
            if (field == "formations" && key != null)
                Stamp(stack, K_number, catalogs.Formations.DefinitionAt((int)C3Luau.ToNumber(stack, 2) - 1).Id);
            return C3Luau.GetTop(stack);
        }

        // Adds a field the engine knows to the record a data read built, at 1.
        private static void Stamp(IntPtr stack, FieldKey key, double value)
        {
            C3Luau.SetReadOnly(stack, 1, 0);
            C3Luau.PushNumber(stack, value);
            C3Luau.SetField(stack, 1, key.Pointer);
            C3Luau.SetReadOnly(stack, 1, 1);
        }

        private int DefinitionArgument(IntPtr stack, object key) => key is string name
            ? definitions.ByName.TryGetValue(name, out int named) ? named : 0
            : (int)(double)key is var number && number > 0 && number < definitions.ByIndex.Length ? number : 0;

        private C3PerceptionMap Public => Index?.Map ?? throw new C3BotCallException("The match has no map yet.");

        // The rows the last query put in its scratch, as a buffer and a count.
        private int Rows<T>(IntPtr stack, int count) where T : unmanaged
        {
            ReadOnlySpan<T> rows = typeof(T) == typeof(OwnRow)
                ? MemoryMarshal.Cast<OwnRow, T>(owns.AsSpan(0, count))
                : MemoryMarshal.Cast<SeenRow, T>(knowns.AsSpan(0, count));
            C3Luau.SetTop(stack, 0);
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(rows));
            C3Luau.PushNumber(stack, count);
            return 2;
        }

        private static int Push<T>(IntPtr stack, Span<T> rows) where T : unmanaged => Push(stack, (ReadOnlySpan<T>)rows);

        private static int Push<T>(IntPtr stack, ReadOnlySpan<T> rows) where T : unmanaged
        {
            C3Luau.SetTop(stack, 0);
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(rows));
            C3Luau.PushNumber(stack, rows.Length);
            return 2;
        }

        // A filter's point, at, which nearest and route sort from and a
        // radius draws a circle round; the radius clamped to the map.
        private struct Circle
        {
            public bool Given;
            public float2 Centre;
            public float Radius;

            public bool Holds(float x, float z) => !Given || math.distancesq(Centre, new float2(x, z)) <= Radius * Radius;
        }

        private Circle Within(IntPtr stack, int filter)
        {
            Circle circle = new() { Centre = PointField(stack, filter, K_at) };
            if (!Has(stack, filter, K_at))
            {
                string? needs = Flag(stack, filter, K_nearest) ? "nearest" : Flag(stack, filter, K_route) ? "route"
                    : Has(stack, filter, K_radius) ? "radius" : null;
                if (needs != null) throw new C3BotCallException($"A filter with {needs} names its point, at.");
                return circle;
            }

            if (!Has(stack, filter, K_radius)) return circle;
            circle.Given = true;
            float map = Index != null ? math.cmax(new float2(Index.Grid.Columns, Index.Grid.Rows)) * Index.Grid.CellSize : 1e6f;
            circle.Radius = math.clamp((float)Field(stack, filter, K_radius, 0), 0, map);
            return circle;
        }

        private int Limit(IntPtr stack, int filter) =>
            (int)math.clamp(Field(stack, filter, K_limit, MaximumRows), 0, MaximumRows);

        private int Own(IntPtr stack, in C3TeamSection section)
        {
            int count = 0;
            if (section.Own.Count == 0) return 0;
            int kind = (int)Field(stack, 1, K_class, -1);
            int definition = (int)Field(stack, 1, K_definition, 0);
            int activity = (int)Field(stack, 1, K_activity, -1);
            int gathered = (int)Field(stack, 1, K_gathered, -2);
            int army = (int)Field(stack, 1, K_army, 0);
            double squad = Field(stack, 1, K_squad, 0);
            int landmass = (int)Field(stack, 1, K_landmass, 0);
            bool idle = Flag(stack, 1, K_idle);
            bool nearest = Flag(stack, 1, K_nearest);
            double changed = Field(stack, 1, K_changed, -1);
            Circle circle = Within(stack, 1);
            int limit = Limit(stack, 1);
            bool Keep(in OwnRow row) =>
                (definition == 0 || row.Definition == definition) && (activity < 0 || (int)row.Activity == activity) &&
                (gathered == -2 || row.Gathered == gathered) && (army == 0 || row.Army == army) &&
                (squad == 0 || row.Squad == squad) && (!idle || row.Order == 0 && row.Activity == C3UnitActivityKind.Idle) &&
                circle.Holds(row.X, row.Z) && row.Changed > changed &&
                (landmass == 0 || Public.RegionAt(Public.Grid.CellOf(new float2(row.X, row.Z))) == landmass);
            if (circle.Given)
            {
                int start = 0, end = 0;
                foreach (C3OwnRun run in section.OwnRuns.Span)
                {
                    if (run.Slot != slot || kind >= 0 && run.Class != kind) continue;
                    if (end == 0) start = run.Start;
                    end = run.Start + run.Count;
                }

                C3CellRows cells = Public.Grid.RowsNear(section.OwnCells, circle.Centre, circle.Radius);
                while (cells.Next(out int first, out int last))
                for (int entry = first; entry < last; entry++)
                {
                    int index = section.OwnCellRows[entry];
                    if (index < start || index >= end || !Keep(in section.Own[index])) continue;
                    Grow(ref rowIndices, count);
                    rowIndices[count++] = index;
                }

                // Preserve the slot's class and id order before applying nearest or limit.
                Array.Sort(rowIndices, 0, count);
                Grow(ref owns, count);
                for (int row = 0; row < count; row++) owns[row] = section.Own[rowIndices[row]];
            }
            else
            {
                foreach (C3OwnRun run in section.OwnRuns.Span)
                {
                    if (run.Slot != slot || kind >= 0 && run.Class != kind) continue;
                    for (int index = run.Start; index < run.Start + run.Count; index++)
                    {
                        ref readonly OwnRow row = ref section.Own[index];
                        if (!Keep(row)) continue;
                        Grow(ref owns, count);
                        owns[count++] = row;
                    }
                }
            }

            if (nearest) count = Nearest(owns, count, circle.Centre, row => new float2(row.X, row.Z));
            return math.min(count, limit);
        }

        private int WeightedSum(IntPtr stack, in C3TeamSection section)
        {
            ReadOnlySpan<byte> bytes = C3Luau.BufferBytes(stack, 2);
            if (bytes.Length != definitions.ByIndex.Length * sizeof(double))
                throw new C3BotCallException("weighted_sum needs one float64 weight per definition, including index zero.");
            ReadOnlySpan<double> weights = MemoryMarshal.Cast<byte, double>(bytes);
            int count = Known(stack, section, weights, out WeightedObservation sum);
            for (int index = 0; index < count; index++)
            {
                int row = rowIndices[index];
                if (row >= 0)
                {
                    ref readonly SeenRow seen = ref section.Known[row];
                    sum.Add(seen.X, seen.Z, weights[seen.Definition]);
                }
                else
                {
                    ref readonly OwnRow ally = ref section.Own[~row];
                    sum.Add(ally.X, ally.Z, weights[ally.Definition]);
                }
            }

            if (!double.IsFinite(sum.Total) || !double.IsFinite(sum.X) || !double.IsFinite(sum.Z))
                throw new C3BotCallException("weighted_sum weights must produce finite sums.");
            C3Luau.PushNumber(stack, sum.Total);
            if (sum.Total > 0) C3Luau.PushPoint(stack, new float2((float)(sum.X / sum.Total), (float)(sum.Z / sum.Total)));
            else C3Luau.PushNil(stack);
            return 2;
        }

        private struct WeightedObservation
        {
            public double Total, X, Z;

            public void Add(float x, float z, double weight)
            {
                if (!double.IsFinite(weight) || weight < 0)
                    throw new C3BotCallException("weighted_sum weights must be finite and nonnegative.");
                Total += weight;
                X += x * weight;
                Z += z * weight;
            }
        }

        private int Known(IntPtr stack, in C3TeamSection section) =>
            Known(stack, section, ReadOnlySpan<double>.Empty, out _);

        // A weighted query only needs scratch when nearest changes the order
        // or the rows that make the limit. Its scratch holds row indices.
        private int Known(IntPtr stack, in C3TeamSection section, ReadOnlySpan<double> weights, out WeightedObservation sum)
        {
            sum = default;
            int count = 0;
            int owner = (int)Field(stack, 1, K_owner, 0);
            bool? hostile = Has(stack, 1, K_hostile) ? Flag(stack, 1, K_hostile) : null;
            int kind = (int)Field(stack, 1, K_class, -1);
            bool visibleOnly = Flag(stack, 1, K_visible);
            bool nearest = Flag(stack, 1, K_nearest);
            Circle circle = Within(stack, 1);
            int limit = Limit(stack, 1);
            bool weighted = !weights.IsEmpty;
            bool Full() => !nearest && count >= limit;
            int first = 0, last = section.Known.Count;
            C3CellRows cells = circle.Given && last > 0
                ? Public.Grid.RowsNear(section.KnownCells, circle.Centre, circle.Radius) : default;
            while (!Full() && (circle.Given ? cells.Next(out first, out last) : first < last))
            {
                for (int index = first; index < last && !Full(); index++)
                {
                    ref readonly SeenRow row = ref section.Known[index];
                    if (owner != 0 && row.Owner != owner || kind >= 0 && (int)row.Class != kind ||
                        visibleOnly && !row.Visible || hostile != null && row.Hostile != hostile || !circle.Holds(row.X, row.Z))
                        continue;
                    if (!weighted)
                    {
                        Grow(ref knowns, count);
                        knowns[count] = row;
                    }
                    else if (nearest) IndexKnown(count, index, row.X, row.Z, circle.Centre);
                    else sum.Add(row.X, row.Z, weights[row.Definition]);
                    count++;
                }

                first = last;
            }

            // Allies of the team: whole, as the team sees them.
            foreach (C3OwnRun run in section.OwnRuns.Span)
            {
                if (Full()) break;
                if (run.Slot == slot || owner != 0 && run.Slot != owner || hostile == true ||
                    kind >= 0 && run.Class != kind) continue;
                for (int index = run.Start; index < run.Start + run.Count && !Full(); index++)
                {
                    ref readonly OwnRow own = ref section.Own[index];
                    if (!circle.Holds(own.X, own.Z)) continue;
                    if (!weighted)
                    {
                        Grow(ref knowns, count);
                        knowns[count] = new SeenRow
                        {
                            Id = own.Id, SeenTick = Index!.Tick, X = own.X, Z = own.Z, Facing = own.Facing,
                            Definition = own.Definition, Health = own.Health, MaximumHealth = own.MaximumHealth, Army = own.Army,
                            Class = own.Class, Owner = (byte)run.Slot, Visible = true
                        };
                    }
                    else if (nearest) IndexKnown(count, ~index, own.X, own.Z, circle.Centre);
                    else sum.Add(own.X, own.Z, weights[own.Definition]);
                    count++;
                }
            }

            if (weighted)
            {
                if (!nearest) return 0;
                Array.Sort(keys, rowIndices, 0, count);
            }
            else if (nearest) count = Nearest(knowns, count, circle.Centre, row => new float2(row.X, row.Z));
            return math.min(count, limit);
        }

        private void IndexKnown(int count, int row, float x, float z, float2 centre)
        {
            Grow(ref keys, count);
            Grow(ref rowIndices, count);
            keys[count] = math.distancesq(new float2(x, z), centre);
            rowIndices[count] = row;
        }

        // An own object whole, another as the team knows it, or nil: an id
        // the team never saw answers as one that never existed.
        private int Object(IntPtr stack, in C3TeamSection section)
        {
            double id = Number(stack, 1, 0);
            if (C3IdRow.Find(section.OwnIds, id) is int own && section.Own[own] is var row)
            {
                bool mine = OwnerOf(section, own) == slot;
                if (mine)
                {
                    owns[0] = row;
                    Rows<OwnRow>(stack, 1);
                    C3Luau.PushBoolean(stack, 1);
                    return 3;
                }

                knowns[0] = new SeenRow
                {
                    Id = row.Id, SeenTick = Index!.Tick, X = row.X, Z = row.Z, Facing = row.Facing, Definition = row.Definition,
                    Health = row.Health, MaximumHealth = row.MaximumHealth, Army = row.Army, Class = row.Class, Owner = (byte)OwnerOf(section, own), Visible = true
                };
                Rows<SeenRow>(stack, 1);
                C3Luau.PushBoolean(stack, 0);
                return 3;
            }

            if (C3IdRow.Find(section.KnownIds, id) is int known)
            {
                knowns[0] = section.Known[known];
                Rows<SeenRow>(stack, 1);
                C3Luau.PushBoolean(stack, 0);
                return 3;
            }

            C3Luau.SetTop(stack, 0);
            C3Luau.PushNil(stack);
            return 1;
        }

        private static int OwnerOf(in C3TeamSection section, int row)
        {
            foreach (C3OwnRun run in section.OwnRuns.Span)
                if (row >= run.Start && row < run.Start + run.Count)
                    return run.Slot;
            return 0;
        }

        private int Census(IntPtr stack, in C3TeamSection section)
        {
            int of = (int)Number(stack, 1, 0);
            foreach (C3SlotRun run in section.CensusRuns.Span)
                if (run.Slot == of)
                    return Push(stack, section.Census.Span.Slice(run.Start, run.Count));
            return Push(stack, ReadOnlySpan<CensusRow>.Empty);
        }

        private ArmyRow[] armies = new ArmyRow[16];
        private StartRow[] starts = new StartRow[16];
        // By row of starts: its index in the public map's starts, or -1.
        private int[] startSources = new int[16];

        // The starts as the seat's player knows them: a
        // row a slot with its team and relation, its place where the room's
        // full preview showed it, it is the seat's or an ally's, or the team
        // explored it.
        private int Starts(in C3TeamSection section)
        {
            int length = Public.Starts.Length;
            Grow(ref starts, length);
            Grow(ref startSources, length);
            ReadOnlySpan<byte> explored = section.Explored.Span;
            int own = Teams.TryGetValue(slot, out int ownTeam) ? ownTeam : 0;
            for (int index = 0; index < length; index++)
            {
                (uint of, float2 at) = Public.Starts[index];
                int team = Teams.TryGetValue(of, out int found) ? found : 0;
                C3BotRelation relation = of == slot ? C3BotRelation.Own
                    : team != 0 && team == own ? C3BotRelation.Ally : C3BotRelation.Hostile;
                int cell = Public.Grid.CellOf(at);
                bool known = relation != C3BotRelation.Hostile || Preview == C3MapPreview.Full ||
                             cell < explored.Length && explored[cell] != 0;
                starts[index] = new StartRow
                {
                    X = known ? at.x : 0, Z = known ? at.y : 0, Slot = (int)of, Team = team, Relation = relation, Known = known,
                    Score = Brief.Scores.TryGetValue(of, out int score) ? score : -1,
                    Result = Brief.Results.TryGetValue(of, out C3PlayerResult result) ? result : C3PlayerResult.Playing
                };
                startSources[index] = known ? index : -1;
            }

            return length;
        }

        private ArmyRow Relate(in C3TeamSection section, ArmyRow row)
        {
            if (row.Owner == slot) row.Relation = C3BotRelation.Own;
            else if (row.Relation == C3BotRelation.Own) row.Relation = C3BotRelation.Ally;
            return row;
        }

        private int Armies(IntPtr stack, in C3TeamSection section)
        {
            int owner = (int)Field(stack, 1, K_owner, 0);
            int relation = (int)Field(stack, 1, K_relation, -1);
            int medium = (int)Field(stack, 1, K_medium, -1);
            float strength = (float)Field(stack, 1, K_strength, float.NegativeInfinity);
            Circle circle = Within(stack, 1);
            int limit = Limit(stack, 1);
            int count = 0;
            foreach (ArmyRow source in section.Armies.Span)
            {
                ArmyRow row = Relate(section, source);
                if (owner != 0 && row.Owner != owner || relation >= 0 && (int)row.Relation != relation ||
                    medium >= 0 && (int)row.Medium != medium || row.Strength < strength || !circle.Holds(row.X, row.Z))
                    continue;
                Grow(ref armies, count);
                armies[count++] = row;
            }

            if (Flag(stack, 1, K_nearest)) count = Nearest(armies, count, circle.Centre, row => new float2(row.X, row.Z));
            return Push(stack, armies.AsSpan(0, math.min(count, limit)));
        }

        // An army's row, or nil with what became of it: merged (and into
        // which), lost from sight or destroyed in sight.
        private int Army(IntPtr stack, in C3TeamSection section)
        {
            int id = (int)Number(stack, 1, 0);
            foreach (ArmyRow row in section.Armies.Span)
                if (row.Id == id)
                {
                    armies[0] = Relate(section, row);
                    return Push(stack, armies.AsSpan(0, 1));
                }

            C3Luau.SetTop(stack, 0);
            C3Luau.PushNil(stack);
            C3Luau.PushNil(stack);
            for (int index = section.ArmyEnds.Count - 1; index >= 0; index--)
            {
                C3ArmyEnd end = section.ArmyEnds[index];
                if (end.Id != id) continue;
                C3Luau.Push(stack, end.Fate switch { C3ArmyFate.Merged => "merged", C3ArmyFate.Destroyed => "destroyed", _ => "lost" });
                C3Luau.PushNumber(stack, end.Into);
                return 4;
            }

            return 2;
        }

        private int ArmyUnits(IntPtr stack, in C3TeamSection section)
        {
            ReadOnlySpan<double> units = Members(section, (int)Number(stack, 1, 0));
            return Push(stack, units);
        }

        // An own army's members; empty for any other id.
        private ReadOnlySpan<double> Members(in C3TeamSection section, int id)
        {
            for (int index = 0; index < section.Armies.Count; index++)
            {
                if (section.Armies[index].Id != id || section.Armies[index].Owner != slot) continue;
                int2 run = section.ArmyRuns[index];
                return section.ArmyMembers.Span.Slice(run.x, run.y);
            }

            return ReadOnlySpan<double>.Empty;
        }

        private PatchRow[] patches = new PatchRow[64];

        private int Patches(IntPtr stack, in C3TeamSection section)
        {
            int kind = (int)Field(stack, 1, K_kind, -1);
            int landmass = (int)Field(stack, 1, K_landmass, 0);
            int least = (int)Field(stack, 1, K_resources, 1);
            Circle circle = Within(stack, 1);
            bool byRoute = Flag(stack, 1, K_route);
            int limit = Limit(stack, 1);
            float[]? costs = byRoute ? routes.Flood(Public, circle.Centre, C3ObjectMedium.Land) : null;
            int count = 0;
            foreach (PatchRow source in section.Patches.Span)
            {
                if (kind >= 0 && (int)source.Kind != kind || landmass != 0 && source.Landmass != landmass ||
                    source.Resources < least || !circle.Holds(source.X, source.Z))
                    continue;
                PatchRow row = source;
                if (costs != null) row.Route = costs[Public.Grid.CellOf(new float2(row.X, row.Z))];
                if (costs != null && row.Route < 0) continue;
                Grow(ref patches, count);
                patches[count++] = row;
            }

            if (costs != null)
            {
                Grow(ref keys, count);
                for (int index = 0; index < count; index++) keys[index] = patches[index].Route;
                Array.Sort(keys, patches, 0, count);
            }
            else if (Flag(stack, 1, K_nearest)) count = Nearest(patches, count, circle.Centre, row => new float2(row.X, row.Z));

            return Push(stack, patches.AsSpan(0, math.min(count, limit)));
        }

        private DepositRow[] deposits = new DepositRow[16];

        private int Deposits(IntPtr stack, in C3TeamSection section)
        {
            int kind = (int)Field(stack, 1, K_kind, -1);
            int landmass = (int)Field(stack, 1, K_landmass, 0);
            bool free = Flag(stack, 1, K_free);
            Circle circle = Within(stack, 1);
            int limit = Limit(stack, 1);
            int count = 0;
            foreach (DepositRow row in section.Deposits.Span)
            {
                if (kind >= 0 && (int)row.Kind != kind || landmass != 0 && row.Landmass != landmass || free && !row.Free ||
                    !circle.Holds(row.X, row.Z))
                    continue;
                Grow(ref deposits, count);
                deposits[count++] = row;
            }

            if (Flag(stack, 1, K_nearest)) count = Nearest(deposits, count, circle.Centre, row => new float2(row.X, row.Z));
            return Push(stack, deposits.AsSpan(0, math.min(count, limit)));
        }

        private ShoreRow[] shores = new ShoreRow[16];

        private int Shores(IntPtr stack, in C3TeamSection section)
        {
            int landmass = (int)Field(stack, 1, K_landmass, 0);
            int water = (int)Field(stack, 1, K_water, 0);
            Circle circle = Within(stack, 1);
            int limit = Limit(stack, 1);
            int count = 0;
            foreach (ShoreRow source in Public.Shores)
            {
                if (landmass != 0 && source.Landmass != landmass || water != 0 && source.Water != water ||
                    !circle.Holds(source.X, source.Z))
                    continue;
                ShoreRow row = source;
                row.LandDanger = LayerAt(section, C3PerceptionLayer.LandDanger, new float2(row.X, row.Z));
                row.WaterDanger = LayerAt(section, C3PerceptionLayer.WaterDanger, new float2(row.MooringX, row.MooringZ));
                Ferries(section, ref row);
                Grow(ref shores, count);
                shores[count++] = row;
            }

            if (Flag(stack, 1, K_nearest)) count = Nearest(shores, count, circle.Centre, row => new float2(row.X, row.Z));
            return Push(stack, shores.AsSpan(0, math.min(count, limit)));
        }

        // Each cell's area, the areas, and the chokes on each one's rim.
        private int Areas(IntPtr stack)
        {
            C3PerceptionAreas areas = Public.Areas;
            C3Luau.SetTop(stack, 0);
            C3Luau.CreateTable(stack, 0, 4);
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(areas.Cells.AsSpan()));
            C3Luau.SetField(stack, -2, K_cells.Pointer);
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(areas.Areas.AsSpan()));
            C3Luau.SetField(stack, -2, K_areas.Pointer);
            C3Luau.PushNumber(stack, areas.Areas.Length);
            C3Luau.SetField(stack, -2, K_count.Pointer);
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(areas.Rims.AsSpan()));
            C3Luau.SetField(stack, -2, K_rims.Pointer);
            return 1;
        }

        private ChokeRow[] chokes = new ChokeRow[16];

        private int Chokes(IntPtr stack)
        {
            int area = (int)Field(stack, 1, K_area, 0);
            int landmass = (int)Field(stack, 1, K_landmass, 0);
            Circle circle = Within(stack, 1);
            int limit = Limit(stack, 1);
            int count = 0;
            foreach (ChokeRow row in Public.Areas.Chokes)
            {
                if (area != 0 && row.First != area && row.Second != area || landmass != 0 && row.Landmass != landmass ||
                    !circle.Holds(row.X, row.Z))
                    continue;
                Grow(ref chokes, count);
                chokes[count++] = row;
            }

            if (Flag(stack, 1, K_narrowest))
            {
                Grow(ref keys, count);
                for (int index = 0; index < count; index++) keys[index] = chokes[index].Width;
                Array.Sort(keys, chokes, 0, count);
            }
            else if (Flag(stack, 1, K_nearest)) count = Nearest(chokes, count, circle.Centre, row => new float2(row.X, row.Z));

            return Push(stack, chokes.AsSpan(0, math.min(count, limit)));
        }

        // How far a base spot reaches for the resources and deposits it counts.
        private const float BaseReach = 40f;

        private BaseSpotRow[] spots = new BaseSpotRow[16];

        // Base spots with what the team knows in reach, and a second buffer
        // of float32: each row's land route from every start, in the order
        // of c3.map()'s starts.
        private int BaseSpots(IntPtr stack, in C3TeamSection section)
        {
            int landmass = (int)Field(stack, 1, K_landmass, 0);
            int area = (int)Field(stack, 1, K_area, 0);
            float highest = (float)Field(stack, 1, K_danger, float.PositiveInfinity);
            Circle circle = Within(stack, 1);
            bool byRoute = Flag(stack, 1, K_route);
            int limit = Limit(stack, 1);
            C3PerceptionAreas areas = Public.Areas;
            float[]? costs = byRoute ? routes.Flood(Public, circle.Centre, C3ObjectMedium.Land) : null;
            int count = 0;
            for (int index = 0; index < areas.Spots.Length; index++)
            {
                C3BaseSpot spot = areas.Spots[index];
                if (landmass != 0 && spot.Landmass != landmass || area != 0 && spot.Area != area || !circle.Holds(spot.X, spot.Z))
                    continue;
                float2 centre = new(spot.X, spot.Z);
                BaseSpotRow row = new()
                {
                    Id = spot.Id, X = spot.X, Z = spot.Z, Room = spot.Room, Area = spot.Area, Landmass = spot.Landmass,
                    Danger = LayerAt(section, C3PerceptionLayer.LandDanger, centre),
                    Route = costs != null ? costs[Public.Grid.CellOf(centre)] : -1
                };
                if (row.Danger > highest || costs != null && row.Route < 0) continue;
                foreach (PatchRow patch in section.Patches.Span)
                {
                    if (math.distancesq(centre, new float2(patch.X, patch.Z)) > BaseReach * BaseReach) continue;
                    switch (patch.Kind)
                    {
                        case C3ResourceKind.Food: row.Food += patch.Resources; break;
                        case C3ResourceKind.Wood: row.Wood += patch.Resources; break;
                        case C3ResourceKind.Stone: row.Stone += patch.Resources; break;
                    }
                }

                foreach (DepositRow deposit in section.Deposits.Span)
                {
                    if (math.distancesq(centre, new float2(deposit.X, deposit.Z)) > BaseReach * BaseReach) continue;
                    switch (deposit.Kind)
                    {
                        case C3ResourceKind.Gold: row.Gold++; break;
                        case C3ResourceKind.Iron: row.Iron++; break;
                        case C3ResourceKind.Coal: row.Coal++; break;
                    }

                    if (deposit.Free) row.Free++;
                }

                Grow(ref spots, count);
                spots[count++] = row;
            }

            Grow(ref keys, count);
            if (costs != null || Flag(stack, 1, K_nearest))
            {
                for (int index = 0; index < count; index++)
                    keys[index] = costs != null ? spots[index].Route : math.distancesq(new float2(spots[index].X, spots[index].Z), circle.Centre);
                Array.Sort(keys, spots, 0, count);
            }

            count = math.min(count, limit);
            int all = Public.Starts.Length, rows = Starts(section);
            float[] fromStarts = new float[count * rows];
            for (int index = 0; index < count; index++)
            for (int start = 0; start < rows; start++)
                fromStarts[index * rows + start] = startSources[start] < 0 ? -1
                    : areas.StartRoutes[(spots[index].Id - 1) * all + startSources[start]];
            Push(stack, spots.AsSpan(0, count));
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(fromStarts.AsSpan()));
            return 3;
        }

        // How near a shore's water point a moored ferry is moored there.
        private const float ShoreReach = 16f;

        // The seat's ferries moored at the shore, and those a land command
        // sent there that still sail or land.
        private void Ferries(in C3TeamSection section, ref ShoreRow row)
        {
            foreach (C3OwnRun run in section.OwnRuns.Span)
            {
                if (run.Slot != slot || run.Class != (int)C3BotObjectClass.Ferry) continue;
                for (int index = run.Start; index < run.Start + run.Count; index++)
                {
                    ref readonly OwnRow ferry = ref section.Own[index];
                    if (ferry.Ferry == C3BotFerryState.Moored &&
                        math.distance(new float2(ferry.X, ferry.Z), new float2(row.MooringX, row.MooringZ)) <= ShoreReach)
                        row.Moored++;
                    else if (ferry.Ferry is C3BotFerryState.Sailing or C3BotFerryState.Landing &&
                             Brief.Bound.TryGetValue((ulong)ferry.Id, out int shore) && shore == row.Id)
                        row.Bound++;
                }
            }
        }

        private float LayerAt(in C3TeamSection section, C3PerceptionLayer layer, float2 point)
        {
            if (section.Layers.Count == 0) return 0;
            return section.Layers[(int)layer * Public.Grid.CellCount + Public.Grid.CellOf(point)];
        }

        private ReadOnlySpan<float> LayerOf(in C3TeamSection section, C3PerceptionLayer layer) =>
            section.Layers.Count == 0
                ? ReadOnlySpan<float>.Empty
                : section.Layers.Span.Slice((int)layer * Public.Grid.CellCount, Public.Grid.CellCount);

        private int Route(IntPtr stack, in C3TeamSection section)
        {
            float2 from = Point(stack, 1), to = Point(stack, 2);
            C3ObjectMedium medium = Medium(stack, 3);
            C3PerceptionRoutes.Options options = new()
            {
                DangerWeight = math.max(0, (float)Field(stack, 4, K_danger_weight, 0)),
                Waypoints = Flag(stack, 4, K_waypoints)
            };
            // Known buildings close edges for land units only: a ship's
            // water has none.
            ReadOnlySpan<byte> closed = Flag(stack, 4, K_known_buildings) && medium != C3ObjectMedium.Water
                ? section.Closed.Span
                : ReadOnlySpan<byte>.Empty;
            (bool reachable, float length, float worst) = routes.Route(Public, from, to, medium,
                LayerOf(section, medium == C3ObjectMedium.Water ? C3PerceptionLayer.WaterDanger : C3PerceptionLayer.LandDanger),
                options, closed, waypoints);
            C3Luau.SetTop(stack, 0);
            C3Luau.PushBoolean(stack, reachable ? 1 : 0);
            C3Luau.PushNumber(stack, length);
            C3Luau.PushNumber(stack, worst);
            if (!options.Waypoints) return 3;
            // x and z of each waypoint, float32.
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(waypoints.ToArray().AsSpan()));
            C3Luau.PushNumber(stack, waypoints.Count);
            return 5;
        }

        private readonly List<float2> waypoints = new();

        private int Danger(IntPtr stack, in C3TeamSection section)
        {
            float2 point = Point(stack, 1);
            bool water = Medium(stack, 2) == C3ObjectMedium.Water;
            C3PerceptionLayer total = water ? C3PerceptionLayer.WaterDanger : C3PerceptionLayer.LandDanger;
            C3Luau.SetTop(stack, 0);
            C3Luau.CreateTable(stack, 0, 5);
            void Set(FieldKey key, float value)
            {
                C3Luau.PushNumber(stack, value);
                C3Luau.SetField(stack, -2, key.Pointer);
            }

            Set(K_total, LayerAt(section, total, point));
            Set(K_buildings, LayerAt(section, total + 1, point));
            Set(K_ships, LayerAt(section, total + 2, point));
            Set(K_units, LayerAt(section, total + 3, point));
            Set(K_melee, LayerAt(section, total + 4, point));
            Set(K_ranged, LayerAt(section, total + 5, point));
            Set(K_artillery, LayerAt(section, total + 6, point));
            Set(K_strength, LayerAt(section, C3PerceptionLayer.HostileStrength, point));
            return 1;
        }

        private int DangerArea(IntPtr stack, in C3TeamSection section)
        {
            float2 point = Point(stack, 1);
            float radius = (float)Number(stack, 2, 0);
            C3PerceptionLayer layer = Medium(stack, 3) == C3ObjectMedium.Water ? C3PerceptionLayer.WaterDanger : C3PerceptionLayer.LandDanger;
            ReadOnlySpan<float> values = LayerOf(section, layer);
            float highest = 0, sum = 0;
            Cells(point, radius);
            foreach (int cell in cells)
            {
                float value = values.Length > cell ? values[cell] : 0;
                highest = math.max(highest, value);
                sum += value;
            }

            int count = cells.Count;
            C3Luau.SetTop(stack, 0);
            C3Luau.PushNumber(stack, highest);
            C3Luau.PushNumber(stack, count > 0 ? sum / count : 0);
            return 2;
        }

        private readonly List<int> cells = new();

        private SourceRow[] sources = new SourceRow[16];

        // The known hostile sources whose fire reaches a target of the
        // medium at the point: past their dead ground, within their reach.
        private int FireSources(IntPtr stack, in C3TeamSection section)
        {
            float2 point = Point(stack, 1);
            bool water = Medium(stack, 2) == C3ObjectMedium.Water;
            int limit = (int)math.clamp(Number(stack, 3, MaximumRows), 0, MaximumRows);
            int count = 0;
            foreach (SourceRow source in section.Sources.Span)
            {
                if ((water ? source.FireOnWater : source.FireOnLand) <= 0) continue;
                float distance = math.distance(point, new float2(source.X, source.Z));
                if (distance > source.Range || distance < source.MinimumRange) continue;
                Grow(ref sources, count);
                sources[count++] = source;
            }

            count = Nearest(sources, count, point, row => new float2(row.X, row.Z));
            return Push(stack, sources.AsSpan(0, math.min(count, limit)));
        }

        private ClusterRow[] clusters = new ClusterRow[16];
        private int[] joined = new int[64];
        private readonly Dictionary<long, List<int>> buckets = new();

        // Groups made on the spot: the own rows (with own = true) or the
        // known rows the filter picks, joined when nearer than the gap.
        private int Cluster(IntPtr stack, in C3TeamSection section)
        {
            const float widest = 64;
            float gap = math.clamp((float)Number(stack, 2, 8), 0.5f, widest);
            bool own = Flag(stack, 1, K_own);
            int count = own ? Own(stack, section) : Known(stack, section);
            int Owner(int index) => own ? (int)slot : knowns[index].Owner;
            float2 At(int index) => own ? new float2(owns[index].X, owns[index].Z) : new float2(knowns[index].X, knowns[index].Z);
            int Definition(int index) => own ? owns[index].Definition : knowns[index].Definition;
            Grow(ref joined, count);
            buckets.Clear();
            for (int index = 0; index < count; index++)
            {
                joined[index] = index;
                int2 bucket = (int2)math.floor(At(index) / gap);
                long key = (long)bucket.x << 32 | (uint)bucket.y;
                if (!buckets.TryGetValue(key, out List<int>? members)) buckets.Add(key, members = new List<int>());
                members.Add(index);
            }

            int Root(int node)
            {
                while (joined[node] != node) node = joined[node] = joined[joined[node]];
                return node;
            }

            for (int index = 0; index < count; index++)
            {
                int2 bucket = (int2)math.floor(At(index) / gap);
                for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    long key = (long)(bucket.x + dx) << 32 | (uint)(bucket.y + dz);
                    if (!buckets.TryGetValue(key, out List<int>? members)) continue;
                    foreach (int other in members)
                    {
                        if (other <= index || math.distancesq(At(index), At(other)) >= gap * gap) continue;
                        int a = Root(index), b = Root(other);
                        if (a != b) joined[math.max(a, b)] = math.min(a, b);
                    }
                }
            }

            Dictionary<int, int> groups = new();
            int made = 0;
            for (int index = 0; index < count; index++)
            {
                int root = Root(index);
                if (!groups.TryGetValue(root, out int group))
                {
                    groups.Add(root, group = made++);
                    Grow(ref clusters, group);
                    clusters[group] = new ClusterRow { Owner = (byte)Owner(index) };
                }

                ref ClusterRow row = ref clusters[group];
                float2 at = At(index);
                row.X += at.x;
                row.Z += at.y;
                row.Units++;
                int definition = Definition(index);
                if (definition > 0 && definition < definitions.ByIndex.Length) row.Strength += definitions.ByIndex[definition].AiForce;
                if (row.Owner != Owner(index)) row.Owner = 0;
            }

            for (int group = 0; group < made; group++)
            {
                clusters[group].X /= clusters[group].Units;
                clusters[group].Z /= clusters[group].Units;
            }

            for (int index = 0; index < count; index++)
            {
                ref ClusterRow row = ref clusters[groups[Root(index)]];
                row.Radius = math.max(row.Radius, math.distance(new float2(row.X, row.Z), At(index)));
            }

            return Push(stack, clusters.AsSpan(0, made));
        }

        // The cells whose centres lie in the circle, the point's own always.
        private void Cells(float2 point, float radius)
        {
            cells.Clear();
            C3PerceptionGrid grid = Public.Grid;
            radius = math.clamp(radius, 0, math.cmax(new float2(grid.Columns, grid.Rows)) * grid.CellSize);
            int2 low = grid.Coordinates(grid.CellOf(point - radius)), high = grid.Coordinates(grid.CellOf(point + radius));
            int own = grid.CellOf(point);
            for (int z = low.y; z <= high.y; z++)
            for (int x = low.x; x <= high.x; x++)
            {
                int cell = z * grid.Columns + x;
                if (cell == own || math.distancesq(grid.Centre(cell), point) <= radius * radius) cells.Add(cell);
            }
        }

        private int SafePoint(IntPtr stack, in C3TeamSection section)
        {
            float2 point = PointField(stack, 1, K_at);
            float radius = (float)Field(stack, 1, K_radius, 64);
            float below = (float)Field(stack, 1, K_below, 0.0001);
            int landmass = (int)Field(stack, 1, K_landmass, 0);
            C3ObjectMedium medium = (C3ObjectMedium)(int)Field(stack, 1, K_medium, 0);
            ReadOnlySpan<float> values = LayerOf(section, medium == C3ObjectMedium.Water ? C3PerceptionLayer.WaterDanger : C3PerceptionLayer.LandDanger);
            float best = float.MaxValue;
            int found = -1;
            C3PerceptionMap map = Public;
            Cells(point, radius);
            foreach (int cell in cells)
            {
                if (!map.Passable(cell, medium) || landmass != 0 && map.RegionAt(cell) != landmass ||
                    values.Length > cell && values[cell] >= below)
                    continue;
                float distance = math.distancesq(map.Grid.Centre(cell), point);
                if (distance >= best) continue;
                best = distance;
                found = cell;
            }
            C3Luau.SetTop(stack, 0);
            if (found < 0)
            {
                C3Luau.PushNil(stack);
                return 1;
            }

            float2 centre = found == map.Grid.CellOf(point) ? point : map.Grid.Centre(found);
            C3Luau.PushPoint(stack, centre);
            return 1;
        }

        private int Layer(IntPtr stack, in C3TeamSection section)
        {
            string name = C3Luau.Text(stack, 1) ?? throw new C3BotCallException("A layer is named by a string.");
            C3Luau.SetTop(stack, 0);
            switch (name)
            {
                case "visible":
                    C3Luau.PushBuffer(stack, section.Visible.Span);
                    return 1;
                case "explored":
                    C3Luau.PushBuffer(stack, section.Explored.Span);
                    return 1;
            }

            C3PerceptionLayer layer = name switch
            {
                "danger_land" => C3PerceptionLayer.LandDanger,
                "danger_water" => C3PerceptionLayer.WaterDanger,
                "danger_land_melee" => C3PerceptionLayer.LandDangerMelee,
                "danger_land_ranged" => C3PerceptionLayer.LandDangerRanged,
                "danger_land_artillery" => C3PerceptionLayer.LandDangerArtillery,
                "danger_water_melee" => C3PerceptionLayer.WaterDangerMelee,
                "danger_water_ranged" => C3PerceptionLayer.WaterDangerRanged,
                "danger_water_artillery" => C3PerceptionLayer.WaterDangerArtillery,
                "hostile_strength" => C3PerceptionLayer.HostileStrength,
                "own_strength" => C3PerceptionLayer.OwnStrength,
                _ => throw new C3BotCallException($"There is no layer \"{name}\".")
            };
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(LayerOf(section, layer)));
            return 1;
        }

        // Points where a building of the definition fits, nearest first: the
        // one placement rule on the static map and the obstacles the team
        // knows. The server's own check still decides. A clearance keeps to
        // the points with that much free ground round them
        // (C3ConstructionPlacementField); a mine's site is its deposit's.
        private int BuildPoints(IntPtr stack, in C3TeamSection section)
        {
            C3ConstructionDefinition building = Construction(stack, "build_points");
            float2 near = PointField(stack, 1, K_at);
            float radius = math.clamp((float)Field(stack, 1, K_max_radius, 24), 0, MaximumBuildRadius);
            float inner = (float)Field(stack, 1, K_min_radius, 0);
            float clearance = math.clamp((float)Field(stack, 1, K_clearance, 0), 0, MaximumBuildClearance);
            int landmass = (int)Field(stack, 1, K_landmass, 0);
            float highest = (float)Field(stack, 1, K_danger, float.PositiveInfinity);
            int limit = (int)math.clamp(Field(stack, 1, K_limit, 8), 0, MaximumBuildPoints);
            List<BuildPointRow> points = new();
            C3PerceptionMap map = Public;
            ReadOnlySpan<float> danger = LayerOf(section, C3PerceptionLayer.LandDanger);
            if (building.PlacementKind == C3ConstructionPlacementKind.ResourceDeposit)
            {
                // A mine stands where its deposit does; the units the team
                // sees on it still keep it off.
                bool known = Brief.Navigation.IsCreated && Brief.Terrain.IsCreated;
                if (known) KnownObstacles(section, near, radius + 16);
                foreach (DepositRow deposit in section.Deposits.Span)
                {
                    float distance = math.distance(near, new float2(deposit.X, deposit.Z));
                    if (!deposit.Free || distance > radius || distance < inner) continue;
                    if (building.Mine != null && deposit.Kind != Resource(building.Mine.ResourceKind)) continue;
                    if (known && C3ConstructionPlacement.Validate(building, new float2(deposit.X, deposit.Z), (ulong)deposit.Id,
                            ref Brief.Navigation.Value, default, ref Brief.Terrain.Value, blockers, 0f, occupied) !=
                        C3ConstructionPlacementResult.Valid)
                        continue;
                    points.Add(new BuildPointRow { X = deposit.X, Z = deposit.Z, Danger = deposit.Danger });
                }

                points.Sort((left, right) => math.distancesq(near, new float2(left.X, left.Z))
                    .CompareTo(math.distancesq(near, new float2(right.X, right.Z))));
                if (points.Count > limit) points.RemoveRange(limit, points.Count - limit);
                return Push(stack, points.ToArray().AsSpan());
            }

            if (!Brief.Navigation.IsCreated || !Brief.Terrain.IsCreated) return Push(stack, ReadOnlySpan<BuildPointRow>.Empty);
            KnownObstacles(section, near, radius + 16 + clearance);
            ref C3NavigationMapBlob navigation = ref Brief.Navigation.Value;
            ref C3CombatTerrainBlob terrain = ref Brief.Terrain.Value;
            // A spiral of ground points a step apart, nearest first.
            const float step = 2f;
            int rings = (int)math.ceil(radius / step);
            int count = 0;
            // Rings whose corners, snapped, lie within min_radius hold no point.
            for (int ring = math.max(0, (int)math.floor((inner - 1f) / (step * math.SQRT2))); ring <= rings; ring++)
            for (int side = -ring; side <= ring; side++)
            for (int edge = 0; edge < (ring == 0 ? 1 : 4); edge++)
            {
                int2 offset = edge switch
                {
                    0 => new int2(side, -ring),
                    1 => new int2(side, ring),
                    2 => new int2(-ring, side),
                    _ => new int2(ring, side)
                };
                if (ring > 0 && edge >= 2 && math.abs(side) == ring) continue;
                float2 point = C3ConstructionPlacement.SnapGround(near + (float2)offset * step);
                float distance = math.distance(point, near);
                if (distance > radius || distance < inner) continue;
                int cell = map.Grid.CellOf(point);
                if (map.KindAt(cell) != C3PerceptionMap.Land || landmass != 0 && map.RegionAt(cell) != landmass) continue;
                float here = danger.Length > cell ? danger[cell] : 0;
                if (here > highest) continue;
                if (count == candidates.Length) Array.Resize(ref candidates, count * 2);
                candidates[count++] = point;
            }

            Span<int> found = stackalloc int[limit];
            found = found[..placementField.Find(building, near, radius, ref navigation, ref terrain, blockers, occupied,
                candidates.AsSpan(0, count), limit, found, clearance)];
            foreach (int at in found)
            {
                float2 point = candidates[at];
                int cell = map.Grid.CellOf(point);
                points.Add(new BuildPointRow { X = point.x, Z = point.y, Danger = danger.Length > cell ? danger[cell] : 0 });
            }

            points.Sort((left, right) => math.distancesq(near, new float2(left.X, left.Z))
                .CompareTo(math.distancesq(near, new float2(right.X, right.Z))));
            return Push(stack, points.ToArray().AsSpan());
        }

        private static C3ResourceKind Resource(C3ResourceDepositKind kind) => kind switch
        {
            C3ResourceDepositKind.Gold => C3ResourceKind.Gold,
            C3ResourceDepositKind.Iron => C3ResourceKind.Iron,
            _ => C3ResourceKind.Coal
        };

        // The obstacles the team knows near a point: the footprints of the
        // buildings and sites it owns, sees or remembers, and the units and
        // resources it sees and the deposits it knows, as blockers.
        // What keeps a site off the ground round near, as the team knows it:
        // the map cells its buildings and walls close (occupied), the walls
        // and buildings a wall keeps clear of (wallContext), and the units
        // in sight and the resources it knows (blockers).
        private void KnownObstacles(in C3TeamSection section, float2 near, float reach)
        {
            occupied.Clear();
            blockers.Clear();
            wallContext.Clear();
            ref C3NavigationMapBlob map = ref Brief.Navigation.Value;
            foreach (C3KnownStructure structure in section.Structures.Span)
            {
                float2 at = new(structure.X, structure.Z);
                if (structure.Definition <= 0 || math.distance(near, at) > reach) continue;
                C3NationUnitId id = catalogs.NationUnits.DefinitionAt(structure.Definition - 1).Id;
                if (!catalogs.Construction.TryGetDefinition(id, out C3ConstructionDefinition? known)) continue;
                if (known.Wall != null)
                {
                    C3WallPieceDefinition piece = known.Wall.Piece(structure.Shape);
                    wallContext.Walls[C3WallLayout.WallCellAt(at)] = (structure.Owner, piece.Sprite, piece.IsGate);
                    C3ConstructionPlacement.AddFootprintCells(piece.Footprint, at, ref map, occupied);
                    continue;
                }

                IReadOnlyList<int2> footprint = structure.Shape == 0 ? known.Footprint : C3BuildingTurn.Turn(known.Footprint, structure.Shape);
                wallContext.AddBuilding(at, footprint);
                C3ConstructionPlacement.AddFootprintCells(footprint, at, ref map, occupied);
            }

            C3PerceptionGrid grid = Index?.Grid ?? default;
            C3CellRows own = grid.RowsNear(section.OwnCells, near, reach);
            while (own.Next(out int first, out int end))
            for (int index = first; index < end; index++)
            {
                ref readonly OwnRow row = ref section.Own[section.OwnCellRows[index]];
                if (row.Class != C3BotObjectClass.Building && row.Inside == 0 && math.distance(near, new float2(row.X, row.Z)) <= reach)
                    blockers.Add(new C3ConstructionPlacementBlocker(new float2(row.X, row.Z), catalogs.Construction.Placement.UnitClearance,
                        (ulong)row.Id, null));
            }

            C3CellRows knownCells = grid.RowsNear(section.KnownCells, near, reach);
            while (knownCells.Next(out int first, out int end))
            for (int index = first; index < end; index++)
            {
                ref readonly SeenRow row = ref section.Known[index];
                if (row.Class != C3BotObjectClass.Building && row.Visible && math.distance(near, new float2(row.X, row.Z)) <= reach)
                    blockers.Add(new C3ConstructionPlacementBlocker(new float2(row.X, row.Z), catalogs.Construction.Placement.UnitClearance,
                        (ulong)row.Id, null));
            }

            foreach (C3PerceptionResource resource in section.Resources.Span)
                if (math.distance(near, new float2(resource.X, resource.Z)) <= reach)
                    blockers.Add(C3ConstructionPlacement.ResourceBlocker(new float2(resource.X, resource.Z), resource.Id, resource.Kind));
            foreach (DepositRow deposit in section.Deposits.Span)
                if (math.distance(near, new float2(deposit.X, deposit.Z)) <= reach)
                    blockers.Add(C3ConstructionPlacement.ResourceBlocker(new float2(deposit.X, deposit.Z), (ulong)deposit.Id, deposit.Kind));
        }

        // c3.query.placement: each site or wall cell as an order would find
        // it, by the server's placement rule over what the team knows.
        private int Placement(IntPtr stack, in C3TeamSection section)
        {
            C3ConstructionDefinition building = Construction(stack, "placement");
            float2[] sites = Points(stack, K_sites);
            float2[] cells = Points(stack, K_wall);
            if ((sites.Length == 0) == (cells.Length == 0))
                throw new C3BotCallException("placement takes sites or a wall, one of them.");
            bool wall = cells.Length != 0;
            if (wall != (building.Wall != null))
                throw new C3BotCallException(wall ? "A wall line needs a wall definition." : "Sites need a building, not a wall.");
            if (!wall && building.PlacementKind != C3ConstructionPlacementKind.Ground)
                throw new C3BotCallException("A mine's site is its deposit's: c3.query.build_points finds them.");
            if (!Brief.Navigation.IsCreated || !Brief.Terrain.IsCreated) return Push(stack, ReadOnlySpan<PlacementRow>.Empty);
            ref C3NavigationMapBlob map = ref Brief.Navigation.Value;
            ref C3CombatTerrainBlob terrain = ref Brief.Terrain.Value;
            PlacementRow[] rows = new PlacementRow[wall ? cells.Length : sites.Length];
            if (wall)
            {
                wallCells.Clear();
                List<float2> centres = new(cells.Length);
                foreach (float2 cell in cells)
                {
                    if (math.any(math.floor(cell) != cell)) throw new C3BotCallException("A wall cell is whole numbers.");
                    int2 grid = C3WallLayout.FromUnityCell((int2)cell);
                    if (wallCells.Count > 0 && !C3WallLayout.AreAdjacent(wallCells[^1], grid))
                        throw new C3BotCallException("Each cell of a wall line is next to the one before.");
                    wallCells.Add(grid);
                    centres.Add(C3WallLayout.UnityCenter(grid));
                }

                C3WallLayout.CreateSprites(wallCells, wallSprites);
                (float2 near, float reach) = Bounds(centres);
                KnownObstacles(section, near, reach + PlacementReach);
                C3ConstructionPlacement.ValidateWallLine(building.Wall!, wallCells, wallSprites, slot, wallContext, ref map, default,
                    ref terrain, blockers, wallResults, occupied: occupied);
                for (int index = 0; index < rows.Length; index++)
                    rows[index] = new PlacementRow { X = cells[index].x, Z = cells[index].y, Placement = wallResults[index] };
                return Push(stack, rows.AsSpan());
            }

            List<float2> snapped = new(sites.Length);
            foreach (float2 site in sites) snapped.Add(C3ConstructionPlacement.SnapGround(site));
            (float2 centre, float radius) = Bounds(snapped);
            KnownObstacles(section, centre, radius + PlacementReach);
            // Sites check in order, each one that fits holding its ground
            // from those after it, as a batch order lays them.
            for (int index = 0; index < rows.Length; index++)
            {
                float2 at = snapped[index];
                C3ConstructionPlacementResult placement = C3ConstructionPlacement.Validate(building, at, 0, ref map, default,
                    ref terrain, blockers, 0f, occupied);
                if (placement == C3ConstructionPlacementResult.Valid)
                    C3ConstructionPlacement.AddFootprintCells(building.Footprint, at, ref map, occupied);
                rows[index] = new PlacementRow { X = at.x, Z = at.y, Placement = placement };
            }

            return Push(stack, rows.AsSpan());
        }

        // The circle round points: its centre and radius.
        private static (float2 Centre, float Radius) Bounds(List<float2> points)
        {
            float2 minimum = float.MaxValue, maximum = float.MinValue;
            foreach (float2 point in points)
            {
                minimum = math.min(minimum, point);
                maximum = math.max(maximum, point);
            }

            return ((minimum + maximum) / 2, math.length(maximum - minimum) / 2);
        }

        // A filter's list of points, at most MaximumPlacementCells; empty
        // when it has none.
        private static float2[] Points(IntPtr stack, FieldKey key)
        {
            C3Luau.GetField(stack, 1, key.Pointer);
            try
            {
                int type = C3Luau.Type(stack, -1);
                if (type == C3Luau.Nil) return Array.Empty<float2>();
                if (type != C3Luau.Table) throw new C3BotCallException($"{key.Name} must be a list of vectors.");
                int count = C3Luau.Length(stack, -1);
                if (count > MaximumPlacementCells)
                    throw new C3BotCallException($"placement checks at most {MaximumPlacementCells} sites or cells.");
                float2[] points = new float2[count];
                for (int index = 0; index < count; index++)
                {
                    C3Luau.GetIndex(stack, -1, index + 1);
                    float2? point = C3Luau.Point(stack, -1);
                    C3Luau.SetTop(stack, -2);
                    if (point is not { } found || !math.all(math.isfinite(found)))
                        throw new C3BotCallException($"{key.Name}[{index + 1}] must be a finite vector.");
                    points[index] = found;
                }

                return points;
            }
            finally
            {
                C3Luau.SetTop(stack, -2);
            }
        }

        // The construction definition a filter's definition names.
        private C3ConstructionDefinition Construction(IntPtr stack, string call)
        {
            int index = (int)Field(stack, 1, K_definition, 0);
            if (index <= 0 || index >= definitions.ByIndex.Length)
                throw new C3BotCallException($"{call} needs a known definition.");
            C3NationUnitId id = catalogs.NationUnits.DefinitionAt(index - 1).Id;
            return catalogs.Construction.TryGetDefinition(id, out C3ConstructionDefinition? building)
                ? building
                : throw new C3BotCallException($"{definitions.ByIndex[index].Name} is built by no builder.");
        }

        private int Economy(IntPtr stack, in C3TeamSection section)
        {
            Economy economy = new()
            {
                Food = Brief.Stock[0], Wood = Brief.Stock[1], Stone = Brief.Stock[2], Gold = Brief.Stock[3],
                Iron = Brief.Stock[4], Coal = Brief.Stock[5], Population = Brief.Population, Housing = Brief.Housing,
                Result = Brief.Result, Famine = Brief.Famine, Peace = Brief.Peace, Buy = new List<double>(Brief.Buy),
                Sell = new List<double>(Brief.Sell)
            };
            // The slot's peasants by what they do.
            int[] gathering = new int[6];
            EconomyPeasants peasants = economy.Peasants;
            foreach (C3OwnRun run in section.OwnRuns.Span)
            {
                if (run.Slot != slot || run.Class != (int)C3BotObjectClass.Peasant) continue;
                for (int index = run.Start; index < run.Start + run.Count; index++)
                {
                    ref readonly OwnRow row = ref section.Own[index];
                    if (row.Inside != 0) peasants.Mines++;
                    else if (row.Activity == C3UnitActivityKind.Building || row.Order == C3UnitOrderKind.Build) peasants.Building++;
                    else if (row.Gathered >= 0) gathering[row.Gathered]++;
                    else if (row.Order == 0) peasants.Idle++;
                }
            }

            (peasants.Food, peasants.Wood, peasants.Stone, peasants.Gold, peasants.Iron, peasants.Coal) =
                (gathering[0], gathering[1], gathering[2], gathering[3], gathering[4], gathering[5]);
            C3Luau.SetTop(stack, 0);
            C3LuaRecords.Push(stack, economy);
            return 1;
        }

        private int Map(IntPtr stack)
        {
            C3PerceptionMap map = Public;
            C3Luau.SetTop(stack, 0);
            C3Luau.CreateTable(stack, 0, 8);
            void Set(FieldKey key, double value)
            {
                C3Luau.PushNumber(stack, value);
                C3Luau.SetField(stack, -2, key.Pointer);
            }

            Set(K_columns, map.Grid.Columns);
            Set(K_rows, map.Grid.Rows);
            Set(K_cell_size, map.Grid.CellSize);
            C3Luau.PushPoint(stack, map.Grid.Origin);
            C3Luau.SetField(stack, -2, K_origin.Pointer);
            C3Luau.PushBuffer(stack, map.Cells);
            C3Luau.SetField(stack, -2, K_cells.Pointer);
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(map.Regions.AsSpan()));
            C3Luau.SetField(stack, -2, K_regions.Pointer);
            return 1;
        }

        // A host's menus, by its id or by a definition: what it produces and
        // researches, or with construction what a builder of it builds.
        private int Menu(IntPtr stack, in C3TeamSection section)
        {
            double target = Number(stack, 1, 0);
            bool construction = C3Luau.Type(stack, 2) == C3Luau.Boolean && C3Luau.ToBoolean(stack, 2) != 0;
            int? row = C3IdRow.Find(section.OwnIds, target);
            int definition = row.HasValue ? section.Own[row.Value].Definition
                : target >= 1 && target < definitions.ByIndex.Length ? (int)target : 0;
            HostOptions? menu;
            if (!construction && row is int own)
            {
                if (!Brief.HostMenus.TryGetValue((ulong)target, out menu) && section.Own[own].Progress < 0 &&
                    section.Own[own].Class == C3BotObjectClass.Building && OwnerOf(section, own) == slot &&
                    Brief.Menus.TryGetValue(definition, out HostOptions? empty) && empty.Options.Count == 0 && empty.Research.Count == 0)
                    menu = empty;
            }
            else
                (construction ? Brief.BuildMenus : Brief.Menus).TryGetValue(definition, out menu);
            C3Luau.SetTop(stack, 0);
            if (menu == null) C3Luau.PushNil(stack);
            else C3LuaRecords.Push(stack, new HostOptions { HostId = (ulong)target, Options = menu.Options, Research = menu.Research });
            return 1;
        }

        private int Submit(IntPtr stack, in C3TeamSection section)
        {
            SubmitRequest request = C3LuaRecords.ReadSubmitRequest(stack, 1) ??
                throw new C3BotCallException("submit takes a list of commands.");
            List<C3BotOrder> shaped = new(request.Commands.Length);
            foreach (Command command in request.Commands)
            {
                if (command == null) throw new C3BotCallException("The command is empty.");
                Command plain = Naval(command);
                Expand(section, plain);
                C3BotOrder order = new() { Number = nextNumber + shaped.Count + 1 };
                if (command.Land is { } land)
                {
                    if (land.FerryIds.Length == 0) throw new C3BotCallException("A land command names its ferries.");
                    if (land.Shore <= 0 || land.Shore > Public.Shores.Length) throw new C3BotCallException($"There is no shore {land.Shore}.");
                    order.Units = land.FerryIds;
                    order.Shore = land.Shore;
                }
                else if (plain.Gather is { Patch: not 0 } gather)
                {
                    if (gather.TargetId != 0) throw new C3BotCallException("A gather names a target or a patch, not both.");
                    if (gather.UnitIds.Length == 0) throw new C3BotCallException("A gather names its units.");
                    order.Units = gather.UnitIds;
                    order.Patch = gather.Patch;
                    order.Queue = gather.Queue;
                }
                else
                {
                    order.Payload = C3BotService.Shape(plain, catalogs);
                    // The units the command names, whose rows carry its number.
                    order.Units = plain.Move?.UnitIds ?? plain.Attack?.UnitIds ?? plain.Combat?.UnitIds ??
                        plain.Gather?.UnitIds ?? plain.Construct?.BuilderIds ??
                        (command.Unload != null ? new[] { command.Unload.Ferry } : Array.Empty<ulong>());
                }

                shaped.Add(order);
            }

            C3Luau.SetTop(stack, 0);
            C3Luau.CreateTable(stack, shaped.Count, 0);
            foreach (C3BotOrder order in shaped)
            {
                Outbox.Orders.Add(order);
                C3Luau.PushNumber(stack, order.Number);
                C3Luau.SetIndex(stack, -2, (int)(order.Number - nextNumber));
            }

            nextNumber += shaped.Count;
            return 1;
        }

        // Board and unload are the client's own commands under a bot's name.
        private static Command Naval(Command command)
        {
            if (command.Board is { } board)
            {
                if (board.Ferry == 0) throw new C3BotCallException("A board command names its ferry.");
                return new Command
                {
                    Combat = new CombatCommand
                    {
                        UnitIds = board.UnitIds, Army = board.Army, TargetId = board.Ferry, Queue = board.Queue,
                        Kind = C3CombatEntityCommandKind.Board
                    }
                };
            }

            if (command.Unload is not { } unload) return command;
            bool some = !string.IsNullOrEmpty(unload.Definition);
            if (unload.Amount != 0 && !some) throw new C3BotCallException("An unload of an amount names the definition.");
            return new Command
            {
                Production = new ProductionCommand
                {
                    HostId = unload.Ferry, Kind = some ? C3ProductionCommandKind.Unload : C3ProductionCommandKind.UnloadAll,
                    Product = unload.Definition, Amount = some && unload.Amount > 0 ? unload.Amount : -1
                }
            };
        }

        // An own army stands for its units, as the index has them.
        private void Expand(in C3TeamSection section, Command command)
        {
            int army = command.Move?.Army ?? command.Attack?.Army ?? command.Combat?.Army ?? command.Gather?.Army ?? 0;
            if (army == 0) return;
            ReadOnlySpan<double> members = Members(section, army);
            if (members.IsEmpty) throw new C3BotCallException($"Army {army} is no army of the seat's.");
            ulong[] given = command.Move?.UnitIds ?? command.Attack?.UnitIds ?? command.Combat?.UnitIds ?? command.Gather!.UnitIds;
            HashSet<ulong> units = new(given);
            foreach (double member in members) units.Add((ulong)member);
            ulong[] all = new ulong[units.Count];
            units.CopyTo(all);
            if (command.Move != null) command.Move.UnitIds = all;
            else if (command.Attack != null) command.Attack.UnitIds = all;
            else if (command.Combat != null) command.Combat.UnitIds = all;
            else command.Gather!.UnitIds = all;
        }

        private static string Fields(IntPtr stack, int index)
        {
            if (C3Luau.Type(stack, index) == C3Luau.Nil) return "{}";
            if (C3LuaJson.Read(stack, index) is not JObject fields)
                throw new C3BotCallException("A bot event's fields are a table with names.");
            foreach (JProperty field in fields.Properties())
                if (field.Value is not JValue)
                    throw new C3BotCallException("A bot event's fields are strings, booleans and finite numbers.");
            return fields.ToString(Newtonsoft.Json.Formatting.None);
        }

        // The shapes one think draws at most; past them, one log line.
        private const int MaximumDrawings = 4096;

        // A shape at a point: text, a line to another, a circle of a radius,
        // or cells (a buffer of float32 by perception cell); color 0xRRGGBB.
        private void Draw(IntPtr stack)
        {
            if (C3Luau.Type(stack, 1) != C3Luau.Table) throw new C3BotCallException("draw takes a shape.");
            if (Outbox.Drawings.Count >= MaximumDrawings)
            {
                if (Outbox.Drawings.Count == MaximumDrawings)
                    Outbox.Logs.Add((true, $"(a think draws {MaximumDrawings} shapes at most)"));
                Outbox.Drawings.Add(new C3BotDrawing());
                return;
            }

            float2 at = PointField(stack, 1, K_at), to = PointField(stack, 1, K_to);
            C3BotDrawing drawing = new()
            {
                X = at.x, Z = at.y, ToX = to.x, ToZ = to.y,
                Radius = (float)Field(stack, 1, K_radius, 0), Color = (int)Field(stack, 1, K_color, 0xffffff) & 0xffffff
            };
            C3Luau.GetField(stack, 1, K_text.Pointer);
            drawing.Text = C3Luau.Type(stack, -1) == C3Luau.String ? C3Luau.Text(stack, -1) : null;
            C3Luau.SetTop(stack, -2);
            C3Luau.GetField(stack, 1, K_cells.Pointer);
            if (C3Luau.Type(stack, -1) == C3Luau.Buffer)
            {
                ReadOnlySpan<byte> bytes = C3Luau.BufferBytes(stack, -1);
                if (Index != null && bytes.Length != Index.Grid.CellCount * sizeof(float))
                    throw new C3BotCallException("A drawing's cells are a float32 a perception cell.");
                drawing.Cells = MemoryMarshal.Cast<byte, float>(bytes).ToArray();
            }

            C3Luau.SetTop(stack, -2);
            drawing.Shape = drawing.Cells != null ? C3BotShape.Cells
                : drawing.Text != null ? C3BotShape.Text
                : Has(stack, 1, K_to) ? C3BotShape.Line
                : Has(stack, 1, K_radius) ? C3BotShape.Circle
                : throw new C3BotCallException("A shape is text, a line (to), a circle (radius) or cells.");
            Outbox.Drawings.Add(drawing);
        }

        private static C3ObjectMedium Medium(IntPtr stack, int index) =>
            C3Luau.Type(stack, index) == C3Luau.Number ? (C3ObjectMedium)(int)C3Luau.ToNumber(stack, index) : C3ObjectMedium.Land;

        private int DefinitionArgument(IntPtr stack, int index)
        {
            if (C3Luau.Type(stack, index) == C3Luau.String)
                return definitions.ByName.TryGetValue(C3Luau.Text(stack, index)!, out int named) ? named : 0;
            int number = (int)Number(stack, index, 0);
            return number > 0 && number < definitions.ByIndex.Length ? number : 0;
        }

        private static double Number(IntPtr stack, int index, double fallback) => C3Luau.Type(stack, index) switch
        {
            C3Luau.Number => C3Luau.ToNumber(stack, index),
            C3Luau.Nil => fallback,
            _ => throw new C3BotCallException($"Argument {index} must be a number.")
        };

        // A point argument: a vector, its x and z.
        private static float2 Point(IntPtr stack, int index) =>
            C3Luau.Point(stack, index) ?? throw new C3BotCallException($"Argument {index} must be a vector.");

        // A filter's point; zero when it has none.
        private static float2 PointField(IntPtr stack, int filter, FieldKey key)
        {
            int type = C3Luau.Type(stack, filter);
            if (type == C3Luau.Nil) return default;
            if (type != C3Luau.Table) throw new C3BotCallException("A filter is a table.");
            C3Luau.GetField(stack, filter, key.Pointer);
            int found = C3Luau.Type(stack, -1);
            float2 value = found == C3Luau.Vector ? C3Luau.Point(stack, -1)!.Value : default;
            C3Luau.SetTop(stack, -2);
            if (found != C3Luau.Vector && found != C3Luau.Nil) throw new C3BotCallException($"{key.Name} must be a vector.");
            return math.all(math.isfinite(value)) ? value : throw new C3BotCallException($"{key.Name} must be finite.");
        }

        private static bool Has(IntPtr stack, int filter, FieldKey key)
        {
            if (C3Luau.Type(stack, filter) != C3Luau.Table) return false;
            C3Luau.GetField(stack, filter, key.Pointer);
            bool has = C3Luau.Type(stack, -1) != C3Luau.Nil;
            C3Luau.SetTop(stack, -2);
            return has;
        }

        private static double Field(IntPtr stack, int filter, FieldKey key, double fallback)
        {
            int type = C3Luau.Type(stack, filter);
            if (type == C3Luau.Nil) return fallback;
            if (type != C3Luau.Table) throw new C3BotCallException("A filter is a table.");
            C3Luau.GetField(stack, filter, key.Pointer);
            int found = C3Luau.Type(stack, -1);
            double value = found == C3Luau.Number ? C3Luau.ToNumber(stack, -1) : fallback;
            C3Luau.SetTop(stack, -2);
            if (found != C3Luau.Number && found != C3Luau.Nil) throw new C3BotCallException($"{key.Name} must be a number.");
            return double.IsFinite(value) || double.IsInfinity(fallback) ? value : throw new C3BotCallException($"{key.Name} must be finite.");
        }

        private static bool Flag(IntPtr stack, int filter, FieldKey key)
        {
            if (C3Luau.Type(stack, filter) != C3Luau.Table) return false;
            C3Luau.GetField(stack, filter, key.Pointer);
            int found = C3Luau.Type(stack, -1);
            bool value = found == C3Luau.Boolean && C3Luau.ToBoolean(stack, -1) != 0;
            C3Luau.SetTop(stack, -2);
            if (found != C3Luau.Boolean && found != C3Luau.Nil) throw new C3BotCallException($"{key.Name} must be a boolean.");
            return value;
        }

        private static void Grow<T>(ref T[] rows, int count)
        {
            if (count >= rows.Length) Array.Resize(ref rows, Math.Max(rows.Length * 2, count + 1));
        }

        // Sorts the rows by distance to the point, nearest first.
        private int Nearest<T>(T[] rows, int count, float2 point, Func<T, float2> position)
        {
            Grow(ref keys, count);
            for (int index = 0; index < count; index++) keys[index] = math.distancesq(position(rows[index]), point);
            Array.Sort(keys, rows, 0, count);
            return count;
        }
    }
}
