// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using C3Gameplay;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    // Non-authoritative minimap samples.
    internal static class C3MatchMinimap
    {
        internal const string Section = "minimap";
        internal const int SampleSeconds = 5;
        private const int MaximumObjects = 1000000;
        internal const int MaximumCells = 1 << 24;

        internal readonly struct Marker
        {
            internal Marker(float2 position, uint owner, bool building)
            {
                Position = position; Owner = owner; Building = building;
            }
            internal float2 Position { get; }
            internal float X => Position.x;
            internal float Z => Position.y;
            internal uint Owner { get; }
            internal bool Building { get; }
        }

        internal readonly struct SightSource
        {
            internal SightSource(float2 position, uint owner, int radius)
            {
                Position = position; Owner = owner; Radius = radius;
            }
            internal float2 Position { get; }
            internal uint Owner { get; }
            internal int Radius { get; }
        }

        // Immutable copies: the recording worker never reads a live world.
        internal sealed class Snapshot
        {
            internal Marker[] Markers = Array.Empty<Marker>();
            internal SightSource[] Sources = Array.Empty<SightSource>();
            internal C3VisionTeam[] Teams = Array.Empty<C3VisionTeam>();
            internal int Columns, Rows;
            internal float2 Origin;
        }

        internal readonly struct Source
        {
            internal Source(int cell, ushort radius, byte team)
            {
                Cell = cell; Radius = radius; Team = team;
            }
            internal int Cell { get; }
            internal ushort Radius { get; }
            internal byte Team { get; }
        }

        internal sealed class Fog
        {
            internal int Columns, Rows, TeamCount;
            internal float2 Origin;
            internal ulong Revealed;
            internal readonly Dictionary<uint, byte> Teams = new();
            internal Source[] Sources = Array.Empty<Source>();
            private int cachedTeam = -1;
            private byte[]? pixels;

            // One selected view, built on the details worker and retained for
            // the preview's lifetime. Null means the view has no fog.
            internal byte[]? Pixels(uint slot)
            {
                if (slot == 0) return null;
                int team = Teams.TryGetValue(slot, out byte assigned) ? assigned : C3VisionGrid.NoTeam;
                if (team != C3VisionGrid.NoTeam && (Revealed & (1UL << team)) != 0) return null;
                if (team == cachedTeam) return pixels;
                byte[] result = new byte[Columns * Rows];
                // Union disk spans with two writes per source row, then one
                // prefix sweep. No per-source cell stamping.
                int stride = Columns + 1;
                int[] differences = new int[stride * Rows];
                var disks = new Dictionary<int, int[]>();
                foreach (Source source in Sources)
                {
                    if (source.Team != team) continue;
                    if (!disks.TryGetValue(source.Radius, out int[] halves))
                    {
                        halves = new int[math.min(source.Radius, Rows)];
                        for (int z = 0; z < halves.Length; z++)
                        {
                            int low = 0, high = math.min(source.Radius - 1, Columns - 1);
                            while (low < high)
                            {
                                int middle = (low + high + 1) / 2;
                                if (C3VisionGrid.RadiusSees(source.Radius, new int2(middle, z))) low = middle;
                                else high = middle - 1;
                            }
                            halves[z] = low;
                        }
                        disks.Add(source.Radius, halves);
                    }
                    int x = source.Cell % Columns, y = source.Cell / Columns;
                    int first = math.max(0, y - halves.Length + 1), last = math.min(Rows - 1, y + halves.Length - 1);
                    for (int row = first; row <= last; row++)
                    {
                        int half = halves[math.abs(row - y)];
                        int offset = row * stride;
                        differences[offset + math.max(0, x - half)]++;
                        differences[offset + math.min(Columns, x + half + 1)]--;
                    }
                }
                for (int row = 0; row < Rows; row++)
                {
                    int coverage = 0;
                    for (int column = 0; column < Columns; column++)
                    {
                        coverage += differences[row * stride + column];
                        result[row * Columns + column] = coverage > 0 ? (byte)1 : (byte)0;
                    }
                }
                cachedTeam = team;
                return pixels = result;
            }

            internal bool Sees(uint slot, float2 position)
            {
                byte[]? view = Pixels(slot);
                if (view == null) return true;
                int2 cell = math.clamp((int2)math.floor(position - Origin), 0, new int2(Columns - 1, Rows - 1));
                return view[cell.y * Columns + cell.x] != 0;
            }
        }

        internal static string Entry(ulong tick, string layer) => $"minimap/{tick.ToString(CultureInfo.InvariantCulture)}/{layer}.bin";

        internal static bool TryEntry(string entry, out ulong tick, out string layer)
        {
            tick = 0; layer = string.Empty;
            if (!entry.StartsWith("minimap/", StringComparison.Ordinal)) return false;
            string[] parts = entry.Split('/');
            if (parts.Length != 3 || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out tick))
                throw new InvalidDataException("Invalid minimap entry.");
            layer = parts[2] switch
            {
                "overlay.bin" => "overlay", "fog.bin" => "fog",
                _ => throw new InvalidDataException("Unknown minimap layer.")
            };
            return true;
        }

        internal static Snapshot Capture(World world, CanonicalWorldBlueprint blueprint)
        {
            EntityManager manager = world.EntityManager;
            manager.CompleteDependencyBeforeRO<C3LifeState>();
            manager.CompleteDependencyBeforeRO<C3UnitActivity>();
            manager.CompleteDependencyBeforeRO<C3ConstructionSite>();
            using EntityQuery query = manager.CreateEntityQuery(typeof(LocalTransform), typeof(WorldEntityOwner), typeof(C3NationUnitIndex));
            query.CompleteDependency();
            int count = query.CalculateEntityCount();
            if (count > MaximumObjects) throw new InvalidDataException("Too many minimap objects.");
            using var markers = new NativeList<Marker>(count, Allocator.TempJob);
            using var sources = new NativeList<SightSource>(count, Allocator.TempJob);
            using EntityQuery catalogQuery = manager.CreateEntityQuery(typeof(C3NationUnitCatalogReference));
            new CaptureObjects
            {
                Transforms = manager.GetComponentTypeHandle<LocalTransform>(true),
                Owners = manager.GetComponentTypeHandle<WorldEntityOwner>(true),
                Definitions = manager.GetComponentTypeHandle<C3NationUnitIndex>(true),
                Kinds = manager.GetComponentTypeHandle<WorldEntityType>(true),
                Selectable = manager.GetComponentTypeHandle<WorldEntitySelectable>(true),
                Lives = manager.GetComponentTypeHandle<C3LifeState>(true),
                Activities = manager.GetComponentTypeHandle<C3UnitActivity>(true),
                Sites = manager.GetComponentTypeHandle<C3ConstructionSite>(true),
                Catalog = catalogQuery.GetSingleton<C3NationUnitCatalogReference>().Blob,
                Markers = markers, Sources = sources
            }.Run(query);
            using EntityQuery teamQuery = manager.CreateEntityQuery(typeof(C3VisionTeam));
            C3VisionTeam[] teams = teamQuery.GetSingletonBuffer<C3VisionTeam>(true).AsNativeArray().ToArray();
            // The sample keeps the reveal in force when it was taken.
            using EntityQuery rulesQuery = manager.CreateEntityQuery(typeof(C3MatchRuleSet));
            C3BalloonRule rule = rulesQuery.TryGetSingleton(out C3MatchRuleSet set) ? set.Rules.Balloon : C3BalloonRule.Default;
            for (int index = 0; index < teams.Length; index++) teams[index].Revealed = teams[index].RevealedUnder(rule);
            return new Snapshot
            {
                Columns = (int)math.ceil(blueprint.Terrain.Width), Rows = (int)math.ceil(blueprint.Terrain.Height),
                Origin = new float2(-blueprint.Terrain.Width, -blueprint.Terrain.Height) * .5f,
                Markers = markers.AsArray().ToArray(), Sources = sources.AsArray().ToArray(),
                Teams = teams
            };
        }

        [BurstCompile]
        private struct CaptureObjects : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentTypeHandle<WorldEntityType> Kinds;
            [ReadOnly] public ComponentTypeHandle<WorldEntitySelectable> Selectable;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public ComponentTypeHandle<C3ConstructionSite> Sites;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            public NativeList<Marker> Markers;
            public NativeList<SightSource> Sources;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var transforms = chunk.GetNativeArray(ref Transforms);
                var owners = chunk.GetNativeArray(ref Owners);
                var definitions = chunk.GetNativeArray(ref Definitions);
                var kinds = chunk.Has(ref Kinds) ? chunk.GetNativeArray(ref Kinds) : default;
                var lives = chunk.Has(ref Lives) ? chunk.GetNativeArray(ref Lives) : default;
                var activities = chunk.Has(ref Activities) ? chunk.GetNativeArray(ref Activities) : default;
                var sites = chunk.Has(ref Sites) ? chunk.GetNativeArray(ref Sites) : default;
                bool selectable = chunk.Has(ref Selectable);
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (lives.IsCreated && !lives[index].IsAlive ||
                        activities.IsCreated && activities[index].Kind == C3UnitActivityKind.Interior) continue;
                    float2 position = transforms[index].Position.xz;
                    uint owner = owners[index].SlotId.Value;
                    if (selectable && kinds.IsCreated && kinds[index].Kind is WorldObjectKind.Unit or WorldObjectKind.Building)
                        Markers.AddNoResize(new Marker(position, owner, kinds[index].Kind == WorldObjectKind.Building));
                    int radius = (int)Catalog.Value.DefinitionAt(definitions[index].BlobArrayIndex).VisionRadius;
                    if (radius > 0 && (!sites.IsCreated || sites[index].Status == C3ConstructionStatus.Complete))
                        Sources.AddNoResize(new SightSource(position, owner, radius));
                }
            }
        }

        // The overlay: each marker's position on a u16 grid over the markers, as
        // one sorted key (row, then column), delta-coded, then a byte of owner
        // and kind. A sample of a big battle compresses to a fraction of float
        // positions.
        private const byte BuildingTag = 0x80;

        [C3SnapshotRow("minimap-grid")]
        private struct GridRow
        {
            public float X;
            public float Z;
            public float Scale;
        }

        [C3SnapshotRow("minimap-marker")]
        private struct MarkerRow
        {
            public uint Key;
            public byte Tag;
        }

        [C3SnapshotRow("minimap-fog")]
        private struct FogRow
        {
            public int Columns;
            public int Rows;
            public float X;
            public float Z;
            public int TeamCount;
            public ulong Revealed;
        }

        [C3SnapshotRow("minimap-team")]
        private struct TeamRow
        {
            public uint Slot;
            public byte Team;
        }

        // One per team and cell, the largest radius there.
        [C3SnapshotRow("minimap-source")]
        private struct SourceRow
        {
            public int Cell;
            public ushort Radius;
            public byte Team;
        }

        // Sorting, reducing coincident sources and compression belong to the worker.
        internal static (byte[] Overlay, byte[] Fog) Encode(Snapshot snapshot)
        {
            int count = snapshot.Markers.Length;
            // The grid spans the markers themselves.
            float2 low = count == 0 ? float2.zero : new float2(float.MaxValue), high = -low;
            foreach (Marker marker in snapshot.Markers)
            {
                low = math.min(low, marker.Position);
                high = math.max(high, marker.Position);
            }
            if (!math.all(math.isfinite(low) & math.isfinite(high))) throw new InvalidDataException("A minimap marker is not finite.");
            float scale = ushort.MaxValue / math.max(1f, math.cmax(high - low));
            var markers = new MarkerRow[count];
            for (int index = 0; index < count; index++)
            {
                Marker marker = snapshot.Markers[index];
                if (marker.Owner >= BuildingTag) throw new InvalidDataException("A minimap marker owner is out of range.");
                int2 grid = math.clamp((int2)math.round((marker.Position - low) * scale), 0, ushort.MaxValue);
                markers[index] = new MarkerRow
                {
                    Key = (uint)grid.y << 16 | (uint)grid.x, Tag = (byte)(marker.Owner | (marker.Building ? BuildingTag : 0u))
                };
            }
            Array.Sort(markers, (left, right) => left.Key.CompareTo(right.Key));
            List<C3SnapshotTable> overlay = new();
            C3SnapshotWriter tables = new("", default, new C3SnapshotStrings(), overlay);
            tables.Row("grid", new GridRow { X = low.x, Z = low.y, Scale = scale });
            tables.Rows("markers", markers, nameof(MarkerRow.Key));

            var teams = snapshot.Teams.ToDictionary(team => team.PlayerSlot, team => team.Team);
            ulong revealed = 0;
            foreach (C3VisionTeam team in snapshot.Teams) if (team.Revealed) revealed |= 1UL << team.Team;
            var largest = new Dictionary<(byte Team, int Cell), ushort>();
            foreach (SightSource source in snapshot.Sources)
            {
                if (!teams.TryGetValue(source.Owner, out byte team) || (revealed & (1UL << team)) != 0) continue;
                int2 cell = math.clamp((int2)math.floor(source.Position - snapshot.Origin), 0,
                    new int2(snapshot.Columns - 1, snapshot.Rows - 1));
                var key = (team, cell.y * snapshot.Columns + cell.x);
                ushort radius = checked((ushort)source.Radius);
                if (!largest.TryGetValue(key, out ushort previous) || radius > previous) largest[key] = radius;
            }
            List<C3SnapshotTable> fog = new();
            tables = new C3SnapshotWriter("", default, new C3SnapshotStrings(), fog);
            tables.Row("fog", new FogRow
            {
                Columns = snapshot.Columns, Rows = snapshot.Rows, X = snapshot.Origin.x, Z = snapshot.Origin.y,
                TeamCount = snapshot.Teams.Max(team => team.Team) + 1, Revealed = revealed
            });
            tables.Rows("teams", Array.ConvertAll(snapshot.Teams, team => new TeamRow { Slot = team.PlayerSlot, Team = team.Team }));
            tables.Rows("sources", largest.OrderBy(pair => pair.Key.Team).ThenBy(pair => pair.Value).ThenBy(pair => pair.Key.Cell)
                .Select(pair => new SourceRow { Cell = pair.Key.Cell, Radius = pair.Value, Team = pair.Key.Team }).ToArray(),
                nameof(SourceRow.Cell));
            return (C3RowTables.Pack(overlay), C3RowTables.Pack(fog));
        }

        internal static Marker[] ReadOverlay(byte[] bytes)
        {
            C3SnapshotReader tables = C3RowTables.Unpack(bytes, _ => MaximumObjects);
            GridRow grid = tables.Rows<GridRow>("grid", 1)[0];
            float2 origin = new(grid.X, grid.Z);
            if (!math.all(math.isfinite(origin)) || !(grid.Scale is > 0 and <= ushort.MaxValue))
                throw new InvalidDataException("Invalid minimap marker grid.");
            return Array.ConvertAll(tables.Rows<MarkerRow>("markers"), row => new Marker(
                origin + new float2(row.Key & ushort.MaxValue, row.Key >> 16) / grid.Scale, row.Tag & ~(uint)BuildingTag,
                (row.Tag & BuildingTag) != 0));
        }

        internal static Fog ReadFog(byte[] bytes)
        {
            C3SnapshotReader tables = C3RowTables.Unpack(bytes, _ => MaximumObjects);
            FogRow row = tables.Rows<FogRow>("fog", 1)[0];
            var fog = new Fog
            {
                Columns = row.Columns, Rows = row.Rows, Origin = new float2(row.X, row.Z), TeamCount = row.TeamCount,
                Revealed = row.Revealed
            };
            if (fog.Columns < 1 || fog.Rows < 1 || ((long)fog.Columns + 1) * fog.Rows > MaximumCells ||
                !math.all(math.isfinite(fog.Origin)) || fog.TeamCount is < 1 or > C3VisionTeam.Maximum)
                throw new InvalidDataException("Invalid minimap fog dimensions.");
            TeamRow[] slots = tables.Rows<TeamRow>("teams");
            if (slots.Length is < 1 or > C3VisionTeam.Maximum) throw new InvalidDataException("Invalid minimap fog slots.");
            foreach (TeamRow slot in slots)
            {
                if (slot.Slot == 0 || slot.Team >= fog.TeamCount || !fog.Teams.TryAdd(slot.Slot, slot.Team))
                    throw new InvalidDataException("Invalid minimap fog team.");
            }
            fog.Sources = Array.ConvertAll(tables.Rows<SourceRow>("sources"), source =>
                source.Radius != 0 && source.Team < fog.TeamCount && source.Cell >= 0 && source.Cell < fog.Columns * fog.Rows
                    ? new Source(source.Cell, source.Radius, source.Team)
                    : throw new InvalidDataException("Invalid minimap sight source."));
            return fog;
        }
    }
}
