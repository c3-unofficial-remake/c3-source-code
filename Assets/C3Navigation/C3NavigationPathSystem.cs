// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Navigation
{
    internal struct C3NavigationPathBatchMetrics : IComponentData
    {
        public ulong Tick;
        public int RequestCount;
        public long ResolveNanoseconds;
        public long FinalizeNanoseconds;
        public long CommitNanoseconds;
        public int TopologyGroupCount;
        public int TopologySpineBuildCount;
        public ulong BypassRevision;
        public int MaxBypassIndex;
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3NavigationObstacleSystem))]
    public partial class C3NavigationPathSystem : SystemBase
    {
        private static readonly ProfilerMarker UpdateMarker =
            new("C3.Navigation.Path.Batch");
        private static readonly ProfilerCounterValue<int> RequestCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Navigation Path Requests",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> SuccessfulPathCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Navigation Successful Paths",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> WaypointCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Navigation Path Waypoints",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> TopologyGroupCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Navigation Topology Destination Groups",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> FailedPathCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Navigation Failed Paths",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> StartZoneCenterFallbackCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Navigation Start Zone Center Fallbacks",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> TopologySpineBuildCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Navigation Topology Spines Built",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);

        private static readonly ProfilerMarker InvalidationMarker = new("C3.Navigation.Path.Invalidate");
        // A tick splits only for a large order: each slice beyond the first
        // keeps a workspace of its own, a bypass map for every cell among it.
        private const int MinimumRequestsPerSlice = 256;
        private const int MaximumSlices = 4;
        private EntityQuery requests;
        private EntityQuery activePaths;
        private ulong checkedObstacleRevision;
        private C3NavigationStaticPathWorkspace workspace;
#if ENABLE_PROFILER
        private Entity metricsEntity;
        private C3NavigationPathBatchMetrics currentMetrics;
#endif
        private BlobAssetReference<C3NavigationMapBlob> preparedNavigationMap;
        private ulong preparedNavigationRevision;
        private ulong preparedTopologyRevision;
        private bool navigationPrepared;
        private NativeList<C3NavigationPathBatchRequest> contiguousRequests;
        private NativeList<C3NavigationPathBatchRequest>
            contiguousRequestScratch;
        // The first holds the system's workspace; the rest are made when a
        // tick's requests first split into that many slices.
        private readonly List<PathWorker> workers = new();
        private NativeArray<int> contiguousTargetZoneCounts;
        private NativeArray<int> contiguousTargetZoneOffsets;
        private ComponentLookup<C3NavigationPathRequest>
            contiguousPathRequests;
        private ComponentLookup<C3NavigationPathQueryResult>
            contiguousPathResults;
        private BufferLookup<C3NavigationWaypoint>
            contiguousWaypointBuffers;
        private ComponentLookup<C3NavigationWaypointCursor>
            contiguousCursors;
        private EntityTypeHandle contiguousEntityType;
        private ComponentTypeHandle<LocalTransform>
            contiguousTransformType;
        private ComponentTypeHandle<C3NavigationPathRequest>
            contiguousPathRequestType;
        private ComponentTypeHandle<C3UnitNavigationTraversal>
            contiguousTraversalType;
        private bool contiguousPipelineWarm;

        protected override void OnCreate()
        {
            activePaths = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<LocalTransform, C3Gameplay.C3NavigationGoal, C3NavigationPathQueryResult>()
                .WithAll<C3NavigationWaypoint, C3NavigationWaypointCursor, C3UnitNavigationTraversal>()
                .WithAllRW<C3Gameplay.C3NavigationRequest>()
                .Build(this);
            contiguousRequests =
                new NativeList<C3NavigationPathBatchRequest>(
                    4096,
                    Allocator.Persistent);
            contiguousRequestScratch =
                new NativeList<C3NavigationPathBatchRequest>(
                    4096,
                    Allocator.Persistent);
            contiguousPathRequests =
                GetComponentLookup<C3NavigationPathRequest>(false);
            contiguousPathResults =
                GetComponentLookup<C3NavigationPathQueryResult>(false);
            contiguousWaypointBuffers =
                GetBufferLookup<C3NavigationWaypoint>(false);
            contiguousCursors =
                GetComponentLookup<C3NavigationWaypointCursor>(false);
            contiguousEntityType = GetEntityTypeHandle();
            contiguousTransformType =
                GetComponentTypeHandle<LocalTransform>(true);
            contiguousPathRequestType =
                GetComponentTypeHandle<C3NavigationPathRequest>(true);
            contiguousTraversalType =
                GetComponentTypeHandle<C3UnitNavigationTraversal>(true);
            requests = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<LocalTransform, C3Gameplay.C3NavigationGoal>()
                .WithAllRW<C3NavigationPathRequest, C3NavigationWaypoint>()
                .WithPresentRW<C3NavigationPathQueryResult>()
                .Build(this);
            RequireForUpdate<C3NavigationMap>();
            RequireForUpdate<C3NavigationTopologyRuntime>();
#if ENABLE_PROFILER
            metricsEntity = EntityManager.CreateEntity(
                typeof(C3NavigationPathBatchMetrics));
            EntityManager.SetName(metricsEntity, "C3 Navigation Path Batch Metrics");
#endif
        }

        protected override void OnStartRunning()
        {
            C3NavigationMap navigationMap =
                SystemAPI.GetSingleton<C3NavigationMap>();
            ref C3NavigationMapBlob map = ref navigationMap.Blob.Value;
            C3NavigationTopologySnapshot topology = GetTopologySnapshot();
            EnsureWorkspace(ref map, topology);
        }

        protected override void OnDestroy()
        {
            DisposeWorkers();
            contiguousRequests.Dispose();
            contiguousRequestScratch.Dispose();
        }

        private void DisposeWorkers()
        {
            foreach (PathWorker worker in workers) worker.Dispose();
            workers.Clear();
            workspace = default;
            if (contiguousTargetZoneCounts.IsCreated)
            {
                contiguousTargetZoneCounts.Dispose();
                contiguousTargetZoneOffsets.Dispose();
            }
        }

        protected override void OnUpdate()
        {
            C3NavigationMap navigationMap =
                SystemAPI.GetSingleton<C3NavigationMap>();
            ref C3NavigationMapBlob map = ref navigationMap.Blob.Value;
            C3NavigationTopologySnapshot topology = GetTopologySnapshot();
            C3NavigationObstacleSnapshot obstacleSnapshot = World
                .GetExistingSystemManaged<C3NavigationObstacleSystem>()
                .Snapshot;
            C3NavigationDynamicTags dynamicTags = obstacleSnapshot.DynamicTags;
            if (checkedObstacleRevision != obstacleSnapshot.Revision)
            {
                using var invalidateScope = InvalidationMarker.Auto();
                new InvalidateBlockedPaths
                {
                    Map = navigationMap.Blob,
                    DynamicTags = dynamicTags,
                    ChangedFootprints = World.GetExistingSystemManaged<C3NavigationObstacleSystem>().ChangedFootprints
                }.ScheduleParallel(activePaths, Dependency).Complete();
                checkedObstacleRevision = obstacleSnapshot.Revision;
            }
            EnsureWorkspace(ref map, topology);
            if (!navigationPrepared ||
                !preparedNavigationMap.Equals(navigationMap.Blob) ||
                preparedNavigationRevision != obstacleSnapshot.Revision ||
                preparedTopologyRevision != topology.Revision)
            {
                PrepareStaticNavigation(
                    navigationMap.Blob,
                    topology,
                    dynamicTags);
                preparedNavigationMap = navigationMap.Blob;
                preparedNavigationRevision = obstacleSnapshot.Revision;
                preparedTopologyRevision = topology.Revision;
                navigationPrepared = true;
            }

            if (requests.IsEmpty)
            {
                if (!contiguousPipelineWarm)
                {
                    RunContiguousBatch(
                        navigationMap.Blob,
                        topology,
                        dynamicTags);
                    contiguousPipelineWarm = true;
                }
                return;
            }

            using var updateScope = UpdateMarker.Auto();
#if ENABLE_PROFILER
            currentMetrics = new C3NavigationPathBatchMetrics
            {
                Tick = SystemAPI.GetSingleton<C3World.C3SimulationClock>().Tick
            };
#endif
            RunContiguousBatch(
                navigationMap.Blob,
                topology,
                dynamicTags);

        }

        [BurstCompile]
        private partial struct InvalidateBlockedPaths : IJobEntity
        {
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly] public C3NavigationDynamicTags DynamicTags;

            [ReadOnly] public NativeArray<float4> ChangedFootprints;

            private void Execute(in LocalTransform transform,
                in C3NavigationPathQueryResult path,
                in C3Gameplay.C3NavigationGoal goal,
                in C3NavigationWaypointCursor cursor,
                in C3UnitNavigationTraversal traversal,
                in DynamicBuffer<C3NavigationWaypoint> waypoints,
                DynamicBuffer<C3Gameplay.C3NavigationRequest> requests)
            {
                // Mine and production corridors have authored direct waypoints.
                if (goal.WaypointPolicy == C3Gameplay.C3NavigationWaypointPolicy.PreserveAll)
                    return;
                float2 previous = transform.Position.xz;
                float2 minimum = math.min(path.Minimum, previous);
                float2 maximum = math.max(path.Maximum, previous);
                bool intersects = false;
                foreach (float4 footprint in ChangedFootprints)
                {
                    if (math.all(maximum >= footprint.xy) && math.all(minimum <= footprint.zw))
                    {
                        intersects = true;
                        break;
                    }
                }
                if (!intersects) return;
                C3NavigationTraversalProfile profile = C3NavigationTraversalProfileResolver.Resolve(traversal.Kind);
                for (int index = cursor.Index; index < waypoints.Length; index++)
                {
                    float2 next = waypoints[index].Position;
                    if (!C3NavigationLineTrace.HasClearLine(ref Map.Value, DynamicTags, previous, next, profile))
                    {
                        requests.Add(new C3Gameplay.C3NavigationRequest
                        {
                            Kind = C3Gameplay.C3NavigationRequestKind.Repath,
                            Goal = goal
                        });
                        return;
                    }
                    previous = next;
                }
            }
        }

        private void RunContiguousBatch(
            BlobAssetReference<C3NavigationMapBlob> mapReference,
            in C3NavigationTopologySnapshot topology,
            C3NavigationDynamicTags dynamicTags)
        {
#if ENABLE_PROFILER
            long setupStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            contiguousRequests.Clear();
            contiguousEntityType.Update(this);
            contiguousTransformType.Update(this);
            contiguousPathRequestType.Update(this);
            contiguousTraversalType.Update(this);
            C3NavigationResolveContiguousRequestsJob resolveJob = new()
            {
                Map = mapReference,
                Topology = topology,
                DynamicTags = dynamicTags,
                EntityType = contiguousEntityType,
                TransformType = contiguousTransformType,
                PathRequestType = contiguousPathRequestType,
                TraversalType = contiguousTraversalType,
                Requests = contiguousRequests
            };
            resolveJob.RunByRef(requests);
            contiguousPathRequests.Update(this);
            contiguousPathResults.Update(this);
            contiguousWaypointBuffers.Update(this);
            contiguousCursors.Update(this);
            new SortRequestsByTargetZoneJob
            {
                Requests = contiguousRequests,
                Sorted = contiguousRequestScratch,
                TargetZoneCounts = contiguousTargetZoneCounts,
                TargetZoneOffsets = contiguousTargetZoneOffsets
            }.Run();

            // Slices of the sorted requests run at once on the job workers and
            // this thread, each in a workspace of its own. A
            // destination zone cut by a slice boundary has its wave built in
            // both slices; the wave gives a source the same zone route
            // whatever other sources it serves.
            int requestCount = contiguousRequestScratch.Length;
            int sliceCount = math.clamp(requestCount / MinimumRequestsPerSlice, 1,
                math.min(MaximumSlices, JobsUtility.JobWorkerCount + 1));
            while (workers.Count < sliceCount)
                workers.Add(new PathWorker(new C3NavigationStaticPathWorkspace(workspace.Capacity,
                    workspace.CellCapacity, Allocator.Persistent), workspace.Capacity));
            NativeArray<JobHandle> slices = new(sliceCount, Allocator.Temp);
            for (int slice = 0; slice < sliceCount; slice++)
            {
                PathWorker worker = workers[slice];
                worker.Clear();
                slices[slice] = new C3NavigationContiguousBatchJob
                {
                    Map = mapReference,
                    Topology = topology,
                    DynamicTags = dynamicTags,
                    PathRequests = contiguousPathRequests,
                    PathResults = contiguousPathResults,
                    WaypointBuffers = contiguousWaypointBuffers,
                    Cursors = contiguousCursors,
                    Requests = contiguousRequestScratch.AsArray(),
                    First = requestCount * slice / sliceCount,
                    Last = requestCount * (slice + 1) / sliceCount,
                    Workspace = worker.Workspace,
                    TopologySpines = worker.TopologySpines,
                    SpineScratch = worker.SpineScratch,
                    SourceZones = worker.SourceZones,
                    Waypoints = worker.Waypoints,
                    SpineStarts = worker.SpineStarts,
                    SpineLengths = worker.SpineLengths,
                    SpineStatuses = worker.SpineStatuses,
                    Summary = worker.Summary
                }.Schedule(Dependency);
            }
#if ENABLE_PROFILER
            long jobStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            currentMetrics.ResolveNanoseconds =
                ElapsedNanoseconds(setupStarted);
#endif
            JobHandle.CombineDependencies(slices).Complete();
            slices.Dispose();
#if ENABLE_PROFILER
            currentMetrics.FinalizeNanoseconds =
                ElapsedNanoseconds(jobStarted);
            long postStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            int failureCount = 0, waypointCount = 0, fallbackStartCount = 0,
                topologyGroupCount = 0, topologySpineCount = 0;
            for (int slice = 0; slice < sliceCount; slice++)
            {
                NativeArray<int> summary = workers[slice].Summary;
                failureCount += summary[C3NavigationContiguousBatchJob.FailureCountIndex];
                waypointCount += summary[C3NavigationContiguousBatchJob.WaypointCountIndex];
                fallbackStartCount += summary[C3NavigationContiguousBatchJob.StartFallbackCountIndex];
                topologyGroupCount += summary[C3NavigationContiguousBatchJob.TopologyGroupCountIndex];
                topologySpineCount += summary[C3NavigationContiguousBatchJob.TopologySpineCountIndex];
            }
            RequestCount.Value += requestCount;
            WaypointCount.Value += waypointCount;
            StartZoneCenterFallbackCount.Value += fallbackStartCount;
            SuccessfulPathCount.Value += requestCount - failureCount;
            FailedPathCount.Value += failureCount;
            TopologyGroupCount.Value += topologyGroupCount;
            TopologySpineBuildCount.Value += topologySpineCount;

#if ENABLE_PROFILER
            currentMetrics.CommitNanoseconds = ElapsedNanoseconds(
                postStarted);
            currentMetrics.TopologyGroupCount = topologyGroupCount;
            currentMetrics.RequestCount = requestCount;
            currentMetrics.TopologySpineBuildCount = topologySpineCount;
            currentMetrics.BypassRevision = workspace.BypassRevision;
            currentMetrics.MaxBypassIndex = workspace.MaxBypassIndex;
            EntityManager.SetComponentData(metricsEntity, currentMetrics);
#endif
        }


#if ENABLE_PROFILER
        private static long ElapsedNanoseconds(long started)
        {
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            return StopwatchTicksToNanoseconds(elapsed);
        }

        private static long StopwatchTicksToNanoseconds(long ticks) =>
            ticks * 1_000_000_000L /
            System.Diagnostics.Stopwatch.Frequency;
#endif


        private C3NavigationTopologySnapshot GetTopologySnapshot()
        {
            Entity mapEntity = SystemAPI.GetSingletonEntity<C3NavigationMap>();
            return EntityManager
                .GetComponentData<C3NavigationTopologyRuntime>(mapEntity)
                .Snapshot;
        }

        private void EnsureWorkspace(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology)
        {
            int zoneCount = topology.Zones.Length;
            int mapCellCount = checked(map.Width * map.Height);
            if (workspace.IsCreated &&
                workspace.Capacity >= zoneCount &&
                workspace.CellCapacity >= mapCellCount)
            {
                return;
            }

            DisposeWorkers();
            workers.Add(new PathWorker(new C3NavigationStaticPathWorkspace(
                zoneCount,
                mapCellCount,
                Allocator.Persistent), zoneCount));
            workspace = workers[0].Workspace;
            contiguousPipelineWarm = false;
            contiguousTargetZoneCounts = new NativeArray<int>(
                zoneCount + 1,
                Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            contiguousTargetZoneOffsets = new NativeArray<int>(
                zoneCount + 1,
                Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
        }

        private void PrepareStaticNavigation(
            BlobAssetReference<C3NavigationMapBlob> mapReference,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags)
        {
            ref C3NavigationMapBlob map = ref mapReference.Value;
            int zoneCount = topology.Zones.Length;
            if (zoneCount < 2)
            {
                return;
            }

            using NativeList<int> sourceZones = new(
                zoneCount - 1,
                Allocator.Temp);
            for (int zoneIndex = 1; zoneIndex < zoneCount; zoneIndex++)
            {
                sourceZones.Add(zoneIndex);
            }

            const int targetZoneIndex = 0;
            workspace.PrepareTopologyWave(
                ref map,
                topology,
                targetZoneIndex,
                sourceZones);
            NativeArray<int> distance = workspace.PreparedDistance;
            int sourceZoneIndex = -1;
            int greatestDistance = 0;
            for (int zoneIndex = 1; zoneIndex < zoneCount; zoneIndex++)
            {
                if (distance[zoneIndex] > greatestDistance)
                {
                    greatestDistance = distance[zoneIndex];
                    sourceZoneIndex = zoneIndex;
                }
            }

            if (sourceZoneIndex < 0)
            {
                return;
            }

            NativeArray<int> sourceZone = new(
                1,
                Allocator.TempJob,
                NativeArrayOptions.UninitializedMemory);
            try
            {
                sourceZone[0] = sourceZoneIndex;
                using NativeList<C3NavigationTopologyTrackPoint> scratch =
                    new(
                        C3NavigationTopologySpineBuildSet.MaximumPoints,
                        Allocator.TempJob);
                using C3NavigationTopologySpineBuildSet builds = new(
                    1,
                    C3NavigationTopologySpineBuildSet.MaximumPoints,
                    Allocator.TempJob);
                new BuildPreparedTopologySpinesJob
                {
                    Map = mapReference,
                    Topology = topology,
                    DynamicTags = dynamicTags,
                    SourceZoneIndices = sourceZone,
                    TargetZoneIndex = targetZoneIndex,
                    Workspace = workspace,
                    Scratch = scratch,
                    Output = builds
                }.Run();
            }
            finally
            {
                sourceZone.Dispose();
            }
        }



        [BurstCompile]
        private struct C3NavigationResolveContiguousRequestsJob : IJobChunk
        {
            [ReadOnly]
            public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly]
            public C3NavigationTopologySnapshot Topology;
            [ReadOnly]
            public C3NavigationDynamicTags DynamicTags;
            [ReadOnly]
            public EntityTypeHandle EntityType;
            [ReadOnly]
            public ComponentTypeHandle<LocalTransform> TransformType;
            [ReadOnly]
            public ComponentTypeHandle<C3NavigationPathRequest>
                PathRequestType;
            [ReadOnly]
            public ComponentTypeHandle<C3UnitNavigationTraversal>
                TraversalType;
            public NativeList<C3NavigationPathBatchRequest> Requests;

            public void Execute(
                in ArchetypeChunk chunk,
                int unfilteredChunkIndex,
                bool useEnabledMask,
                in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(
                    EntityType);
                NativeArray<LocalTransform> transforms =
                    chunk.GetNativeArray(ref TransformType);
                NativeArray<C3NavigationPathRequest> pathRequests =
                    chunk.GetNativeArray(ref PathRequestType);
                bool hasTraversal = chunk.Has(ref TraversalType);
                NativeArray<C3UnitNavigationTraversal> traversals =
                    hasTraversal
                        ? chunk.GetNativeArray(ref TraversalType)
                        : default;
                ref C3NavigationMapBlob map = ref Map.Value;
                ChunkEntityEnumerator enumerator = new(
                    useEnabledMask,
                    chunkEnabledMask,
                    chunk.Count);
                while (enumerator.NextEntityIndex(out int entityIndex))
                {
                    C3NavigationTraversalKind traversal = hasTraversal
                        ? traversals[entityIndex].Kind
                        : C3NavigationTraversalKind.Land;
                    C3NavigationTraversalProfile profile =
                        C3NavigationTraversalProfileResolver.Resolve(
                            traversal);
                    float2 requestedStart =
                        transforms[entityIndex].Position.xz;
                    float2 requestedTarget =
                        pathRequests[entityIndex].Destination;
                    C3NavigationTargetResolution.TryResolve(
                        ref map,
                        DynamicTags,
                        requestedTarget,
                        profile,
                        out float2 target);
                    bool startResolved =
                        C3NavigationTargetResolution.TryResolveStart(
                            ref map,
                            Topology,
                            DynamicTags,
                            requestedStart,
                            profile,
                            out float2 start,
                            out bool usedZoneCenterFallback);
                    bool hasTargetZone = TryGetZone(
                        ref map,
                        Topology,
                        target,
                        out int targetZoneIndex,
                        out C3NavigationCell targetCell);
                    bool hasSourceZone = TryGetZone(
                        ref map,
                        Topology,
                        startResolved ? start : requestedStart,
                        out int sourceZoneIndex,
                        out C3NavigationCell startCell);
                    Requests.Add(new C3NavigationPathBatchRequest(
                        entities[entityIndex],
                        startResolved ? start : requestedStart,
                        target,
                        startCell,
                        targetCell,
                        hasTargetZone ? targetZoneIndex : -1,
                        hasSourceZone ? sourceZoneIndex : -1,
                        usedZoneCenterFallback,
                        traversal));
                }
            }

            private static bool TryGetZone(
                ref C3NavigationMapBlob map,
                in C3NavigationTopologySnapshot topology,
                float2 position,
                out int zoneIndex,
                out C3NavigationCell cell)
            {
                zoneIndex = -1;
                cell = default;
                if (!C3NavigationMapQueries.TryWorldToCell(
                        ref map,
                        new float3(position.x, 0f, position.y),
                        out cell))
                {
                    return false;
                }

                zoneIndex = topology.ZoneByCell[
                    cell.Row * map.Width + cell.Column];
                return zoneIndex >= 0;
            }
        }

        [BurstCompile]
        private struct C3NavigationContiguousBatchJob : IJob
        {
            public const int FailureCountIndex = 0;
            public const int WaypointCountIndex = 1;
            public const int StartFallbackCountIndex = 2;
            public const int TopologyGroupCountIndex = 3;
            public const int TopologySpineCountIndex = 4;
            public const int SummaryLength = 5;

            [ReadOnly]
            public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly]
            public C3NavigationTopologySnapshot Topology;
            [ReadOnly]
            public C3NavigationDynamicTags DynamicTags;
            // Slices write the entities of disjoint requests.
            [NativeDisableContainerSafetyRestriction]
            public ComponentLookup<C3NavigationPathRequest> PathRequests;
            [NativeDisableContainerSafetyRestriction]
            public ComponentLookup<C3NavigationPathQueryResult> PathResults;
            [NativeDisableContainerSafetyRestriction]
            public BufferLookup<C3NavigationWaypoint> WaypointBuffers;
            [NativeDisableContainerSafetyRestriction]
            public ComponentLookup<C3NavigationWaypointCursor> Cursors;
            // Sorted by target zone; this slice runs First to Last.
            [ReadOnly]
            public NativeArray<C3NavigationPathBatchRequest> Requests;
            public int First;
            public int Last;
            public C3NavigationStaticPathWorkspace Workspace;
            public NativeList<C3NavigationTopologyTrackPoint> TopologySpines;
            public NativeList<C3NavigationTopologyTrackPoint> SpineScratch;
            public NativeList<int> SourceZones;
            public NativeList<float2> Waypoints;
            public NativeArray<int> SpineStarts;
            public NativeArray<int> SpineLengths;
            public NativeArray<C3NavigationStaticPathStatus> SpineStatuses;
            public NativeArray<int> Summary;

            public void Execute()
            {
                ref C3NavigationMapBlob map = ref Map.Value;
                for (int first = First; first < Last;)
                {
                    int targetZoneIndex = Requests[first].TargetZoneIndex;
                    int last = first + 1;
                    while (last < Last &&
                           Requests[last].TargetZoneIndex == targetZoneIndex)
                    {
                        last++;
                    }

                    // Land and ships share the zone wave; each traversal
                    // traces its spines with its own profile.
                    RunGroup(ref map, first, last, targetZoneIndex,
                        C3NavigationTraversalKind.Land);
                    RunGroup(ref map, first, last, targetZoneIndex,
                        C3NavigationTraversalKind.Water);
                    first = last;
                }
            }

            private void RunGroup(
                ref C3NavigationMapBlob map,
                int first,
                int last,
                int targetZoneIndex,
                C3NavigationTraversalKind traversal)
            {
                if (targetZoneIndex < 0)
                {
                    CommitGroup(first, last, traversal,
                        C3NavigationStaticPathStatus.TargetZoneUnavailable);
                    return;
                }

                SourceZones.Clear();
                for (int requestIndex = first;
                     requestIndex < last;
                     requestIndex++)
                {
                    int sourceZoneIndex =
                        Requests[requestIndex].SourceZoneIndex;
                    if (Requests[requestIndex].Traversal == traversal &&
                        sourceZoneIndex >= 0)
                    {
                        SourceZones.Add(sourceZoneIndex);
                        SpineStarts[sourceZoneIndex] = -1;
                        SpineLengths[sourceZoneIndex] = 0;
                        SpineStatuses[sourceZoneIndex] =
                            C3NavigationStaticPathStatus
                                .EmptyTopologyRoute;
                    }
                }

                if (SourceZones.IsEmpty)
                {
                    CommitGroup(first, last, traversal,
                        C3NavigationStaticPathStatus.StartZoneUnavailable);
                    return;
                }

                C3NavigationTraversalProfile profile =
                    C3NavigationTraversalProfileResolver.Resolve(traversal);
                Workspace.PrepareTopologyWave(
                    ref map,
                    Topology,
                    targetZoneIndex,
                    SourceZones);
                Summary[TopologyGroupCountIndex]++;
                for (int requestIndex = first;
                     requestIndex < last;
                     requestIndex++)
                {
                    C3NavigationPathBatchRequest request =
                        Requests[requestIndex];
                    if (request.Traversal != traversal)
                    {
                        continue;
                    }

                    int sourceZoneIndex = request.SourceZoneIndex;
                    if (sourceZoneIndex < 0)
                    {
                        Waypoints.Clear();
                        Commit(
                            request,
                            C3NavigationStaticPathStatus
                                .StartZoneUnavailable);
                        continue;
                    }

                    if (SpineStarts[sourceZoneIndex] < 0)
                    {
                        SpineScratch.Clear();
                        C3NavigationStaticPathResult spine = Workspace
                            .BuildPreparedTopologySpine(
                                ref map,
                                Topology,
                                DynamicTags,
                                sourceZoneIndex,
                                targetZoneIndex,
                                Workspace.PreparedDistance,
                                Workspace.PreparedPreviousZone,
                                Workspace.PreparedTargetZone,
                                Workspace.PreparedZoneCount,
                                ref SpineScratch,
                                profile,
                                out _);
                        SpineStarts[sourceZoneIndex] =
                            TopologySpines.Length;
                        SpineStatuses[sourceZoneIndex] = spine.Status;
                        for (int pointIndex = 0;
                             pointIndex < SpineScratch.Length;
                             pointIndex++)
                        {
                            C3NavigationTopologyTrackPoint point =
                                SpineScratch[pointIndex];
                            if (point.IsTraceAnchor)
                            {
                                TopologySpines.Add(point);
                            }
                        }
                        SpineLengths[sourceZoneIndex] =
                            TopologySpines.Length -
                            SpineStarts[sourceZoneIndex];
                        Summary[TopologySpineCountIndex]++;
                    }

                    C3NavigationStaticPathStatus spineStatus =
                        SpineStatuses[sourceZoneIndex];
                    Waypoints.Clear();
                    C3NavigationStaticPathResult result =
                        new(spineStatus);
                    if (spineStatus ==
                        C3NavigationStaticPathStatus.Found)
                    {
                        result = Workspace
                            .FinalizePreparedTopologySpineResolved(
                                ref map,
                                Topology,
                                DynamicTags,
                                request.Start,
                                request.Target,
                                request.StartCell,
                                request.TargetCell,
                                sourceZoneIndex,
                                targetZoneIndex,
                                TopologySpines.AsArray(),
                                SpineStarts[sourceZoneIndex],
                                SpineLengths[sourceZoneIndex],
                                Waypoints,
                                profile);
                    }
                    Commit(request, result.Status);
                }
            }

            private void CommitGroup(
                int first,
                int last,
                C3NavigationTraversalKind traversal,
                C3NavigationStaticPathStatus status)
            {
                for (int requestIndex = first;
                     requestIndex < last;
                     requestIndex++)
                {
                    if (Requests[requestIndex].Traversal != traversal)
                    {
                        continue;
                    }

                    Waypoints.Clear();
                    Commit(Requests[requestIndex], status);
                }
            }

            private void Commit(
                C3NavigationPathBatchRequest request,
                C3NavigationStaticPathStatus status)
            {
                DynamicBuffer<C3NavigationWaypoint> output =
                    WaypointBuffers[request.Entity];
                output.Clear();
                float2 minimum = request.Start;
                float2 maximum = request.Start;
                for (int waypointIndex = 0;
                     waypointIndex < Waypoints.Length;
                     waypointIndex++)
                {
                    minimum = math.min(minimum, Waypoints[waypointIndex]);
                    maximum = math.max(maximum, Waypoints[waypointIndex]);
                    output.Add(new C3NavigationWaypoint
                    {
                        Position = Waypoints[waypointIndex]
                    });
                }

                if (Cursors.HasComponent(request.Entity))
                    Cursors.GetRefRW(request.Entity).ValueRW.PathRevision++;
                PathResults[request.Entity] =
                    new C3NavigationPathQueryResult { Status = status, Minimum = minimum, Maximum = maximum };
                PathResults.SetComponentEnabled(request.Entity, true);
                PathRequests.SetComponentEnabled(request.Entity, false);
                Summary[WaypointCountIndex] += Waypoints.Length;
                if (request.UsedZoneCenterFallback)
                {
                    Summary[StartFallbackCountIndex]++;
                }
                if (status != C3NavigationStaticPathStatus.Found &&
                    status != C3NavigationStaticPathStatus.Direct &&
                    status != C3NavigationStaticPathStatus.AlreadyAtTarget)
                {
                    Summary[FailureCountIndex]++;
                }
            }
        }

        // A stable counting sort: each destination zone's requests in a row,
        // in query order.
        [BurstCompile]
        private struct SortRequestsByTargetZoneJob : IJob
        {
            [ReadOnly]
            public NativeList<C3NavigationPathBatchRequest> Requests;
            public NativeList<C3NavigationPathBatchRequest> Sorted;
            public NativeArray<int> TargetZoneCounts;
            public NativeArray<int> TargetZoneOffsets;

            public void Execute()
            {
                for (int bucket = 0; bucket < TargetZoneCounts.Length; bucket++)
                {
                    TargetZoneCounts[bucket] = 0;
                }
                for (int index = 0; index < Requests.Length; index++)
                {
                    TargetZoneCounts[Requests[index].TargetZoneIndex + 1]++;
                }

                int offset = 0;
                for (int bucket = 0; bucket < TargetZoneCounts.Length; bucket++)
                {
                    TargetZoneOffsets[bucket] = offset;
                    offset += TargetZoneCounts[bucket];
                }

                Sorted.ResizeUninitialized(Requests.Length);
                for (int index = 0; index < Requests.Length; index++)
                {
                    C3NavigationPathBatchRequest request = Requests[index];
                    Sorted[TargetZoneOffsets[request.TargetZoneIndex + 1]++] = request;
                }
            }
        }

        // What one slice of a tick's requests runs in: a path workspace and
        // the scratch of the destination groups it runs.
        private sealed class PathWorker : IDisposable
        {
            public readonly C3NavigationStaticPathWorkspace Workspace;
            public NativeList<C3NavigationTopologyTrackPoint> TopologySpines;
            public NativeList<C3NavigationTopologyTrackPoint> SpineScratch;
            public NativeList<int> SourceZones;
            public NativeList<float2> Waypoints;
            public NativeArray<int> SpineStarts;
            public NativeArray<int> SpineLengths;
            public NativeArray<C3NavigationStaticPathStatus> SpineStatuses;
            public NativeArray<int> Summary;

            public PathWorker(C3NavigationStaticPathWorkspace workspace, int zoneCount)
            {
                Workspace = workspace;
                TopologySpines = new NativeList<C3NavigationTopologyTrackPoint>(
                    C3NavigationTopologySpineBuildSet.MaximumPoints, Allocator.Persistent);
                SpineScratch = new NativeList<C3NavigationTopologyTrackPoint>(
                    C3NavigationTopologySpineBuildSet.MaximumPoints, Allocator.Persistent);
                SourceZones = new NativeList<int>(zoneCount, Allocator.Persistent);
                Waypoints = new NativeList<float2>(Allocator.Persistent);
                SpineStarts = new NativeArray<int>(zoneCount, Allocator.Persistent,
                    NativeArrayOptions.UninitializedMemory);
                SpineLengths = new NativeArray<int>(zoneCount, Allocator.Persistent,
                    NativeArrayOptions.UninitializedMemory);
                SpineStatuses = new NativeArray<C3NavigationStaticPathStatus>(zoneCount, Allocator.Persistent,
                    NativeArrayOptions.UninitializedMemory);
                Summary = new NativeArray<int>(C3NavigationContiguousBatchJob.SummaryLength,
                    Allocator.Persistent);
            }

            public void Clear()
            {
                TopologySpines.Clear();
                SpineScratch.Clear();
                SourceZones.Clear();
                Waypoints.Clear();
                for (int index = 0; index < Summary.Length; index++) Summary[index] = 0;
            }

            public void Dispose()
            {
                Workspace.Dispose();
                TopologySpines.Dispose();
                SpineScratch.Dispose();
                SourceZones.Dispose();
                Waypoints.Dispose();
                SpineStarts.Dispose();
                SpineLengths.Dispose();
                SpineStatuses.Dispose();
                Summary.Dispose();
            }
        }

        [BurstCompile]
        private struct BuildPreparedTopologySpinesJob : IJob
        {
            [ReadOnly]
            public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly]
            public C3NavigationTopologySnapshot Topology;
            [ReadOnly]
            public C3NavigationDynamicTags DynamicTags;
            [ReadOnly]
            public NativeArray<int> SourceZoneIndices;
            public int TargetZoneIndex;
            public C3NavigationStaticPathWorkspace Workspace;
            public NativeList<C3NavigationTopologyTrackPoint> Scratch;
            public C3NavigationTopologySpineBuildSet Output;

            public void Execute()
            {
                ref C3NavigationMapBlob map = ref Map.Value;
                for (int sourceIndex = 0;
                     sourceIndex < SourceZoneIndices.Length;
                     sourceIndex++)
                {
                    Scratch.Clear();
                    C3NavigationStaticPathResult result =
                        Workspace.BuildPreparedTopologySpine(
                            ref map,
                            Topology,
                            DynamicTags,
                            SourceZoneIndices[sourceIndex],
                            TargetZoneIndex,
                            Workspace.PreparedDistance,
                            Workspace.PreparedPreviousZone,
                            Workspace.PreparedTargetZone,
                            Workspace.PreparedZoneCount,
                            ref Scratch,
                            C3NavigationTraversalProfiles.Land,
                            out int repairedSegmentCount);
                    C3NavigationTopologySpineKey key = new(
                        SourceZoneIndices[sourceIndex],
                        TargetZoneIndex);
                    UnityEngine.Debug.Assert(
                        result.Status == C3NavigationStaticPathStatus.Found);
                    Output.AddFound(
                        key,
                        Scratch.AsArray(),
                        repairedSegmentCount);
                }
            }
        }


        private readonly struct C3NavigationPathBatchRequest
        {
            public C3NavigationPathBatchRequest(
                Entity entity,
                float2 start,
                float2 target,
                C3NavigationCell startCell,
                C3NavigationCell targetCell,
                int targetZoneIndex,
                int sourceZoneIndex,
                bool usedZoneCenterFallback,
                C3NavigationTraversalKind traversal)
            {
                Entity = entity;
                Start = start;
                Target = target;
                StartCell = startCell;
                TargetCell = targetCell;
                TargetZoneIndex = targetZoneIndex;
                SourceZoneIndex = sourceZoneIndex;
                UsedZoneCenterFallback = usedZoneCenterFallback;
                Traversal = traversal;
            }

            public Entity Entity { get; }

            public float2 Start { get; }

            public float2 Target { get; }

            public C3NavigationCell StartCell { get; }

            public C3NavigationCell TargetCell { get; }

            public int TargetZoneIndex { get; }

            public int SourceZoneIndex { get; }

            public bool UsedZoneCenterFallback { get; }

            public C3NavigationTraversalKind Traversal { get; }

        }

    }
}
