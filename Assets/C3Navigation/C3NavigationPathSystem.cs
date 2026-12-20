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
        // Routes the batch applied this tick, and those dropped for a
        // request made again or gone.
        public int RequestCount;
        public int StaleCount;
        // Routes whose first leg the unit, moved on since the launch, no
        // longer has clear: their requests go into the next batch.
        public int RestartedCount;
        // Requests a batch launched this tick took.
        public int LaunchedCount;
        // Ticks from the applied batch's launch.
        public int LatencyTicks;
        public long LaunchNanoseconds;
        public long CommitNanoseconds;
        public int TopologyGroupCount;
        public int TopologySpineBuildCount;
        public ulong BypassRevision;
        public int MaxBypassIndex;
    }

    // Path finding runs beside the ticks: a batch
    // launched in one tick holds no ECS data and applies in the first tick
    // that finds it finished.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3NavigationObstacleSystem))]
    public unsafe partial class C3NavigationPathSystem : SystemBase
    {
        private static readonly ProfilerMarker UpdateMarker =
            new("C3.Navigation.Path.Batch");
        private static readonly ProfilerMarker LaunchMarker =
            new("C3.Navigation.Path.Launch");
        private static readonly ProfilerMarker ApplyMarker =
            new("C3.Navigation.Path.Apply");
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
        private static readonly ProfilerCounterValue<int> StaleRouteCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Navigation Stale Routes",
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
        // Each slice keeps a workspace of its own, a bypass map for every
        // cell among it, so a batch splits only for a large order.
        private const int MinimumRequestsPerSlice = 256;
        // Slices take units of a batch's requests as they free up, so a
        // slice that drew cheap routes takes more. Each slice can take this
        // many units on average; a unit cut from a destination group builds
        // that group's wave again.
        private const int UnitsPerSlice = 4;
        private const int MinimumRequestsPerUnit = 32;
        // A writer of navigation state waits for the unit each slice is on,
        // so no unit grows past this.
        private const int MaximumRequestsPerUnit = 256;
        // Each slice's workspace holds a bypass map of 8 bytes a navigation
        // cell for each traversal it searches, land, water and topology
        // build: about 40 MB on a 640 by 640 map, so 8 slices stay near
        // 320 MB however many workers the machine has.
        private const int MaximumSlices = 8;
        private EntityQuery requests;
        private EntityQuery activePaths;
        private EntityQuery maps;
        private ulong checkedObstacleRevision;
        private C3NavigationStaticPathWorkspace workspace;
#if ENABLE_PROFILER
        private Entity metricsEntity;
#endif
        private BlobAssetReference<C3NavigationMapBlob> preparedNavigationMap;
        private ulong preparedNavigationRevision;
        private ulong preparedTopologyRevision;
        private bool navigationPrepared;
        private NativeList<C3NavigationPathGatheredRequest> gathered;
        private NativeList<C3NavigationPathBatchRequest> resolved;
        private NativeList<C3NavigationPathBatchRequest> sorted;
        private NativeList<int2> units;
        private NativeArray<int> nextUnit;
        // The first holds the system's workspace; the rest are made when a
        // batch first splits into that many slices.
        private readonly List<PathWorker> workers = new();
        private NativeArray<int> targetZoneCounts;
        private NativeArray<int> targetZoneOffsets;
        private int* stop;
        private JobHandle batch;
        private bool batchInFlight;
        private int batchSlices;
        private ulong batchTick;
        private BlobAssetReference<C3NavigationMapBlob> batchMap;
        private EntityTypeHandle entityType;
        private ComponentTypeHandle<LocalTransform> transformType;
        private ComponentTypeHandle<C3NavigationPathRequest> pathRequestType;
        private ComponentTypeHandle<C3UnitNavigationTraversal> traversalType;
        private ComponentLookup<C3NavigationPathRequest> pathRequests;
        private ComponentLookup<C3NavigationPathQueryResult> pathResults;
        private BufferLookup<C3NavigationWaypoint> waypointBuffers;
        private ComponentLookup<C3NavigationWaypointCursor> cursors;
        private EntityStorageInfoLookup entityStorage;
        private ComponentLookup<LocalTransform> transforms;
        private ComponentLookup<C3UnitNavigationTraversal> traversals;

        // A batch solved where it launches, for a fixed schedule: it still
        // applies on the next tick.
        internal bool Sequential { get; set; }

        protected override void OnCreate()
        {
            activePaths = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<LocalTransform, C3Gameplay.C3NavigationGoal, C3NavigationPathQueryResult>()
                .WithAll<C3NavigationWaypoint, C3NavigationWaypointCursor, C3UnitNavigationTraversal>()
                .WithAllRW<C3Gameplay.C3NavigationRequest>()
                .Build(this);
            requests = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<LocalTransform, C3Gameplay.C3NavigationGoal, C3NavigationPathRequest>()
                .Build(this);
            gathered = new NativeList<C3NavigationPathGatheredRequest>(4096, Allocator.Persistent);
            resolved = new NativeList<C3NavigationPathBatchRequest>(4096, Allocator.Persistent);
            sorted = new NativeList<C3NavigationPathBatchRequest>(4096, Allocator.Persistent);
            units = new NativeList<int2>(64, Allocator.Persistent);
            nextUnit = new NativeArray<int>(1, Allocator.Persistent);
            stop = (int*)UnsafeUtility.Malloc(sizeof(int), sizeof(int), Allocator.Persistent);
            *stop = 0;
            entityType = GetEntityTypeHandle();
            transformType = GetComponentTypeHandle<LocalTransform>(true);
            pathRequestType = GetComponentTypeHandle<C3NavigationPathRequest>(true);
            traversalType = GetComponentTypeHandle<C3UnitNavigationTraversal>(true);
            pathRequests = GetComponentLookup<C3NavigationPathRequest>(false);
            pathResults = GetComponentLookup<C3NavigationPathQueryResult>(false);
            waypointBuffers = GetBufferLookup<C3NavigationWaypoint>(false);
            cursors = GetComponentLookup<C3NavigationWaypointCursor>(false);
            entityStorage = GetEntityStorageInfoLookup();
            transforms = GetComponentLookup<LocalTransform>(true);
            traversals = GetComponentLookup<C3UnitNavigationTraversal>(true);
            maps = GetEntityQuery(ComponentType.ReadOnly<C3NavigationMap>(),
                ComponentType.ReadOnly<C3NavigationTopologyRuntime>());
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

        // The map is gone or going: what the batch solved belongs to it.
        protected override void OnStopRunning() => DropBatch();

        protected override void OnDestroy()
        {
            DropBatch();
            DisposeWorkers();
            gathered.Dispose();
            resolved.Dispose();
            sorted.Dispose();
            units.Dispose();
            nextUnit.Dispose();
            UnsafeUtility.Free(stop, Allocator.Persistent);
            stop = null;
        }

        private void DisposeWorkers()
        {
            foreach (PathWorker worker in workers) worker.Dispose();
            workers.Clear();
            workspace = default;
            if (targetZoneCounts.IsCreated)
            {
                targetZoneCounts.Dispose();
                targetZoneOffsets.Dispose();
            }
        }

        // Set by a writer of the state the batch reads; each job of the batch
        // ends at its next unit of work.
        private static bool Stopped(int* stop) =>
            System.Threading.Interlocked.CompareExchange(ref *stop, 0, 0) != 0;

        private void DropBatch()
        {
            if (!batchInFlight) return;
            System.Threading.Interlocked.Exchange(ref *stop, 1);
            batch.Complete();
            batchInFlight = false;
            TrackBatch(default, null);
        }

        // The map's writers stop the batch through its topology, which
        // outlives no batch that reads it.
        private void TrackBatch(JobHandle handle, int* flag)
        {
            if (!maps.TryGetSingletonEntity<C3NavigationMap>(out Entity mapEntity)) return;
            C3NavigationTopologyRuntime topology =
                EntityManager.GetComponentData<C3NavigationTopologyRuntime>(mapEntity);
            topology.TrackPathBatch(handle, flag);
            EntityManager.SetComponentData(mapEntity, topology);
        }

        protected override void OnUpdate()
        {
            using var updateScope = UpdateMarker.Auto();
            C3NavigationMap navigationMap =
                SystemAPI.GetSingleton<C3NavigationMap>();
            ref C3NavigationMapBlob map = ref navigationMap.Blob.Value;
            C3NavigationTopologySnapshot topology = GetTopologySnapshot();
            C3NavigationObstacleSystem obstacles =
                World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            C3NavigationObstacleSnapshot obstacleSnapshot = obstacles.Snapshot;
            C3NavigationDynamicTags dynamicTags = obstacleSnapshot.DynamicTags;
            ulong tick = SystemAPI.GetSingleton<C3World.C3SimulationClock>().Tick;
#if ENABLE_PROFILER
            var metrics = new C3NavigationPathBatchMetrics { Tick = tick };
#endif
            if (batchInFlight && !batchMap.Equals(navigationMap.Blob))
                DropBatch();
            if (batchInFlight && batch.IsCompleted)
            {
                using var applyScope = ApplyMarker.Auto();
                long applyStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                batch.Complete();
                batchInFlight = false;
                TrackBatch(default, null);
                Apply(navigationMap.Blob, dynamicTags, out int applied, out int stale, out int restarted,
                    out int groups, out int spines);
#if ENABLE_PROFILER
                metrics.RequestCount = applied;
                metrics.StaleCount = stale;
                metrics.RestartedCount = restarted;
                metrics.TopologyGroupCount = groups;
                metrics.TopologySpineBuildCount = spines;
                metrics.LatencyTicks = (int)(tick - batchTick);
                metrics.CommitNanoseconds = ElapsedNanoseconds(applyStarted);
#endif
            }

            // Routes a batch solved before this tick's obstacle change apply
            // above, so this checks them as it checks walked ones.
            if (checkedObstacleRevision != obstacleSnapshot.Revision)
            {
                using var invalidateScope = InvalidationMarker.Auto();
                new InvalidateBlockedPaths
                {
                    Map = navigationMap.Blob,
                    DynamicTags = dynamicTags,
                    ChangedFootprints = obstacles.ChangedFootprints
                }.ScheduleParallel(activePaths, Dependency).Complete();
                checkedObstacleRevision = obstacleSnapshot.Revision;
            }

            if (!batchInFlight)
            {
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

                if (!requests.IsEmpty)
                {
                    using var launchScope = LaunchMarker.Auto();
                    long launchStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    int launched = Launch(navigationMap.Blob, topology, dynamicTags, tick);
#if ENABLE_PROFILER
                    metrics.LaunchedCount = launched;
                    metrics.LaunchNanoseconds = ElapsedNanoseconds(launchStarted);
#endif
                }
            }

#if ENABLE_PROFILER
            // The workspace is the batch's while it runs.
            if (!batchInFlight)
            {
                metrics.BypassRevision = workspace.BypassRevision;
                metrics.MaxBypassIndex = workspace.MaxBypassIndex;
            }
            EntityManager.SetComponentData(metricsEntity, metrics);
#endif
        }

        // Copies every waiting request out of the world and schedules the
        // batch that solves them.
        private int Launch(
            BlobAssetReference<C3NavigationMapBlob> mapReference,
            in C3NavigationTopologySnapshot topology,
            C3NavigationDynamicTags dynamicTags,
            ulong tick)
        {
            CompleteDependency();
            gathered.Clear();
            entityType.Update(this);
            transformType.Update(this);
            pathRequestType.Update(this);
            traversalType.Update(this);
            new GatherRequestsJob
            {
                EntityType = entityType,
                TransformType = transformType,
                PathRequestType = pathRequestType,
                TraversalType = traversalType,
                Requests = gathered
            }.Run(requests);
            int requestCount = gathered.Length;
            if (requestCount == 0) return 0;

            int sliceCount = Sequential
                ? 1
                : math.clamp(requestCount / MinimumRequestsPerSlice, 1,
                    math.min(MaximumSlices, math.max(1, JobsUtility.JobWorkerCount / 2)));
            while (workers.Count < sliceCount)
                workers.Add(new PathWorker(new C3NavigationStaticPathWorkspace(workspace.Capacity,
                    workspace.CellCapacity, Allocator.Persistent), workspace.Capacity));
            *stop = 0;
            JobHandle prepared = new ResolveRequestsJob
            {
                Map = mapReference,
                Topology = topology,
                DynamicTags = dynamicTags,
                Gathered = gathered,
                Requests = resolved,
                Stop = stop
            }.Schedule();
            prepared = new SortRequestsByTargetZoneJob
            {
                Requests = resolved,
                Sorted = sorted,
                TargetZoneCounts = targetZoneCounts,
                TargetZoneOffsets = targetZoneOffsets,
                Stop = stop
            }.Schedule(prepared);
            prepared = new BuildWorkUnitsJob
            {
                Requests = sorted,
                Units = units,
                MaximumRequestsPerUnit = math.clamp(requestCount / (sliceCount * UnitsPerSlice),
                    MinimumRequestsPerUnit, MaximumRequestsPerUnit),
                Stop = stop
            }.Schedule(prepared);
            nextUnit[0] = 0;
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
                    Requests = sorted.AsDeferredJobArray(),
                    Units = units.AsDeferredJobArray(),
                    NextUnit = nextUnit,
                    Workspace = worker.Workspace,
                    TopologySpines = worker.TopologySpines,
                    SpineScratch = worker.SpineScratch,
                    SourceZones = worker.SourceZones,
                    Waypoints = worker.Waypoints,
                    SpineStarts = worker.SpineStarts,
                    SpineLengths = worker.SpineLengths,
                    SpineStatuses = worker.SpineStatuses,
                    Summary = worker.Summary,
                    Results = worker.Results,
                    ResultWaypoints = worker.ResultWaypoints,
                    Stop = stop
                }.Schedule(prepared);
            }
            batch = JobHandle.CombineDependencies(slices);
            slices.Dispose();
            batchSlices = sliceCount;
            batchTick = tick;
            batchMap = mapReference;
            batchInFlight = true;
            if (Sequential) batch.Complete();
            else
            {
                JobHandle.ScheduleBatchedJobs();
                TrackBatch(batch, stop);
            }
            return requestCount;
        }

        private void Apply(BlobAssetReference<C3NavigationMapBlob> map, C3NavigationDynamicTags dynamicTags,
            out int applied, out int stale, out int restarted, out int groups, out int spines)
        {
            CompleteDependency();
            pathRequests.Update(this);
            pathResults.Update(this);
            waypointBuffers.Update(this);
            cursors.Update(this);
            entityStorage.Update(this);
            transforms.Update(this);
            traversals.Update(this);
            int failureCount = 0, waypointCount = 0, fallbackStartCount = 0,
                topologyGroupCount = 0, topologySpineCount = 0;
            using NativeArray<int> counts = new(3, Allocator.TempJob);
            for (int slice = 0; slice < batchSlices; slice++)
            {
                PathWorker worker = workers[slice];
                new ApplyRoutesJob
                {
                    Results = worker.Results.AsArray(),
                    Waypoints = worker.ResultWaypoints.AsArray(),
                    PathRequests = pathRequests,
                    PathResults = pathResults,
                    WaypointBuffers = waypointBuffers,
                    Cursors = cursors,
                    EntityStorage = entityStorage,
                    Transforms = transforms,
                    Traversals = traversals,
                    Map = map,
                    DynamicTags = dynamicTags,
                    Counts = counts
                }.Run();
                NativeArray<int> summary = worker.Summary;
                failureCount += summary[C3NavigationContiguousBatchJob.FailureCountIndex];
                waypointCount += summary[C3NavigationContiguousBatchJob.WaypointCountIndex];
                fallbackStartCount += summary[C3NavigationContiguousBatchJob.StartFallbackCountIndex];
                topologyGroupCount += summary[C3NavigationContiguousBatchJob.TopologyGroupCountIndex];
                topologySpineCount += summary[C3NavigationContiguousBatchJob.TopologySpineCountIndex];
            }
            applied = counts[0];
            stale = counts[1];
            restarted = counts[2];
            RequestCount.Value += applied + stale;
            WaypointCount.Value += waypointCount;
            StartZoneCenterFallbackCount.Value += fallbackStartCount;
            SuccessfulPathCount.Value += applied + stale - failureCount;
            FailedPathCount.Value += failureCount;
            StaleRouteCount.Value += stale;
            TopologyGroupCount.Value += topologyGroupCount;
            TopologySpineBuildCount.Value += topologySpineCount;
            groups = topologyGroupCount;
            spines = topologySpineCount;
        }

#if ENABLE_PROFILER
        private static long ElapsedNanoseconds(long started)
        {
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            return elapsed * 1_000_000_000L /
                System.Diagnostics.Stopwatch.Frequency;
        }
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

            DropBatch();
            DisposeWorkers();
            workers.Add(new PathWorker(new C3NavigationStaticPathWorkspace(
                zoneCount,
                mapCellCount,
                Allocator.Persistent), zoneCount));
            workspace = workers[0].Workspace;
            targetZoneCounts = new NativeArray<int>(
                zoneCount + 1,
                Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            targetZoneOffsets = new NativeArray<int>(
                zoneCount + 1,
                Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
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
                // Mine and production corridors have authored direct
                // waypoints; the route's own policy holds while a walker
                // keeps it for a newer goal.
                if (path.WaypointPolicy == C3Gameplay.C3NavigationWaypointPolicy.PreserveAll)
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

        // What the batch needs of each waiting request, copied out so the
        // batch holds no ECS data.
        [BurstCompile]
        private struct GatherRequestsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle EntityType;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> TransformType;
            [ReadOnly] public ComponentTypeHandle<C3NavigationPathRequest> PathRequestType;
            [ReadOnly] public ComponentTypeHandle<C3UnitNavigationTraversal> TraversalType;
            public NativeList<C3NavigationPathGatheredRequest> Requests;

            public void Execute(
                in ArchetypeChunk chunk,
                int unfilteredChunkIndex,
                bool useEnabledMask,
                in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(EntityType);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref TransformType);
                NativeArray<C3NavigationPathRequest> pathRequests = chunk.GetNativeArray(ref PathRequestType);
                bool hasTraversal = chunk.Has(ref TraversalType);
                NativeArray<C3UnitNavigationTraversal> traversals = hasTraversal
                    ? chunk.GetNativeArray(ref TraversalType)
                    : default;
                ChunkEntityEnumerator enumerator = new(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int entityIndex))
                {
                    Requests.Add(new C3NavigationPathGatheredRequest
                    {
                        Entity = entities[entityIndex],
                        Sequence = pathRequests[entityIndex].Sequence,
                        Start = transforms[entityIndex].Position.xz,
                        Destination = pathRequests[entityIndex].Destination,
                        Traversal = hasTraversal
                            ? traversals[entityIndex].Kind
                            : C3NavigationTraversalKind.Land
                    });
                }
            }
        }

        [BurstCompile]
        private unsafe struct ResolveRequestsJob : IJob
        {
            [NativeDisableUnsafePtrRestriction]
            public int* Stop;
            [ReadOnly]
            public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly]
            public C3NavigationTopologySnapshot Topology;
            [ReadOnly]
            public C3NavigationDynamicTags DynamicTags;
            [ReadOnly]
            public NativeList<C3NavigationPathGatheredRequest> Gathered;
            public NativeList<C3NavigationPathBatchRequest> Requests;

            public void Execute()
            {
                ref C3NavigationMapBlob map = ref Map.Value;
                Requests.Clear();
                for (int index = 0; index < Gathered.Length; index++)
                {
                    // What is left of a stopped batch waits for the next.
                    if ((index & 63) == 0 && Stopped(Stop)) return;
                    C3NavigationPathGatheredRequest gathered = Gathered[index];
                    C3NavigationTraversalProfile profile =
                        C3NavigationTraversalProfileResolver.Resolve(
                            gathered.Traversal);
                    C3NavigationTargetResolution.TryResolve(
                        ref map,
                        DynamicTags,
                        gathered.Destination,
                        profile,
                        out float2 target);
                    bool startResolved =
                        C3NavigationTargetResolution.TryResolveStart(
                            ref map,
                            Topology,
                            DynamicTags,
                            gathered.Start,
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
                        startResolved ? start : gathered.Start,
                        out int sourceZoneIndex,
                        out C3NavigationCell startCell);
                    Requests.Add(new C3NavigationPathBatchRequest(
                        gathered.Entity,
                        gathered.Sequence,
                        gathered.Start,
                        startResolved ? start : gathered.Start,
                        target,
                        startCell,
                        targetCell,
                        hasTargetZone ? targetZoneIndex : -1,
                        hasSourceZone ? sourceZoneIndex : -1,
                        usedZoneCenterFallback,
                        gathered.Traversal));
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

        // A route lands only on the request it was solved for: a request
        // made again, cleared or gone drops it.
        [BurstCompile]
        private struct ApplyRoutesJob : IJob
        {
            private const float MovedDistanceSquared = 0.0001f;

            [ReadOnly] public NativeArray<C3NavigationPathResult> Results;
            [ReadOnly] public NativeArray<float2> Waypoints;
            public ComponentLookup<C3NavigationPathRequest> PathRequests;
            public ComponentLookup<C3NavigationPathQueryResult> PathResults;
            public BufferLookup<C3NavigationWaypoint> WaypointBuffers;
            public ComponentLookup<C3NavigationWaypointCursor> Cursors;
            [ReadOnly] public EntityStorageInfoLookup EntityStorage;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3UnitNavigationTraversal> Traversals;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly] public C3NavigationDynamicTags DynamicTags;
            // Applied, dropped, and left for the next batch.
            public NativeArray<int> Counts;

            public void Execute()
            {
                for (int index = 0; index < Results.Length; index++)
                {
                    C3NavigationPathResult result = Results[index];
                    Entity entity = result.Entity;
                    if (!EntityStorage.Exists(entity) ||
                        !PathRequests.HasComponent(entity) ||
                        !PathRequests.IsComponentEnabled(entity) ||
                        PathRequests[entity].Sequence != result.Sequence ||
                        !WaypointBuffers.HasBuffer(entity))
                    {
                        Counts[1]++;
                        continue;
                    }

                    // A walker kept its last route while this one was solved
                    // from where it stood at the launch: the leg from where it
                    // is now must be clear, or the next batch solves it again.
                    if (result.WaypointCount != 0 && Transforms.TryGetComponent(entity, out LocalTransform transform))
                    {
                        float2 at = transform.Position.xz;
                        C3NavigationTraversalKind traversal = Traversals.TryGetComponent(entity,
                            out C3UnitNavigationTraversal kind) ? kind.Kind : C3NavigationTraversalKind.Land;
                        if (math.distancesq(at, result.From) > MovedDistanceSquared &&
                            !C3NavigationLineTrace.HasClearLine(ref Map.Value, DynamicTags, at,
                                Waypoints[result.FirstWaypoint],
                                C3NavigationTraversalProfileResolver.Resolve(traversal)))
                        {
                            Counts[2]++;
                            continue;
                        }
                    }

                    DynamicBuffer<C3NavigationWaypoint> output = WaypointBuffers[entity];
                    output.Clear();
                    for (int waypoint = 0; waypoint < result.WaypointCount; waypoint++)
                    {
                        output.Add(new C3NavigationWaypoint
                        {
                            Position = Waypoints[result.FirstWaypoint + waypoint]
                        });
                    }

                    // A walker kept its last route while this one was solved.
                    if (Cursors.HasComponent(entity))
                    {
                        Cursors[entity] = new C3NavigationWaypointCursor
                        {
                            PathRevision = Cursors[entity].PathRevision + 1
                        };
                    }
                    PathResults[entity] = new C3NavigationPathQueryResult
                    {
                        Status = result.Status,
                        Minimum = result.Minimum,
                        Maximum = result.Maximum,
                        Solved = true
                    };
                    PathResults.SetComponentEnabled(entity, true);
                    PathRequests.SetComponentEnabled(entity, false);
                    Counts[0]++;
                }
            }
        }

        [BurstCompile]
        private unsafe struct C3NavigationContiguousBatchJob : IJob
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
            // Sorted by target zone; a unit is a run of one zone's requests.
            [ReadOnly]
            public NativeArray<C3NavigationPathBatchRequest> Requests;
            [ReadOnly]
            public NativeArray<int2> Units;
            // Shared by every slice: the next unit to take.
            [NativeDisableContainerSafetyRestriction]
            public NativeArray<int> NextUnit;
            public C3NavigationStaticPathWorkspace Workspace;
            public NativeList<C3NavigationTopologyTrackPoint> TopologySpines;
            public NativeList<C3NavigationTopologyTrackPoint> SpineScratch;
            public NativeList<int> SourceZones;
            public NativeList<float2> Waypoints;
            public NativeArray<int> SpineStarts;
            public NativeArray<int> SpineLengths;
            public NativeArray<C3NavigationStaticPathStatus> SpineStatuses;
            public NativeArray<int> Summary;
            public NativeList<C3NavigationPathResult> Results;
            public NativeList<float2> ResultWaypoints;
            // Set by a writer of the state the batch reads; the slice ends
            // before its next unit.
            [NativeDisableUnsafePtrRestriction]
            public int* Stop;

            public void Execute()
            {
                ref C3NavigationMapBlob map = ref Map.Value;
                ref int nextUnit = ref UnsafeUtility.ArrayElementAsRef<int>(
                    NextUnit.GetUnsafePtr(), 0);
                while (!Stopped(Stop))
                {
                    int unit = System.Threading.Interlocked.Increment(
                        ref nextUnit) - 1;
                    if (unit >= Units.Length)
                    {
                        return;
                    }

                    int first = Units[unit].x;
                    int last = Units[unit].y;
                    int targetZoneIndex = Requests[first].TargetZoneIndex;
                    // Land and ships share the zone wave; each traversal
                    // traces its spines with its own profile.
                    RunGroup(ref map, first, last, targetZoneIndex,
                        C3NavigationTraversalKind.Land);
                    RunGroup(ref map, first, last, targetZoneIndex,
                        C3NavigationTraversalKind.Water);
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
                float2 minimum = request.Start;
                float2 maximum = request.Start;
                for (int waypointIndex = 0;
                     waypointIndex < Waypoints.Length;
                     waypointIndex++)
                {
                    minimum = math.min(minimum, Waypoints[waypointIndex]);
                    maximum = math.max(maximum, Waypoints[waypointIndex]);
                }

                Results.Add(new C3NavigationPathResult
                {
                    Entity = request.Entity,
                    Sequence = request.Sequence,
                    From = request.From,
                    Status = status,
                    Minimum = minimum,
                    Maximum = maximum,
                    FirstWaypoint = ResultWaypoints.Length,
                    WaypointCount = Waypoints.Length
                });
                ResultWaypoints.AddRange(Waypoints.AsArray());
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

        // Each destination zone's run of requests, cut into units of at most
        // the given size, the largest first: a slice that takes a large unit
        // last would finish long after the others.
        [BurstCompile]
        private unsafe struct BuildWorkUnitsJob : IJob
        {
            [NativeDisableUnsafePtrRestriction]
            public int* Stop;
            [ReadOnly]
            public NativeList<C3NavigationPathBatchRequest> Requests;
            public NativeList<int2> Units;
            public int MaximumRequestsPerUnit;

            public void Execute()
            {
                Units.Clear();
                if (Stopped(Stop)) return;
                for (int first = 0; first < Requests.Length;)
                {
                    int targetZoneIndex = Requests[first].TargetZoneIndex;
                    int last = first + 1;
                    while (last < Requests.Length &&
                           Requests[last].TargetZoneIndex == targetZoneIndex)
                    {
                        last++;
                    }

                    int pieces = (last - first - 1) / MaximumRequestsPerUnit + 1;
                    for (int piece = 0; piece < pieces; piece++)
                    {
                        Units.Add(new int2(
                            first + (last - first) * piece / pieces,
                            first + (last - first) * (piece + 1) / pieces));
                    }

                    first = last;
                }

                Units.Sort(new LargestFirst());
            }

            private struct LargestFirst : IComparer<int2>
            {
                public int Compare(int2 left, int2 right)
                {
                    int bySize = (right.y - right.x).CompareTo(left.y - left.x);
                    return bySize != 0 ? bySize : left.x.CompareTo(right.x);
                }
            }
        }

        // A stable counting sort: each destination zone's requests in a row,
        // in query order.
        [BurstCompile]
        private unsafe struct SortRequestsByTargetZoneJob : IJob
        {
            [NativeDisableUnsafePtrRestriction]
            public int* Stop;
            [ReadOnly]
            public NativeList<C3NavigationPathBatchRequest> Requests;
            public NativeList<C3NavigationPathBatchRequest> Sorted;
            public NativeArray<int> TargetZoneCounts;
            public NativeArray<int> TargetZoneOffsets;

            public void Execute()
            {
                if (Stopped(Stop))
                {
                    Sorted.Clear();
                    return;
                }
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

        // What one slice of a batch runs in: a path workspace, the scratch
        // of the destination groups it runs, and the routes it solved.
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
            public NativeList<C3NavigationPathResult> Results;
            public NativeList<float2> ResultWaypoints;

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
                Results = new NativeList<C3NavigationPathResult>(256, Allocator.Persistent);
                ResultWaypoints = new NativeList<float2>(1024, Allocator.Persistent);
            }

            public void Clear()
            {
                TopologySpines.Clear();
                SpineScratch.Clear();
                SourceZones.Clear();
                Waypoints.Clear();
                Results.Clear();
                ResultWaypoints.Clear();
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
                Results.Dispose();
                ResultWaypoints.Dispose();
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

        private struct C3NavigationPathGatheredRequest
        {
            public Entity Entity;
            public uint Sequence;
            public float2 Start;
            public float2 Destination;
            public C3NavigationTraversalKind Traversal;
        }

        private struct C3NavigationPathResult
        {
            public Entity Entity;
            public uint Sequence;
            public float2 From;
            public C3NavigationStaticPathStatus Status;
            public float2 Minimum;
            public float2 Maximum;
            public int FirstWaypoint;
            public int WaypointCount;
        }

        private readonly struct C3NavigationPathBatchRequest
        {
            public C3NavigationPathBatchRequest(
                Entity entity,
                uint sequence,
                float2 from,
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
                Sequence = sequence;
                From = from;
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

            public uint Sequence { get; }

            // Where the unit stood at the launch.
            public float2 From { get; }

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
