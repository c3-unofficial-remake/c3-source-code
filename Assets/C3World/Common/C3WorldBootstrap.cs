// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // The running world's object limit. Its checkpoint keeps it with the rules.
    public struct C3WorldLimits : IComponentData
    {
        public int ObjectLimit;
    }

    // The capture start option. The original gates the periodic capture
    // check of finished objects only; unfinished buildings are always
    // capturable.
    public struct C3CapturePolicy : IComponentData
    {
        public C3CaptureRule Rule;

        // Any option but the default leaves only artillery among units.
        public readonly bool Allows(bool building, bool artillery, bool center, bool unfinished) =>
            unfinished ||
            (building
                ? Rule != C3CaptureRule.OnlyArtillery && (Rule != C3CaptureRule.NoCentersPeasants || !center)
                : Rule == C3CaptureRule.Default || artillery);
    }

    // The match's rule set, for readers that need every rule (the bot API).
    // Its content rules live in C3MatchContentRuleSet: Read and Write take both.
    public struct C3MatchRuleSet : IComponentData
    {
        internal C3MatchRules.Values Values;

        public static C3MatchRuleSet Of(C3MatchRules rules) => new() { Values = rules.Raw };
        // Without the content rules.
        public readonly C3MatchRules Rules => C3MatchRules.Of(Values, C3MatchContentRules.Default);

        public static void Write(EntityManager manager, Entity authority, C3MatchRules rules)
        {
            if (manager.HasComponent<C3MatchRuleSet>(authority)) manager.SetComponentData(authority, Of(rules));
            else manager.AddComponentData(authority, Of(rules));
            manager.World.GetOrCreateSystemManaged<C3MatchContentRuleSet>().Content = rules.Content;
        }
    }

    // Held by the world apart from its entities, so a snapshot never holds
    // it; the restore sets it again from the checkpoint's rules
    // (C3Rules.Change). It never updates.
    [DisableAutoCreation]
    public sealed partial class C3MatchContentRuleSet : SystemBase
    {
        public C3MatchContentRules Content { get; set; } = C3MatchContentRules.Default;

        protected override void OnCreate() => Enabled = false;

        protected override void OnUpdate()
        {
        }
    }

    // What a world's rules make of its components, the materializer's and
    // every rule change's alike: the authority's singletons and each
    // ledger's shortage odds. An elimination rule is set where the world has
    // one. The rule set names every preset, the defaults included. Catalogs
    // without gameplay data starve and turn nobody.
    public static class C3RuleComponents
    {
        public static void Write(EntityManager manager, Entity authority, C3MatchRules rules, C3MatchPresets presets,
            C3RuleCatalog gameRules, ushort ticksPerSecond)
        {
            rules = presets.Complete(rules);
            C3MatchRuleSet.Write(manager, authority, rules);
            Set(manager, authority, new C3CapturePolicy { Rule = rules.Capture });
            Set(manager, authority, new C3ResourceTransferPolicy { Rule = rules.ResourceTransfers });
            Set(manager, authority, new C3PeacePeriod { EndTick = presets.PeaceEndTick(rules, ticksPerSecond) });
            if (manager.HasComponent<C3EliminationRule>(authority))
            {
                manager.SetComponentData(authority,
                    new C3EliminationRule
                    {
                        AnyUnitKeepsAlive = rules.Defeat == C3DefeatRule.Units,
                        Victory = rules.Victory,
                        TimeLimitEndTick = presets.TimeLimitEndTick(rules, ticksPerSecond)
                    });
            }

            using EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            using NativeArray<Entity> ledgers = query.ToEntityArray(Allocator.Temp);
            foreach (Entity ledger in ledgers) Set(manager, ledger,
                gameRules.ShortageOdds.TryGetValue(rules.Shortages, out C3ShortageOdds odds) ? odds : default);
        }

        private static void Set<T>(EntityManager manager, Entity entity, T value) where T : unmanaged, IComponentData
        {
            if (manager.HasComponent<T>(entity)) manager.SetComponentData(entity, value);
            else manager.AddComponentData(entity, value);
        }
    }

    public struct C3PeacePeriod : IComponentData
    {
        public ulong EndTick;

        public readonly bool IsActive(ulong tick) => tick < EndTick;
    }

    // Whether a match adds a side's starting set at its start (C3StartingSet.Adds).
    public enum C3StartingSetMode : byte { Auto, Always, Never }

    public readonly struct C3TerritoryStart
    {
        public C3TerritoryStart(PlayerSlotId owner, float2 position,
            C3StartingSetMode startingSet = C3StartingSetMode.Auto, int point = -1)
        {
            Owner = owner;
            Position = position;
            StartingSet = startingSet;
            Point = point;
        }

        public PlayerSlotId Owner { get; }
        public float2 Position { get; }
        public C3StartingSetMode StartingSet { get; }
        // The start point of the map it takes, when its match says which
        // (teams that share starts); -1 for the nearest within reach.
        public int Point { get; }
    }

    // What the territory reads of a map: its navigation cells and their
    // static tags, at the navigation map's own resolution.
    public readonly struct C3TerritoryLand
    {
        // C3NavigationTraversalProfiles.Land, out of this assembly's reach:
        // a land unit enters a tag below it.
        public const int LandTagLimit = 70;

        private readonly Func<int, int, int> tag;

        public C3TerritoryLand(int columns, int rows, float cellSize, bool negativeZ, Func<int, int, int> tag)
        {
            Columns = columns;
            Rows = rows;
            CellSize = cellSize;
            NegativeZ = negativeZ;
            this.tag = tag;
        }

        public int Columns { get; }
        public int Rows { get; }
        public float CellSize { get; }
        // Whether row 0 lies at the map's +Z edge.
        public bool NegativeZ { get; }

        public static C3TerritoryLand Of(WorldTerrainBlueprint terrain) => new(terrain.NavigationWidth,
            terrain.NavigationHeight, terrain.NavigationCellSize,
            terrain.NavigationRowDirection == WorldNavigationRowDirection.NegativeZ, terrain.GetNavigationTag);

        public bool Walkable(int column, int row) => tag(column, row) < LandTagLimit;

        // The navigation cell under a Unity xz point, if the map holds it.
        public bool TryCell(float2 position, out int column, out int row)
        {
            column = (int)math.floor(position.x / CellSize + Columns * 0.5f);
            row = (int)math.floor((NegativeZ ? -position.y : position.y) / CellSize + Rows * 0.5f);
            return (uint)column < (uint)Columns && (uint)row < (uint)Rows;
        }

        public bool IsLand(float2 position) => TryCell(position, out int column, out int row) && Walkable(column, row);

        // A navigation cell's centre, Unity xz.
        public float2 Centre(int column, int row)
        {
            float2 offset = (new float2(column, row) + 0.5f - new float2(Columns, Rows) * 0.5f) * CellSize;
            return new float2(offset.x, NegativeZ ? -offset.y : offset.y);
        }
    }

    // The original's territory scan, claimed once from the start positions. An
    // authority world reads it through C3CombatTerritoryGrid.
    public sealed class C3CombatTerritory
    {
        // The original's fixed 640 m scan; maps past it get a grid covering them.
        public const int FixedGridSize = 160;
        public const int CellSize = 4;
        public const uint Unclaimed = uint.MaxValue;
        // A landmass without a start is a neutral region of its own, from
        // here up: no side's for any rule, but bordered like a side's.
        public const uint NeutralRegions = 0x80000000u;
        // A start point no player took is a neutral region too, from here up.
        public const uint EmptyStartRegions = 0xC0000000u;
        // How far from a start point a player's start takes it.
        private const float PointReach = 32f;
        // Scan cells a landmass needs to be a region of its own: 16 m square.
        public const int MinIslandCells = 16;
        // How far a start off land looks for the landmass it stands by.
        private const float StartReach = 8f;

        private readonly uint[] owners;
        private readonly int halfWidth;
        private readonly int halfHeight;
        // Per scan cell, the landmass of its land, -1 for land of several, 0
        // for none: what a smoothed border may not reach.
        private readonly int[] landPresent;
        // Per region, the landmasses its land lies on: what a smoothed border
        // between two regions may cross.
        private readonly Dictionary<uint, HashSet<int>> regionLandmasses = new();

        // What the territory was claimed from, for a world file to rebuild it.
        public int MapWidth { get; }
        public int MapHeight { get; }
        public IReadOnlyList<C3TerritoryStart> Starts { get; }
        // A player whose team's start another member claims, and that
        // member: the region is the whole team's.
        public IReadOnlyList<(uint Member, uint Region)> Shares { get; }
        // Every start point of the map, taken or not.
        public IReadOnlyList<float2> Points { get; }
        public int GridSize { get; }

        // Every start point claims the scan cells of its own landmass, the
        // land a unit walks from it, as if every point had a player: a
        // player's start takes the nearest point within PointReach, and a
        // point no player took is a neutral region. A start with no point
        // claims from where it stands. The water and every cell off a
        // landmass take the owner of the nearest land after. Without land the map is one landmass.
        public C3CombatTerritory(
            int mapWidth,
            int mapHeight,
            IReadOnlyList<C3TerritoryStart> starts,
            C3TerritoryLand? land = null,
            IReadOnlyList<float2>? points = null)
        {
            if (mapWidth <= 0 || mapHeight <= 0)
                throw new ArgumentOutOfRangeException(nameof(mapWidth));
            if (starts == null)
                throw new ArgumentNullException(nameof(starts));

            MapWidth = mapWidth;
            MapHeight = mapHeight;
            Starts = new List<C3TerritoryStart>(starts).AsReadOnly();
            Points = new List<float2>(points ?? Array.Empty<float2>()).AsReadOnly();
            halfWidth = mapWidth / 2;
            halfHeight = mapHeight / 2;
            GridSize = Math.Max(FixedGridSize, (Math.Max(mapWidth, mapHeight) + CellSize - 1) / CellSize);
            owners = new uint[GridSize * GridSize];
            Array.Fill(owners, Unclaimed);

            // The landmass each scan cell lies on, 0 for none: the one most
            // of its land navigation cells belong to, when land is at least
            // half of it. The grid past the map lies on none.
            int[] landmass = new int[owners.Length];
            landPresent = new int[owners.Length];
            int[] labels = land is { } map ? Label(map) : Array.Empty<int>();
            if (land is { } walked)
            {
                int[] total = new int[owners.Length], ground = new int[owners.Length], votes = new int[owners.Length];
                for (int row = 0; row < walked.Rows; row++)
                {
                    for (int column = 0; column < walked.Columns; column++)
                    {
                        if (!TryCell(walked.Centre(column, row), out int cell)) continue;
                        total[cell]++;
                        int label = labels[row * walked.Columns + column];
                        if (label == 0) continue;
                        ground[cell]++;
                        landPresent[cell] = landPresent[cell] == 0 || landPresent[cell] == label ? label : -1;
                        if (votes[cell] == 0) landmass[cell] = label;
                        votes[cell] += landmass[cell] == label ? 1 : -1;
                    }
                }

                for (int cell = 0; cell < owners.Length; cell++)
                    if (ground[cell] == 0 || ground[cell] * 2 < total[cell]) landmass[cell] = 0;
            }
            else
            {
                for (int column = 0; column < GridSize; column++)
                    for (int row = 0; row < GridSize; row++)
                        if (column * CellSize < 2 * halfWidth && row * CellSize < 2 * halfHeight)
                            landmass[column * GridSize + row] = landPresent[column * GridSize + row] = 1;
            }

            bool[] taken = new bool[owners.Length];
            List<int> frontier = new();
            HashSet<int> settled = new();
            List<(uint Owner, float2 Position)> seeds = new();
            bool[] pointTaken = new bool[Points.Count];
            // A start that names its point claims it, a teammate's named the
            // same shares the region; the others take the nearest within reach.
            uint[] pointOwner = new uint[Points.Count];
            List<(uint Member, uint Region)> shares = new();
            foreach (C3TerritoryStart start in starts)
            {
                if (start.Point < 0 || start.Point >= Points.Count) continue;
                if (pointTaken[start.Point])
                {
                    shares.Add((start.Owner.Value, pointOwner[start.Point]));
                    continue;
                }
                pointTaken[start.Point] = true;
                pointOwner[start.Point] = start.Owner.Value;
                seeds.Add((start.Owner.Value, Points[start.Point]));
            }
            Shares = shares.AsReadOnly();

            foreach (C3TerritoryStart start in starts)
            {
                if (!start.Owner.IsValid || !math.all(math.isfinite(start.Position)))
                    throw new ArgumentException("Territory start is outside the native scan grid.", nameof(starts));
                if (start.Point >= 0 && start.Point < Points.Count) continue;
                int nearest = -1;
                for (int point = 0; point < Points.Count; point++)
                {
                    if (pointTaken[point] || math.distance(Points[point], start.Position) > PointReach) continue;
                    if (nearest < 0 || math.distance(Points[point], start.Position) < math.distance(Points[nearest], start.Position))
                        nearest = point;
                }

                if (nearest >= 0) pointTaken[nearest] = true;
                seeds.Add((start.Owner.Value, nearest >= 0 ? Points[nearest] : start.Position));
            }

            for (int point = 0; point < Points.Count; point++)
                if (!pointTaken[point]) seeds.Add((EmptyStartRegions + (uint)point, Points[point]));

            foreach ((uint seedOwner, float2 seedPosition) in seeds)
            {
                if (!math.all(math.isfinite(seedPosition)) || !TryCell(seedPosition, out int cell))
                {
                    throw new ArgumentException(
                        "Territory start is outside the native scan grid.",
                        nameof(starts));
                }

                owners[cell] = seedOwner;
                int startLandmass = land is { } at ? LandmassBy(at, labels, seedPosition) : landmass[cell];
                if (startLandmass != 0)
                {
                    landmass[cell] = startLandmass;
                    settled.Add(startLandmass);
                }

                if (!taken[cell]) frontier.Add(cell);
                taken[cell] = true;
            }

            // The territory spreads from the claimed cells, kept to each
            // start's landmass.
            Spread(frontier, taken, owners, (cell, from) => landmass[cell] != 0 && landmass[cell] == landmass[from]);

            // Land the scan grid cuts off from its landmass's starts, behind
            // a neck narrower than a scan cell, takes the nearest of them.
            foreach (int settledLandmass in settled)
            {
                bool cutOff = false;
                for (int cell = 0; cell < owners.Length && !cutOff; cell++)
                    cutOff = landmass[cell] == settledLandmass && owners[cell] == Unclaimed;
                if (!cutOff) continue;
                uint[] nearest = (uint[])owners.Clone();
                bool[] reached = new bool[owners.Length];
                for (int cell = 0; cell < owners.Length; cell++)
                {
                    if (landmass[cell] != settledLandmass || owners[cell] == Unclaimed) continue;
                    reached[cell] = true;
                    frontier.Add(cell);
                }

                Spread(frontier, reached, nearest, (_, _) => true);
                for (int cell = 0; cell < owners.Length; cell++)
                    if (landmass[cell] == settledLandmass && owners[cell] == Unclaimed) owners[cell] = nearest[cell];
            }

            // A landmass without a start is a neutral region; under
            // MinIslandCells it is a fragment and joins, whole, the region
            // that the sea around it would mostly give it.
            Dictionary<int, int> sizes = new();
            foreach (int label in landmass)
                if (label != 0 && !settled.Contains(label)) sizes[label] = sizes.TryGetValue(label, out int size) ? size + 1 : 1;
            int[] fragment = new int[owners.Length];
            for (int cell = 0; cell < owners.Length; cell++)
            {
                if (landmass[cell] == 0 || !sizes.TryGetValue(landmass[cell], out int size) || size >= MinIslandCells) continue;
                fragment[cell] = landmass[cell];
                landmass[cell] = 0;
            }

            for (int cell = 0; cell < owners.Length; cell++)
                if (landmass[cell] != 0 && owners[cell] == Unclaimed) owners[cell] = NeutralRegions + (uint)landmass[cell];

            if (sizes.Values.Any(size => size < MinIslandCells))
            {
                uint[] sea = (uint[])owners.Clone();
                FillSea(sea);
                // A tie goes to the region of the lower first cell, so who
                // holds a region never decides it.
                Dictionary<int, Dictionary<uint, (int Count, int First)>> votes = new();
                for (int cell = 0; cell < owners.Length; cell++)
                {
                    if (fragment[cell] == 0) continue;
                    if (!votes.TryGetValue(fragment[cell], out Dictionary<uint, (int Count, int First)> count))
                        votes[fragment[cell]] = count = new();
                    count[sea[cell]] = count.TryGetValue(sea[cell], out var seen) ? (seen.Count + 1, seen.First) : (1, cell);
                }

                Dictionary<int, uint> joins = votes.ToDictionary(vote => vote.Key,
                    vote => vote.Value.OrderByDescending(count => count.Value.Count).ThenBy(count => count.Value.First).First().Key);
                for (int cell = 0; cell < owners.Length; cell++)
                {
                    if (fragment[cell] == 0) continue;
                    owners[cell] = joins[fragment[cell]];
                    landmass[cell] = fragment[cell];
                }
            }

            FillSea(owners);
            for (int cell = 0; cell < owners.Length; cell++)
            {
                if (landmass[cell] == 0) continue;
                if (!regionLandmasses.TryGetValue(owners[cell], out HashSet<int> on)) regionLandmasses[owners[cell]] = on = new();
                on.Add(landmass[cell]);
            }

            // PictureCordons: every cell off a landmass takes the owner of
            // the nearest land, neutral land too, so a border at sea runs
            // halfway between coasts.
            void FillSea(uint[] values)
            {
                Array.Clear(taken, 0, taken.Length);
                for (int cell = 0; cell < values.Length; cell++)
                {
                    if (landmass[cell] == 0 && values[cell] == Unclaimed) continue;
                    taken[cell] = true;
                    frontier.Add(cell);
                }

                Spread(frontier, taken, values, (_, _) => true);
            }
        }

        // The 4-neighbour fill, one cell a pass in cell order: a cell goes to
        // the first lower-indexed cell of the pass that reaches it.
        private void Spread(List<int> current, bool[] taken, uint[] values, Func<int, int, bool> enters)
        {
            List<int> next = new();
            while (current.Count > 0)
            {
                current.Sort();
                foreach (int cell in current)
                {
                    int column = cell / GridSize;
                    int row = cell % GridSize;
                    if (column > 0) Claim(cell - GridSize, cell);
                    if (column + 1 < GridSize) Claim(cell + GridSize, cell);
                    if (row > 0) Claim(cell - 1, cell);
                    if (row + 1 < GridSize) Claim(cell + 1, cell);
                }

                (current, next) = (next, current);
                next.Clear();
            }

            void Claim(int destination, int source)
            {
                if (taken[destination] || !enters(destination, source)) return;
                taken[destination] = true;
                values[destination] = values[source];
                next.Add(destination);
            }
        }

        // The landmasses of the navigation cells, 4-neighbour, 0 off land.
        private static int[] Label(C3TerritoryLand land)
        {
            int[] labels = new int[land.Columns * land.Rows];
            Queue<int> queue = new();
            int count = 0;
            for (int first = 0; first < labels.Length; first++)
            {
                if (labels[first] != 0 || !land.Walkable(first % land.Columns, first / land.Columns)) continue;
                labels[first] = ++count;
                queue.Enqueue(first);
                while (queue.Count > 0)
                {
                    int index = queue.Dequeue();
                    int column = index % land.Columns, row = index / land.Columns;
                    if (column > 0) Visit(index - 1, column - 1, row);
                    if (column + 1 < land.Columns) Visit(index + 1, column + 1, row);
                    if (row > 0) Visit(index - land.Columns, column, row - 1);
                    if (row + 1 < land.Rows) Visit(index + land.Columns, column, row + 1);
                }
            }

            return labels;

            void Visit(int index, int column, int row)
            {
                if (labels[index] != 0 || !land.Walkable(column, row)) return;
                labels[index] = count;
                queue.Enqueue(index);
            }
        }

        // The landmass under a start, or the nearest within StartReach of a
        // start placed off land; 0 for none.
        private static int LandmassBy(C3TerritoryLand land, int[] labels, float2 position)
        {
            if (!land.TryCell(math.clamp(position, -(new float2(land.Columns, land.Rows) * land.CellSize * 0.5f) + 0.001f,
                    new float2(land.Columns, land.Rows) * land.CellSize * 0.5f - 0.001f), out int column, out int row))
                return 0;
            int reach = (int)math.ceil(StartReach / land.CellSize);
            for (int ring = 0; ring <= reach; ring++)
            {
                for (int dy = -ring; dy <= ring; dy++)
                {
                    for (int dx = -ring; dx <= ring; dx++)
                    {
                        if (math.max(math.abs(dx), math.abs(dy)) != ring) continue;
                        int c = column + dx, r = row + dy;
                        if ((uint)c >= (uint)land.Columns || (uint)r >= (uint)land.Rows) continue;
                        int label = labels[r * land.Columns + c];
                        if (label != 0) return label;
                    }
                }
            }

            return 0;
        }

        public BlobAssetReference<C3CombatTerritoryBlob> CreateBlob()
        {
            using BlobBuilder builder = new(Unity.Collections.Allocator.Temp);
            ref C3CombatTerritoryBlob root = ref builder.ConstructRoot<C3CombatTerritoryBlob>();
            root.HalfMap = new int2(halfWidth, halfHeight);
            root.GridSize = GridSize;
            BlobBuilderArray<uint> cells = builder.Allocate(ref root.Owners, owners.Length);
            for (int cell = 0; cell < owners.Length; cell++) cells[cell] = owners[cell];
            BlobBuilderArray<C3TerritoryStartEntry> starts = builder.Allocate(ref root.Starts, Starts.Count);
            for (int index = 0; index < Starts.Count; index++)
                starts[index] = new C3TerritoryStartEntry { Slot = Starts[index].Owner.Value, Position = Starts[index].Position };
            BlobBuilderArray<uint2> shares = builder.Allocate(ref root.Shares, Shares.Count);
            for (int index = 0; index < Shares.Count; index++) shares[index] = new uint2(Shares[index].Member, Shares[index].Region);
            return builder.CreateBlobAssetReference<C3CombatTerritoryBlob>(
                Unity.Collections.Allocator.Persistent);
        }

        // The peace-time border markers, one per metre inside the map along
        // the borders between scan cells of different regions. Each border
        // runs between its junctions and map-edge ends, which stay put, and is
        // smoothed there: simplified, then averaged along itself. It takes the
        // smoothest of SmoothingLevels that stays within MaxStray of the grid
        // border and reaches no land of a landmass the grid border does not
        // touch, or else the smoothest with only the points that do not fit
        // drawn back towards the grid border. Unity xz; water says the point
        // is water, for ptborderwater.
        public List<C3BorderMarker> PeaceBorderMarkers(Func<float2, bool> water)
        {
            int columns = (2 * halfWidth + CellSize - 1) / CellSize, rows = (2 * halfHeight + CellSize - 1) / CellSize;
            int stride = rows + 1;
            Dictionary<int, List<int>> links = new();
            for (int i = 0; i < columns; i++)
            {
                for (int j = 0; j < rows; j++)
                {
                    if (i > 0 && Owner(i - 1, j) != Owner(i, j)) Link(i * stride + j, i * stride + j + 1);
                    if (j > 0 && Owner(i, j - 1) != Owner(i, j)) Link(i * stride + j, (i + 1) * stride + j);
                }
            }

            List<C3BorderMarker> markers = new();
            HashSet<int> placedEnds = new();
            HashSet<long> walked = new();
            foreach (int start in links.Keys.Where(Fixed).ToList())
                foreach (int next in links[start])
                    if (!walked.Contains(EdgeKey(start, next))) Place(Walk(start, next));
            foreach (int start in links.Keys.ToList())
                foreach (int next in links[start])
                    if (!walked.Contains(EdgeKey(start, next))) Place(Walk(start, next));
            return markers;

            void Link(int a, int b)
            {
                if (!links.TryGetValue(a, out List<int> fromA)) links[a] = fromA = new();
                if (!links.TryGetValue(b, out List<int> fromB)) links[b] = fromB = new();
                fromA.Add(b);
                fromB.Add(a);
            }

            bool Fixed(int vertex)
            {
                int i = vertex / stride, j = vertex % stride;
                return links[vertex].Count != 2 || i == 0 || j == 0 || i == columns || j == rows;
            }

            static long EdgeKey(int a, int b) => a < b ? (long)a << 32 | (uint)b : (long)b << 32 | (uint)a;

            // A border from start through next on to the next fixed vertex,
            // or round to start.
            List<int> Walk(int start, int next)
            {
                List<int> line = new() { start };
                int previous = start, current = next;
                while (true)
                {
                    walked.Add(EdgeKey(previous, current));
                    line.Add(current);
                    if (current == start || Fixed(current)) return line;
                    int onward = links[current][0] == previous ? links[current][1] : links[current][0];
                    if (walked.Contains(EdgeKey(current, onward))) return line;
                    previous = current;
                    current = onward;
                }
            }

            void Place(List<int> line)
            {
                List<float2> grid = line.Select(vertex => new float2(vertex / stride, vertex % stride)).ToList();
                (Func<float2, float2> onGrid, Func<float2, bool> fits) = Guard(grid);
                List<float2>? shown = null;
                for (int level = 0; level < SmoothingLevels && shown == null; level++)
                {
                    List<float2> smooth = Smooth(grid, 1f - level * 0.25f, 8 - 2 * level);
                    if (smooth.All(fits)) shown = smooth;
                }

                // No level fits whole: the smoothest line, each point that
                // does not fit drawn back towards the grid border until it
                // does, so only that stretch hugs the grid.
                shown ??= Smooth(grid, 1f, 8).Select(point =>
                {
                    float2 toward = onGrid(point);
                    for (int pull = 0; pull < 8 && !fits(point); pull++) point = math.lerp(toward, point, 0.5f);
                    return fits(point) ? point : toward;
                }).ToList();

                float length = 0f;
                for (int index = 1; index < shown.Count; index++) length += math.distance(shown[index - 1], shown[index]);
                length *= CellSize;
                int steps = math.max(1, (int)math.round(length));
                int segment = 0;
                float into = 0f, along = 0f;
                for (int step = 0; step <= steps; step++)
                {
                    if ((step == 0 || step == steps) && !placedEnds.Add(line[step == 0 ? 0 : line.Count - 1])) continue;
                    float target = step == steps ? length : length * step / steps;
                    while (segment < shown.Count - 2 && along + (into = math.distance(shown[segment], shown[segment + 1]) * CellSize) < target)
                    {
                        along += into;
                        segment++;
                    }

                    into = math.distance(shown[segment], shown[segment + 1]) * CellSize;
                    float2 point = step == steps ? shown[^1]
                        : math.lerp(shown[segment], shown[segment + 1], into > 0f ? math.saturate((target - along) / into) : 0f);
                    Add(point);
                }
            }

            // For one grid border: the nearest point on it, and whether a
            // point of its smoothed line fits, lying within MaxStray of it and
            // reaching no land it does not touch: its scan cell is one beside
            // the grid border, holds no land, or holds land of a landmass
            // beside it or of the two regions it parts, as at an inlet.
            (Func<float2, float2>, Func<float2, bool>) Guard(List<float2> grid)
            {
                HashSet<int> beside = new();
                HashSet<int> landmasses = new();
                Dictionary<int2, List<int>> segments = new();
                for (int index = 1; index < grid.Count; index++)
                {
                    int2 a = (int2)grid[index - 1], b = (int2)grid[index];
                    foreach (int2 end in new[] { a, b })
                    {
                        if (!segments.TryGetValue(end, out List<int> list)) segments[end] = list = new();
                        list.Add(index);
                    }

                    int2 low = math.min(a, b);
                    int2 other = a.x == b.x ? low - new int2(1, 0) : low - new int2(0, 1);
                    foreach (int2 cell in new[] { low, other })
                    {
                        if (math.any(cell < 0) || cell.x >= columns || cell.y >= rows) continue;
                        int at = cell.x * GridSize + cell.y;
                        beside.Add(at);
                        if (landPresent[at] > 0) landmasses.Add(landPresent[at]);
                        if (regionLandmasses.TryGetValue(owners[at], out HashSet<int> parted)) landmasses.UnionWith(parted);
                    }
                }

                return (OnGrid, Fits);

                float2 OnGrid(float2 point)
                {
                    float2 nearest = grid[0];
                    float best = float.MaxValue;
                    int2 home = (int2)math.floor(point);
                    for (int dx = -1; dx <= 2; dx++)
                    {
                        for (int dy = -1; dy <= 2; dy++)
                        {
                            if (!segments.TryGetValue(home + new int2(dx, dy), out List<int> list)) continue;
                            foreach (int index in list)
                            {
                                float2 a = grid[index - 1], span = grid[index] - a;
                                float2 projected = a + span * math.saturate(math.dot(point - a, span) / math.lengthsq(span));
                                float distance = math.distance(point, projected);
                                if (distance >= best) continue;
                                best = distance;
                                nearest = projected;
                            }
                        }
                    }

                    return nearest;
                }

                bool Fits(float2 point)
                {
                    if (math.distance(point, OnGrid(point)) > MaxStray) return false;
                    int2 cell = (int2)math.floor(point);
                    if (math.any(cell < 0) || cell.x >= columns || cell.y >= rows) return true;
                    int at = cell.x * GridSize + cell.y;
                    int present = landPresent[at];
                    return present == 0 || beside.Contains(at) || present > 0 && landmasses.Contains(present);
                }
            }

            // Grid vertex coordinates to the original's x and z, then Unity's.
            void Add(float2 vertex)
            {
                float x = vertex.x * CellSize - halfWidth, z = vertex.y * CellSize - halfHeight;
                if (math.abs(x) >= halfWidth || math.abs(z) >= halfHeight) return;
                float2 position = new(x, -z);
                markers.Add(new C3BorderMarker(position, water(position)));
            }
        }

        // Smoothing levels, smoothest first: level n simplifies to 1 - n / 4
        // scan cells and averages over 8 - 2n metres each way.
        private const int SmoothingLevels = 4;

        // In scan cells: the most a smoothed border strays from the grid's.
        private const float MaxStray = 0.9f;

        // Simplified, resampled each metre and averaged three times over the
        // points within reach, ends kept.
        private static List<float2> Smooth(List<float2> line, float tolerance, int reach)
        {
            List<float2> simple = Simplify(line, tolerance);
            List<float2> points = new() { simple[0] };
            for (int index = 1; index < simple.Count; index++)
            {
                int steps = math.max(1, (int)math.ceil(math.distance(simple[index - 1], simple[index]) * CellSize));
                for (int step = 1; step <= steps; step++) points.Add(math.lerp(simple[index - 1], simple[index], (float)step / steps));
            }

            float2[] current = points.ToArray(), next = new float2[current.Length];
            for (int pass = 0; pass < 3; pass++)
            {
                for (int index = 0; index < current.Length; index++)
                {
                    int span = math.min(reach, math.min(index, current.Length - 1 - index));
                    float2 sum = default;
                    for (int offset = -span; offset <= span; offset++) sum += current[index + offset];
                    next[index] = sum / (2 * span + 1);
                }

                (current, next) = (next, current);
            }

            return current.ToList();
        }

        // Douglas-Peucker, ends kept.
        private static List<float2> Simplify(List<float2> line, float tolerance)
        {
            bool[] keep = new bool[line.Count];
            keep[0] = keep[^1] = true;
            Stack<(int, int)> spans = new();
            spans.Push((0, line.Count - 1));
            while (spans.Count > 0)
            {
                (int first, int last) = spans.Pop();
                float farthest = 0f;
                int at = -1;
                for (int index = first + 1; index < last; index++)
                {
                    float distance = Distance(line[index], line[first], line[last]);
                    if (distance <= farthest) continue;
                    farthest = distance;
                    at = index;
                }

                if (at < 0 || farthest <= tolerance) continue;
                keep[at] = true;
                spans.Push((first, at));
                spans.Push((at, last));
            }

            return line.Where((_, index) => keep[index]).ToList();

            static float Distance(float2 point, float2 a, float2 b)
            {
                float2 span = b - a;
                float squared = math.lengthsq(span);
                if (squared == 0f) return math.distance(point, a);
                return math.distance(point, a + span * math.saturate(math.dot(point - a, span) / squared));
            }
        }

        private uint Owner(int column, int row) => owners[column * GridSize + row];

        private bool TryCell(float2 position, out int cell) =>
            C3CombatTerritoryBlob.TryCell(new int2(halfWidth, halfHeight), GridSize, position, out cell);
    }

    // The same markers along the playable map's edge, so the edge world
    // does not hide where the map ends: one per metre, like the peace
    // markers, on a line just outside the bound unit movement is held to,
    // so no unit stands beyond a marker; each corner once. The bound is the
    // navigation grid's extent (C3NavigationMapQueries.TryWorldToCell).
    // Unity xz; water says the point is water, for ptborderwater.
    public static class C3MapEdgeMarkers
    {
        // How far past the bound the line runs.
        public const float Outset = 0.5f;

        public static List<C3BorderMarker> Place(float boundWidth, float boundHeight, Func<float2, bool> water)
        {
            List<C3BorderMarker> markers = new();
            if (boundWidth <= 0f || boundHeight <= 0f) return markers;
            float x = boundWidth * 0.5f + Outset;
            float z = boundHeight * 0.5f + Outset;

            // North and south rows hold the corners; west and east columns
            // stop a metre short of them. Each row ends on its corner, so the
            // last step may be shorter.
            foreach (float along in Line(x))
            {
                Add(along, z);
                Add(along, -z);
            }

            foreach (float along in Line(z))
            {
                if (math.abs(along) >= z) continue;
                Add(-x, along);
                Add(x, along);
            }

            return markers;

            static IEnumerable<float> Line(float half)
            {
                for (float along = -half; along < half; along += 1f) yield return along;
                yield return half;
            }

            void Add(float px, float pz)
            {
                float2 position = new(px, pz);
                markers.Add(new C3BorderMarker(position, water(position)));
            }
        }
    }

    public readonly struct C3BorderMarker
    {
        public C3BorderMarker(float2 position, bool water)
        {
            Position = position;
            Water = water;
        }

        public float2 Position { get; }
        public bool Water { get; }
    }

    public struct C3TerritoryStartEntry
    {
        public uint Slot;
        public float2 Position;
    }

    // On the authority singleton; C3CombatBootstrapSystem disposes the blob.
    public struct C3CombatTerritoryGrid : IComponentData
    {
        public BlobAssetReference<C3CombatTerritoryBlob> Blob;
    }

    public struct C3CombatTerritoryBlob
    {
        public int2 HalfMap;
        public int GridSize;
        // Column-major, GridSize squared.
        public BlobArray<uint> Owners;
        // Where each player started: what the territory was claimed from.
        public BlobArray<C3TerritoryStartEntry> Starts;
        // A player and the teammate whose region they share (C3CombatTerritory.Shares).
        public BlobArray<uint2> Shares;

        // The owner a player's own territory is claimed under: a teammate's
        // where their team shares its start, else their own.
        public uint Region(uint slot)
        {
            for (int index = 0; index < Shares.Length; index++)
                if (Shares[index].x == slot) return Shares[index].y;
            return slot;
        }

        // False in a neutral region, which is no side's.
        public bool TryGetOwner(float2 position, out uint owner)
        {
            if (TryCell(HalfMap, GridSize, position, out int cell))
            {
                owner = Owners[cell];
                return owner < C3CombatTerritory.NeutralRegions;
            }

            owner = C3CombatTerritory.Unclaimed;
            return false;
        }

        // Whether a slot stands off its own territory: on a side's or on
        // neutral ground, which is no side's. Off the grid is no one's
        // territory either, but the original never counts it.
        public bool IsForeign(float2 position, uint slot) =>
            TryCell(HalfMap, GridSize, position, out int cell) && Owners[cell] != Region(slot);

        public bool TryScanCell(float2 position, out int2 cell) =>
            TryScanCell(HalfMap, GridSize, position, out cell);

        public static int2 ScanCell(int2 halfMap, float2 position) =>
            (int2)math.floor(new float2(position.x + halfMap.x, halfMap.y - position.y) / C3CombatTerritory.CellSize);

        public static float2 ScanCellCentre(int2 halfMap, int2 cell)
        {
            float2 offset = ((float2)cell + 0.5f) * C3CombatTerritory.CellSize;
            return new float2(offset.x - halfMap.x, halfMap.y - offset.y);
        }

        internal static bool TryScanCell(int2 halfMap, int gridSize, float2 position, out int2 cell)
        {
            cell = ScanCell(halfMap, position);
            return math.all(cell >= 0) && math.all(cell < gridSize);
        }

        internal static bool TryCell(int2 halfMap, int gridSize, float2 position, out int cell)
        {
            bool valid = TryScanCell(halfMap, gridSize, position, out int2 coordinates);
            cell = coordinates.x * gridSize + coordinates.y;
            return valid;
        }
    }

    public readonly struct SimulationTimingPolicy :
        IEquatable<SimulationTimingPolicy>
    {
        public SimulationTimingPolicy(
            ushort simulationTicksPerSecond,
            ushort snapshotsPerSecond)
        {
            if (simulationTicksPerSecond == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(simulationTicksPerSecond));
            }

            if (snapshotsPerSecond == 0 ||
                snapshotsPerSecond > simulationTicksPerSecond)
            {
                throw new ArgumentOutOfRangeException(nameof(snapshotsPerSecond));
            }

            SimulationTicksPerSecond = simulationTicksPerSecond;
            SnapshotsPerSecond = snapshotsPerSecond;
        }

        public ushort SimulationTicksPerSecond { get; }
        public ushort SnapshotsPerSecond { get; }
        public bool IsValid => SimulationTicksPerSecond != 0;

        public static SimulationTimingPolicy Standard => new(32, 16);

        public bool Equals(SimulationTimingPolicy other) =>
            SimulationTicksPerSecond == other.SimulationTicksPerSecond &&
            SnapshotsPerSecond == other.SnapshotsPerSecond;

        public override bool Equals(object obj) =>
            obj is SimulationTimingPolicy other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(
            SimulationTicksPerSecond,
            SnapshotsPerSecond);

        public static bool operator ==(
            SimulationTimingPolicy left,
            SimulationTimingPolicy right) => left.Equals(right);

        public static bool operator !=(
            SimulationTimingPolicy left,
            SimulationTimingPolicy right) => !left.Equals(right);
    }

    // What the room shows of the map before the start. Hidden modes keep
    // the spawn assignment from every member, so Manual needs Full. The
    // match keeps it: a bot knows the starts its seat's player saw.
    public enum C3MapPreview : byte { Full, TerrainOnly, Hidden }

    public sealed class WorldBootstrap
    {
        public WorldBootstrap(
            C3WorldCatalogs catalogs,
            NamedIdCatalog catalog,
            CanonicalWorldBlueprint blueprint,
            CanonicalWorldGenesis baseline,
            C3MatchRules? rules = null,
            IReadOnlyList<C3StartingGrant>? startingGrants = null,
            C3CombatTerritory? territory = null,
            IReadOnlyList<C3StartingLedger>? startingResources = null,
            bool elimination = false,
            C3MapPreview preview = C3MapPreview.Full,
            IReadOnlyList<float2>? territoryPoints = null,
            IReadOnlyDictionary<uint, int>? territoryPointOf = null,
            IReadOnlyList<C3StartingResearch>? startingResearch = null,
            C3MissionBlueprint? mission = null)
        {
            Catalogs = catalogs;
            Catalog = catalog;
            Blueprint = blueprint;
            Baseline = baseline;
            StartRules = rules ?? C3MatchRules.Default;
            StartingGrants = startingGrants ?? C3StartingGrant.None;
            StartingResources = startingResources ?? C3StartingLedger.None;
            StartingResearch = startingResearch ?? C3StartingResearch.None;
            Territory = territory ?? BuildTerritory(blueprint.Terrain, baseline, territoryPoints, territoryPointOf);
            Elimination = elimination;
            Preview = preview;
            Mission = mission;
        }

        // Non-null for campaign missions and historical battles.
        public C3MissionBlueprint? Mission { get; }

        // What the room's preview showed of the starts; a world without a
        // room's setup shows them all.
        public C3MapPreview Preview { get; }

        // The world runs the original's existence check (C3EliminationRule):
        // Custom Game and LAN room worlds do; map files (the original's
        // missions) and the editor map do not.
        public bool Elimination { get; }

        // The rules the world starts with, which only materialization and
        // file metadata read: a running world's rules change (C3Rules), so
        // everyone else reads them live (C3Rules.Live).
        public C3MatchRules StartRules { get; }
        public IReadOnlyList<C3StartingGrant> StartingGrants { get; }

        // Ledgers that replace the rules' preset for their players.
        public IReadOnlyList<C3StartingLedger> StartingResources { get; }

        // Research the start option gives its players completed.
        public IReadOnlyList<C3StartingResearch> StartingResearch { get; }
        public C3CombatTerritory Territory { get; }
        public C3WorldCatalogs Catalogs { get; }
        public NamedIdCatalog Catalog { get; }
        public CanonicalWorldBlueprint Blueprint { get; }
        public CanonicalWorldGenesis Baseline { get; }

        private static C3CombatTerritory BuildTerritory(
            WorldTerrainBlueprint terrain,
            CanonicalWorldGenesis baseline,
            IReadOnlyList<float2>? points,
            IReadOnlyDictionary<uint, int>? pointOf)
        {
            Dictionary<uint, C3TerritoryStart> starts = new();
            foreach (GenesisEntityDeclaration declaration in baseline.Entities)
            {
                if (declaration is not OwnedGenesisEntityDeclaration owned ||
                    starts.ContainsKey(owned.Owner.Value))
                {
                    continue;
                }

                starts.Add(owned.Owner.Value,
                    new C3TerritoryStart(owned.Owner,
                        owned.Pose.Position.xz, point: pointOf != null && pointOf.TryGetValue(owned.Owner.Value, out int point) ? point : -1));
            }

            return new C3CombatTerritory(
                terrain.Width,
                terrain.Height,
                new List<C3TerritoryStart>(starts.Values),
                C3TerritoryLand.Of(terrain),
                points);
        }
    }

    public interface IWorldSource
    {
        // Its loading reports to progress.
        ValueTask<WorldBootstrap> OpenAsync(
            CancellationToken cancellationToken,
            C3Runtime.C3LoadProgress? progress = null);
    }

}
