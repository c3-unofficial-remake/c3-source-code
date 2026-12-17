// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using C3Replication;

namespace C3Objects
{
    // On-demand updates let MonoBehaviour commands and ECS selection both see
    // current poses, independent of their relative player-loop order.
    [DisableAutoCreation]
    internal partial class C3SelectionSpatialIndexSystem : SystemBase
    {
        private const float CellSize = 16f;
        private const int MaximumCellsPerEntry = 64;
        private static readonly ProfilerMarker RefreshMarker = new("C3.Selection.IndexRefresh");
        private static readonly ProfilerMarker QueryMarker = new("C3.Selection.IndexQuery");
        private Partition stationary = null!;
        private Partition moving = null!;

        protected override void OnCreate()
        {
            stationary = new Partition(new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Selectable, LocalTransform>().WithNone<C3Unit>().Build(this));
            moving = new Partition(new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Selectable, LocalTransform, C3Unit>().Build(this));
        }

        protected override void OnDestroy()
        {
            stationary.Dispose();
            moving.Dispose();
        }

        protected override void OnUpdate()
        {
            using var marker = RefreshMarker.Auto();
            EntityManager.CompleteDependencyBeforeRO<LocalTransform>();
            EntityManager.CompleteDependencyBeforeRO<C3Selectable>();
            EntityManager.CompleteDependencyBeforeRO<C3EntitiesGraphicsBinding>();
            Refresh(stationary);
            Refresh(moving);
            Changes += stationary.Changed.Value + moving.Changed.Value;
        }

        // Counts refreshes that touched an entry: unchanged, every query
        // returns what it returned before.
        internal int Changes { get; private set; }

        internal void Refresh() => Update();

        // refreshed: the caller has just called Refresh.
        internal void CollectSegment(float3 start, float3 end, HashSet<Entity> candidates, bool refreshed = false)
        {
            if (!refreshed) Update();
            using var marker = QueryMarker.Auto();
            candidates.Clear();
            stationary.CollectSegment(start, end, candidates);
            moving.CollectSegment(start, end, candidates);
        }

        internal void CollectRadius(float2 center, float radius, HashSet<Entity> candidates)
        {
            Update();
            using var marker = QueryMarker.Auto();
            candidates.Clear();
            moving.CollectRadius(center, radius, candidates);
        }

        private void Refresh(Partition partition)
        {
            partition.Changed.Value = 0;
            partition.Stale.Value = partition.Stamps.Count != partition.Query.CalculateChunkCount();
            new InspectStructure
            {
                Stamps = partition.Stamps, Stale = partition.Stale,
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Selectables = GetComponentTypeHandle<C3Selectable>(true),
                Bindings = GetComponentTypeHandle<C3EntitiesGraphicsBinding>(true)
            }.Run(partition.Query);
            // Nothing moved, came or went since the last refresh: keep every entry.
            if (!partition.Stale.Value) return;
            partition.Generation.Value++;
            float ringRadius = C3SelectionHighlightRenderer.UnitRingSideOf(World) * 0.5f;
            using var plans = new NativeArray<ChunkPlan>(partition.Query.CalculateChunkCountWithoutFiltering(),
                Allocator.TempJob);
            new RefreshBounds
            {
                Generation = partition.Generation.Value,
                SameRing = ringRadius == partition.RingRadius,
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Selectables = GetComponentTypeHandle<C3Selectable>(true),
                Bindings = GetComponentTypeHandle<C3EntitiesGraphicsBinding>(true),
                Entries = partition.Entries, Stamps = partition.Stamps, FreeSlots = partition.FreeSlots,
                Changed = partition.Changed, Cells = partition.Cells, LargeEntries = partition.LargeEntries,
                Plans = plans
            }.Run(partition.Query);
            partition.RingRadius = ringRadius;
            // Bounds are most of the work and each chunk owns its slots: they
            // are taken in parallel, and the cells change after.
            using var moves = new NativeQueue<Move>(Allocator.TempJob);
            Dependency = new CaptureEntries
            {
                RingRadius = ringRadius,
                Entities = GetEntityTypeHandle(),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Selectables = GetComponentTypeHandle<C3Selectable>(true),
                Bindings = GetComponentTypeHandle<C3EntitiesGraphicsBinding>(true),
                Plans = plans,
                Entries = partition.Entries.AsArray(),
                Moves = moves.AsParallelWriter()
            }.ScheduleParallel(partition.Query, Dependency);
            Dependency.Complete();
            new ApplyMoves
            {
                Moves = moves, Entries = partition.Entries, Cells = partition.Cells, LargeEntries = partition.LargeEntries
            }.Run();
            new ForgetChunks
            {
                Generation = partition.Generation.Value,
                Entries = partition.Entries, Stamps = partition.Stamps, FreeSlots = partition.FreeSlots,
                Changed = partition.Changed, Cells = partition.Cells, LargeEntries = partition.LargeEntries
            }.Run();
        }

        private sealed class Partition : System.IDisposable
        {
            public readonly EntityQuery Query;
            public NativeList<Entry> Entries = new(Allocator.Persistent);
            // By chunk: a chunk keeps its slots while it lives, so chunks that
            // come and go touch only their own entries.
            public NativeHashMap<ArchetypeChunk, ChunkStamp> Stamps = new(0, Allocator.Persistent);
            // Released slot ranges by capacity, for the next chunk of that capacity.
            public NativeParallelMultiHashMap<int, int> FreeSlots = new(0, Allocator.Persistent);
            public NativeReference<uint> Generation = new(Allocator.Persistent);
            public float RingRadius = float.NaN;
            public NativeReference<int> Changed = new(Allocator.Persistent);
            public NativeReference<bool> Stale = new(Allocator.Persistent);
            public NativeParallelMultiHashMap<int2, int> Cells = new(0, Allocator.Persistent);
            public NativeParallelHashSet<int> LargeEntries = new(0, Allocator.Persistent);

            public Partition(EntityQuery query) => Query = query;

            public void CollectSegment(float3 start, float3 end, HashSet<Entity> candidates)
            {
                // Traverse cells along the projected ray, not its entire XZ rectangle.
                int2 cell = Cell(start.xz), last = Cell(end.xz);
                float2 direction = end.xz - start.xz;
                int2 step = (int2)math.sign(direction);
                float2 delta = math.select(new float2(float.PositiveInfinity),
                    CellSize / math.abs(direction), direction != 0);
                float2 edge = (float2)(cell + math.max(step, 0)) * CellSize;
                float2 next = math.select(new float2(float.PositiveInfinity),
                    (edge - start.xz) / direction, direction != 0);
                int remaining = math.csum(math.abs(last - cell)) + 1;
                while (remaining-- > 0)
                {
                    foreach (int index in Cells.GetValuesForKey(cell))
                        AddIfIntersecting(Entries[index], start, end, candidates);
                    if (math.all(cell == last)) break;
                    if (next.x < next.y)
                    {
                        cell.x += step.x;
                        next.x += delta.x;
                    }
                    else
                    {
                        cell.y += step.y;
                        next.y += delta.y;
                    }
                }
                foreach (int index in LargeEntries)
                    AddIfIntersecting(Entries[index], start, end, candidates);
            }

            public void CollectRadius(float2 center, float radius, HashSet<Entity> candidates)
            {
                int2 first = Cell(center - radius), last = Cell(center + radius);
                for (int x = first.x; x <= last.x; x++)
                for (int z = first.y; z <= last.y; z++)
                    foreach (int index in Cells.GetValuesForKey(new int2(x, z)))
                        candidates.Add(Entries[index].Entity);
                foreach (int index in LargeEntries) candidates.Add(Entries[index].Entity);
                // Cell overlap is conservative. The caller filters unit centres and eligibility.
            }

            private static void AddIfIntersecting(Entry entry, float3 start, float3 end,
                HashSet<Entity> candidates)
            {
                float near = 0, far = 1;
                float3 direction = end - start;
                for (int axis = 0; axis < 3; axis++)
                {
                    if (direction[axis] == 0)
                    {
                        if (start[axis] < entry.Minimum[axis] || start[axis] > entry.Maximum[axis]) return;
                        continue;
                    }
                    float first = (entry.Minimum[axis] - start[axis]) / direction[axis];
                    float second = (entry.Maximum[axis] - start[axis]) / direction[axis];
                    near = math.max(near, math.min(first, second));
                    far = math.min(far, math.max(first, second));
                    if (near > far) return;
                }
                candidates.Add(entry.Entity);
            }

            public void Dispose()
            {
                Entries.Dispose();
                Stamps.Dispose();
                FreeSlots.Dispose();
                Generation.Dispose();
                Changed.Dispose();
                Stale.Dispose();
                Cells.Dispose();
                LargeEntries.Dispose();
            }
        }

        private static int2 Cell(float2 position) => (int2)math.floor(position / CellSize);

        private struct Entry
        {
            public Entity Entity;
            public float3 Minimum, Maximum;
            public bool Enabled;
            // The pose the bounds were taken at.
            public LocalTransform Pose;
            public int2 FirstCell => Cell(Minimum.xz);
            public int2 LastCell => Cell(Maximum.xz);
            public bool IsLarge
            {
                get
                {
                    int2 size = LastCell - FirstCell + 1;
                    return size.x > MaximumCellsPerEntry || size.y > MaximumCellsPerEntry ||
                        size.x * size.y > MaximumCellsPerEntry;
                }
            }
        }

        // A chunk owns Capacity entry slots from Offset, so an entity added to
        // or removed from it moves no other chunk's entries. Seen is the last
        // refresh that found the chunk in the query.
        private struct ChunkStamp
        {
            public int Offset, Count, Capacity;
            public uint Order, Transform, Selectable, Binding, Seen;
        }

        [BurstCompile]
        private struct InspectStructure : IJobChunk
        {
            [ReadOnly] public NativeHashMap<ArchetypeChunk, ChunkStamp> Stamps;
            public NativeReference<bool> Stale;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3Selectable> Selectables;
            [ReadOnly] public ComponentTypeHandle<C3EntitiesGraphicsBinding> Bindings;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (Stale.Value) return;
                Stale.Value = !Stamps.TryGetValue(chunk, out ChunkStamp stamp) || stamp.Capacity != chunk.Capacity ||
                    stamp.Order != chunk.GetOrderVersion() ||
                    stamp.Transform != chunk.GetChangeVersion(ref Transforms) ||
                    stamp.Selectable != chunk.GetChangeVersion(ref Selectables) ||
                    stamp.Binding != chunk.GetChangeVersion(ref Bindings);
            }
        }

        [BurstCompile]
        private struct RefreshBounds : IJobChunk
        {
            public uint Generation;
            // The ring radius is the one the entries were taken with.
            public bool SameRing;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3Selectable> Selectables;
            [ReadOnly] public ComponentTypeHandle<C3EntitiesGraphicsBinding> Bindings;
            public NativeList<Entry> Entries;
            public NativeHashMap<ArchetypeChunk, ChunkStamp> Stamps;
            public NativeParallelMultiHashMap<int, int> FreeSlots;
            public NativeReference<int> Changed;
            public NativeParallelMultiHashMap<int2, int> Cells;
            public NativeParallelHashSet<int> LargeEntries;
            public NativeArray<ChunkPlan> Plans;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                Plans[unfilteredChunkIndex] = new ChunkPlan { Skip = true };
                ChunkStamp stamp = new()
                {
                    Count = chunk.Count, Capacity = chunk.Capacity, Order = chunk.GetOrderVersion(),
                    Transform = chunk.GetChangeVersion(ref Transforms),
                    Selectable = chunk.GetChangeVersion(ref Selectables),
                    Binding = chunk.GetChangeVersion(ref Bindings),
                    Seen = Generation
                };
                int previousCount = 0;
                bool posesOnly = false;
                if (Stamps.TryGetValue(chunk, out ChunkStamp previous) && previous.Capacity == chunk.Capacity)
                {
                    stamp.Offset = previous.Offset;
                    Stamps[chunk] = stamp;
                    if (stamp.Order == previous.Order && stamp.Transform == previous.Transform &&
                        stamp.Selectable == previous.Selectable && stamp.Binding == previous.Binding) return;
                    previousCount = previous.Count;
                    // The client writes every unit's transform each frame,
                    // moved or not: with nothing else changed, an entity whose
                    // pose is the same keeps its bounds.
                    posesOnly = SameRing && stamp.Order == previous.Order && stamp.Selectable == previous.Selectable &&
                        stamp.Binding == previous.Binding;
                }
                else
                {
                    // A chunk new to the query, or a freed chunk reused at
                    // another capacity: its old slots go back, it takes its own.
                    if (Stamps.ContainsKey(chunk))
                    {
                        Release(previous, Entries, FreeSlots, Cells, LargeEntries);
                    }
                    if (FreeSlots.TryGetFirstValue(chunk.Capacity, out int offset, out var iterator))
                    {
                        FreeSlots.Remove(iterator);
                    }
                    else
                    {
                        offset = Entries.Length;
                        Entries.Resize(Entries.Length + chunk.Capacity, NativeArrayOptions.UninitializedMemory);
                    }
                    stamp.Offset = offset;
                    Stamps[chunk] = stamp;
                }
                Changed.Value++;
                Plans[unfilteredChunkIndex] = new ChunkPlan
                {
                    Offset = stamp.Offset, PreviousCount = previousCount, PosesOnly = posesOnly
                };
                // Slots past the count keep their old entries, reachable from no cell.
                for (int i = chunk.Count; i < previousCount; i++)
                    RemoveMembership(Entries[stamp.Offset + i], stamp.Offset + i, Cells, LargeEntries);
            }

            internal static bool Same(LocalTransform a, LocalTransform b) =>
                math.all(a.Position == b.Position) && math.all(a.Rotation.value == b.Rotation.value) && a.Scale == b.Scale;

            internal static Entry Capture(Entity entity, C3Selectable selectable, LocalTransform transform,
                float ringRadius)
            {
                if (selectable.CollisionDetectionEnabled == 0) return new Entry { Entity = entity, Pose = transform };
                var box = C3SelectionRayBox.Create(selectable, transform);
                float3 minimum = box.Corner(0), maximum = minimum;
                for (int corner = 1; corner < 8; corner++)
                {
                    minimum = math.min(minimum, box.Corner(corner));
                    maximum = math.max(maximum, box.Corner(corner));
                }
                // Selection clicks test the drawn triangles and a unit's foot
                // ring; a sphere around the drawn bounds covers them in any pose.
                C3SelectionRayBox.DrawnBounds(selectable, out float3 drawnCenter, out float3 drawnExtents);
                float reach = math.max((math.length(drawnCenter) + math.length(drawnExtents)) * transform.Scale,
                    selectable.Group == C3SelectionGroup.Building ? 0f : ringRadius);
                minimum = math.min(minimum, transform.Position - reach);
                maximum = math.max(maximum, transform.Position + reach);
                // The precise triangle test tolerates edge/endpoint roundoff.
                float3 padding = math.max(new float3(0.001f),
                    math.max(math.abs(minimum), math.abs(maximum)) * 0.00001f);
                return new Entry { Entity = entity, Pose = transform, Minimum = minimum - padding,
                    Maximum = maximum + padding, Enabled = true };
            }

            internal static void AddMembership(Entry entry, int index, NativeParallelMultiHashMap<int2, int> Cells,
                NativeParallelHashSet<int> LargeEntries)
            {
                if (!entry.Enabled) return;
                if (entry.IsLarge)
                {
                    LargeEntries.Add(index);
                    return;
                }
                int2 first = entry.FirstCell, last = entry.LastCell;
                for (int x = first.x; x <= last.x; x++)
                for (int z = first.y; z <= last.y; z++)
                    Cells.Add(new int2(x, z), index);
            }

            internal static void RemoveMembership(Entry entry, int index, NativeParallelMultiHashMap<int2, int> Cells,
                NativeParallelHashSet<int> LargeEntries)
            {
                if (!entry.Enabled) return;
                if (entry.IsLarge)
                {
                    LargeEntries.Remove(index);
                    return;
                }
                int2 first = entry.FirstCell, last = entry.LastCell;
                for (int x = first.x; x <= last.x; x++)
                for (int z = first.y; z <= last.y; z++)
                {
                    if (!Cells.TryGetFirstValue(new int2(x, z), out int value, out var iterator)) continue;
                    do
                    {
                        if (value != index) continue;
                        Cells.Remove(iterator);
                        break;
                    } while (Cells.TryGetNextValue(out value, ref iterator));
                }
            }

            // A chunk's entries leave every cell and its slots go back.
            internal static void Release(ChunkStamp stamp, NativeList<Entry> Entries,
                NativeParallelMultiHashMap<int, int> FreeSlots, NativeParallelMultiHashMap<int2, int> Cells,
                NativeParallelHashSet<int> LargeEntries)
            {
                for (int i = 0; i < stamp.Count; i++)
                    RemoveMembership(Entries[stamp.Offset + i], stamp.Offset + i, Cells, LargeEntries);
                FreeSlots.Add(stamp.Capacity, stamp.Offset);
            }
        }

        // What CaptureEntries does with a chunk.
        private struct ChunkPlan
        {
            public int Offset, PreviousCount;
            public bool Skip, PosesOnly;
        }

        // An entry whose cells changed: its previous entry, when it had one.
        private struct Move
        {
            public int Index;
            public bool HasPrevious;
            public Entry Previous;
        }

        [BurstCompile]
        private struct CaptureEntries : IJobChunk
        {
            public float RingRadius;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3Selectable> Selectables;
            [ReadOnly] public ComponentTypeHandle<C3EntitiesGraphicsBinding> Bindings;
            [ReadOnly] public NativeArray<ChunkPlan> Plans;
            // Each chunk writes only its own slots.
            [NativeDisableParallelForRestriction] public NativeArray<Entry> Entries;
            public NativeQueue<Move>.ParallelWriter Moves;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                ChunkPlan plan = Plans[unfilteredChunkIndex];
                if (plan.Skip) return;
                var entities = chunk.GetNativeArray(Entities);
                var transforms = chunk.GetNativeArray(ref Transforms);
                var selectables = chunk.GetNativeArray(ref Selectables);
                var bindings = chunk.GetNativeArray(ref Bindings);
                for (int i = 0; i < chunk.Count; i++)
                {
                    LocalTransform transform = transforms[i];
                    if (bindings.IsCreated) transform = bindings[i].GroundedTransform(transform);
                    int index = plan.Offset + i;
                    if (plan.PosesOnly && i < plan.PreviousCount && RefreshBounds.Same(Entries[index].Pose, transform))
                        continue;
                    Entry entry = RefreshBounds.Capture(entities[i], selectables[i], transform, RingRadius);
                    if (i >= plan.PreviousCount)
                    {
                        Entries[index] = entry;
                        Moves.Enqueue(new Move { Index = index });
                        continue;
                    }
                    Entry previous = Entries[index];
                    Entries[index] = entry;
                    if (previous.Enabled == entry.Enabled && math.all(previous.FirstCell == entry.FirstCell) &&
                        math.all(previous.LastCell == entry.LastCell)) continue;
                    Moves.Enqueue(new Move { Index = index, HasPrevious = true, Previous = previous });
                }
            }
        }

        [BurstCompile]
        private struct ApplyMoves : IJob
        {
            public NativeQueue<Move> Moves;
            [ReadOnly] public NativeList<Entry> Entries;
            public NativeParallelMultiHashMap<int2, int> Cells;
            public NativeParallelHashSet<int> LargeEntries;

            public void Execute()
            {
                while (Moves.TryDequeue(out Move move))
                {
                    if (move.HasPrevious)
                        RefreshBounds.RemoveMembership(move.Previous, move.Index, Cells, LargeEntries);
                    RefreshBounds.AddMembership(Entries[move.Index], move.Index, Cells, LargeEntries);
                }
            }
        }

        // Chunks the refresh no longer found in the query: destroyed, or
        // their entities moved out.
        [BurstCompile]
        private struct ForgetChunks : IJob
        {
            public uint Generation;
            public NativeList<Entry> Entries;
            public NativeHashMap<ArchetypeChunk, ChunkStamp> Stamps;
            public NativeParallelMultiHashMap<int, int> FreeSlots;
            public NativeReference<int> Changed;
            public NativeParallelMultiHashMap<int2, int> Cells;
            public NativeParallelHashSet<int> LargeEntries;

            public void Execute()
            {
                var gone = new NativeList<ArchetypeChunk>(Allocator.Temp);
                foreach (var pair in Stamps)
                {
                    if (pair.Value.Seen == Generation) continue;
                    gone.Add(pair.Key);
                    RefreshBounds.Release(pair.Value, Entries, FreeSlots, Cells, LargeEntries);
                }
                foreach (ArchetypeChunk chunk in gone) Stamps.Remove(chunk);
                Changed.Value += gone.Length;
            }
        }
    }
}
