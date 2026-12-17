// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CollectRequests<C3Gameplay.C3OrderRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CollectRequests<C3Gameplay.C3NavigationRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CollectRequests<C3Gameplay.C3ActivityRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CollectRequests<C3Gameplay.C3PoseFacingRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CollectRequestsParallel<C3Gameplay.C3LifeRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CollectRequests<C3Gameplay.C3CombatStateRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CountRequests<C3Gameplay.C3OrderRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CountRequests<C3Gameplay.C3NavigationRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CountRequests<C3Gameplay.C3ActivityRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CountRequests<C3Gameplay.C3PoseFacingRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.CountRequests<C3Gameplay.C3CombatStateRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.ScatterRequests<C3Gameplay.C3OrderRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.ScatterRequests<C3Gameplay.C3NavigationRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.ScatterRequests<C3Gameplay.C3ActivityRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.ScatterRequests<C3Gameplay.C3PoseFacingRequest>))]
[assembly: RegisterGenericJobType(typeof(C3Gameplay.C3UnitWorkQuery.ScatterRequests<C3Gameplay.C3CombatStateRequest>))]

namespace C3Gameplay
{
    internal static class C3UnitWorkQuery
    {
        private const int ParallelChunkThreshold = 64;

        // Collects units with work in query order. Small queries scan directly;
        // large ones count per chunk in parallel, prefix-sum offsets, and
        // scatter matched chunks directly into query order without sorting.
        internal static NativeList<Entity> Requests<T>(EntityManager manager, EntityQuery query)
            where T : unmanaged, IBufferElementData
        {
            query.CompleteDependency();
            int chunkCount = query.CalculateChunkCountWithoutFiltering();
            if (chunkCount == 0) return new NativeList<Entity>(0, Allocator.TempJob);
            if (chunkCount < ParallelChunkThreshold ||
                C3SimulationDeterminism.ForceSequential(manager))
            {
                int entityCount = query.CalculateEntityCount();
                var result = new NativeList<Entity>(entityCount, Allocator.TempJob);
                if (entityCount == 0) return result;
                new CollectRequests<T>
                {
                    Entities = manager.GetEntityTypeHandle(),
                    Requests = manager.GetBufferTypeHandle<T>(true),
                    Result = result
                }.Run(query);
                return result;
            }

            using var counts = new NativeArray<int>(chunkCount, Allocator.TempJob);
            using var offsets = new NativeArray<int>(chunkCount, Allocator.TempJob);
            using var total = new NativeReference<int>(0, Allocator.TempJob);
            var requestsHandle = manager.GetBufferTypeHandle<T>(true);
            JobHandle handle = new CountRequests<T>
            {
                Requests = requestsHandle,
                Counts = counts
            }.ScheduleParallel(query, default);
            handle = new PrefixSumChunks
            {
                Counts = counts,
                Offsets = offsets,
                Total = total
            }.Schedule(handle);
            handle.Complete();

            int matched = total.Value;
            var output = new NativeList<Entity>(matched, Allocator.TempJob);
            if (matched == 0) return output;
            output.ResizeUninitialized(matched);
            new ScatterRequests<T>
            {
                Entities = manager.GetEntityTypeHandle(),
                Requests = requestsHandle,
                Counts = counts,
                Offsets = offsets,
                Result = output.AsArray()
            }.ScheduleParallel(query, default).Complete();
            return output;
        }

        // The same scan on worker threads, for a query over every unit;
        // the result is in no particular order.
        internal static NativeList<Entity> RequestsParallel<T>(EntityManager manager, EntityQuery query)
            where T : unmanaged, IBufferElementData
        {
            query.CompleteDependency();
            var result = new NativeList<Entity>(query.CalculateEntityCount(), Allocator.TempJob);
            new CollectRequestsParallel<T>
            {
                Entities = manager.GetEntityTypeHandle(),
                Requests = manager.GetBufferTypeHandle<T>(true),
                Result = result.AsParallelWriter()
            }.ScheduleParallel(query, default).Complete();
            return result;
        }

        internal static NativeList<Entity> Orders(
            EntityManager manager, EntityQuery query, C3UnitOrderKind kind, ulong targetEntityId = 0)
        {
            query.CompleteDependency();
            int chunkCount = query.CalculateChunkCountWithoutFiltering();
            if (chunkCount == 0) return new NativeList<Entity>(0, Allocator.TempJob);
            if (chunkCount < ParallelChunkThreshold ||
                C3SimulationDeterminism.ForceSequential(manager))
            {
                int entityCount = query.CalculateEntityCount();
                var result = new NativeList<Entity>(entityCount, Allocator.TempJob);
                if (entityCount == 0) return result;
                new CollectOrders
                {
                    Entities = manager.GetEntityTypeHandle(),
                    Orders = manager.GetBufferTypeHandle<C3UnitOrder>(true),
                    Kind = kind,
                    TargetEntityId = targetEntityId,
                    Result = result
                }.Run(query);
                return result;
            }

            using var counts = new NativeArray<int>(chunkCount, Allocator.TempJob);
            using var offsets = new NativeArray<int>(chunkCount, Allocator.TempJob);
            using var total = new NativeReference<int>(0, Allocator.TempJob);
            var ordersHandle = manager.GetBufferTypeHandle<C3UnitOrder>(true);
            JobHandle handle = new CountOrders
            {
                Orders = ordersHandle,
                Kind = kind,
                TargetEntityId = targetEntityId,
                Counts = counts
            }.ScheduleParallel(query, default);
            handle = new PrefixSumChunks
            {
                Counts = counts,
                Offsets = offsets,
                Total = total
            }.Schedule(handle);
            handle.Complete();

            int matched = total.Value;
            var output = new NativeList<Entity>(matched, Allocator.TempJob);
            if (matched == 0) return output;
            output.ResizeUninitialized(matched);
            new ScatterOrders
            {
                Entities = manager.GetEntityTypeHandle(),
                Orders = ordersHandle,
                Kind = kind,
                TargetEntityId = targetEntityId,
                Counts = counts,
                Offsets = offsets,
                Result = output.AsArray()
            }.ScheduleParallel(query, default).Complete();
            return output;
        }

        // A component order version changes with any structural change to any
        // chunk holding that type, e.g. every projectile spawn. The query's own
        // chunk order versions and counts change only when its membership may
        // have changed.
        internal static ulong MembershipSignature(EntityQuery query)
        {
            int chunkCount = query.CalculateChunkCountWithoutFiltering();
            if (chunkCount == 0) return 0UL;
            using var signature = new NativeReference<ulong>((ulong)chunkCount, Allocator.TempJob);
            new ComputeMembershipSignature { Signature = signature }.Run(query);
            return signature.Value;
        }

        [BurstCompile]
        private struct ComputeMembershipSignature : IJobChunk
        {
            public NativeReference<ulong> Signature;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                Signature.Value = Signature.Value * 1099511628211UL ^
                    ((ulong)chunk.GetOrderVersion() << 32 | (uint)chunk.Count);
            }
        }

        [BurstCompile]
        private struct PrefixSumChunks : IJob
        {
            [ReadOnly] public NativeArray<int> Counts;
            public NativeArray<int> Offsets;
            public NativeReference<int> Total;

            public void Execute()
            {
                int sum = 0;
                for (int index = 0; index < Counts.Length; index++)
                {
                    Offsets[index] = sum;
                    sum += Counts[index];
                }
                Total.Value = sum;
            }
        }

        [BurstCompile]
        internal struct CollectRequests<T> : IJobChunk where T : unmanaged, IBufferElementData
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public BufferTypeHandle<T> Requests;
            public NativeList<Entity> Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var requests = chunk.GetBufferAccessorRO(ref Requests);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                    if (requests[index].Length != 0) Result.AddNoResize(entities[index]);
            }
        }

        [BurstCompile]
        internal struct CountRequests<T> : IJobChunk where T : unmanaged, IBufferElementData
        {
            [ReadOnly] public BufferTypeHandle<T> Requests;
            [NativeDisableParallelForRestriction] public NativeArray<int> Counts;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var requests = chunk.GetBufferAccessorRO(ref Requests);
                int count = 0;
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                    if (requests[index].Length != 0) count++;
                Counts[unfilteredChunkIndex] = count;
            }
        }

        [BurstCompile]
        internal struct ScatterRequests<T> : IJobChunk where T : unmanaged, IBufferElementData
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public BufferTypeHandle<T> Requests;
            [ReadOnly] public NativeArray<int> Counts;
            [ReadOnly] public NativeArray<int> Offsets;
            [NativeDisableParallelForRestriction] public NativeArray<Entity> Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (Counts[unfilteredChunkIndex] == 0) return;
                var entities = chunk.GetNativeArray(Entities);
                var requests = chunk.GetBufferAccessorRO(ref Requests);
                int write = Offsets[unfilteredChunkIndex];
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                    if (requests[index].Length != 0) Result[write++] = entities[index];
            }
        }

        [BurstCompile]
        internal struct CollectRequestsParallel<T> : IJobChunk where T : unmanaged, IBufferElementData
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public BufferTypeHandle<T> Requests;
            public NativeList<Entity>.ParallelWriter Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var requests = chunk.GetBufferAccessorRO(ref Requests);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                    if (requests[index].Length != 0) Result.AddNoResize(entities[index]);
            }
        }

        [BurstCompile]
        private struct CollectOrders : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public BufferTypeHandle<C3UnitOrder> Orders;
            public C3UnitOrderKind Kind;
            public ulong TargetEntityId;
            public NativeList<Entity> Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var orders = chunk.GetBufferAccessorRO(ref Orders);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                    if (orders[index].Length != 0 && orders[index][0].Kind == Kind &&
                        (TargetEntityId == 0 || orders[index][0].TargetEntityId == TargetEntityId))
                        Result.AddNoResize(entities[index]);
            }
        }

        [BurstCompile]
        private struct CountOrders : IJobChunk
        {
            [ReadOnly] public BufferTypeHandle<C3UnitOrder> Orders;
            public C3UnitOrderKind Kind;
            public ulong TargetEntityId;
            [NativeDisableParallelForRestriction] public NativeArray<int> Counts;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var orders = chunk.GetBufferAccessorRO(ref Orders);
                int count = 0;
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                    if (orders[index].Length != 0 && orders[index][0].Kind == Kind &&
                        (TargetEntityId == 0 || orders[index][0].TargetEntityId == TargetEntityId))
                        count++;
                Counts[unfilteredChunkIndex] = count;
            }
        }

        [BurstCompile]
        private struct ScatterOrders : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public BufferTypeHandle<C3UnitOrder> Orders;
            public C3UnitOrderKind Kind;
            public ulong TargetEntityId;
            [ReadOnly] public NativeArray<int> Counts;
            [ReadOnly] public NativeArray<int> Offsets;
            [NativeDisableParallelForRestriction] public NativeArray<Entity> Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (Counts[unfilteredChunkIndex] == 0) return;
                var entities = chunk.GetNativeArray(Entities);
                var orders = chunk.GetBufferAccessorRO(ref Orders);
                int write = Offsets[unfilteredChunkIndex];
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                    if (orders[index].Length != 0 && orders[index][0].Kind == Kind &&
                        (TargetEntityId == 0 || orders[index][0].TargetEntityId == TargetEntityId))
                        Result[write++] = entities[index];
            }
        }
    }
}
