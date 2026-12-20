// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using C3Replication;

namespace C3Presentation
{
    internal struct C3CorpseRenderRotation : IComponentData
    {
        public quaternion Value;
        public uint Seed;
    }
    internal struct C3PresentationRenderEntity : IComponentData
    {
    }

    internal struct C3RenderPartLocalMatrix : IComponentData
    {
        public float4x4 Value;
    }

    // A rolling wheel. Its local matrix already carries the original's offset.
    internal struct C3RenderPartWheel : IComponentData
    {
        public float Radius;
    }

    // Signed distance a wheeled root has travelled along its facing,
    // accumulated from the rendered pose.
    internal struct C3WheelRoll : IComponentData
    {
        public float3 LastPosition;
        public float Distance;
    }

    internal struct C3ConstructionRenderVariant : IComponentData
    {
        public byte Value;
    }

    internal struct C3GatheringToolRenderVariant : IComponentData
    {
        public C3GatheringToolVariant Value;
    }

    internal struct C3RenderPartAnimation : IComponentData
    {
        public FixedList128Bytes<int2> Clips;
        public FixedList32Bytes<int2> WeaponDeathClips;
        public bool LoopsIndependently;
    }

    // Keeps the unit in visibility refreshes until it has finished leaving.
    internal struct C3MinePresentationState : IComponentData { }

    internal struct C3DestroyedRenderState : IComponentData
    {
        public byte Stage;
        // How far a sinking ship has gone under.
        public float Sink;
    }

    // A destroyed wall or gate piece is hidden at once and never rebound.
    internal struct C3HiddenWallCorpse : IComponentData
    {
    }

    // A gate's door or a ferry's ladder, its open and close clips (start
    // frame, frame count) and the state it last showed: 0 none yet, 1 closed,
    // 2 open.
    // A root with a door or ladder part. Binding one writes it, so the root
    // is visited once to show its current state; afterwards only a changed
    // gate or ferry is.
    internal struct C3OpeningRoot : IComponentData
    {
        public uint Bound;
    }

    internal struct C3OpeningPart : IComponentData
    {
        public int2 Open;
        public int2 Close;
        public byte Shown;
        // One frame of its clips at its own speed.
        public float FrameSeconds;
    }

    // A ship rocking on the water (its actor's transformation frame list):
    // frames Start..Start+Count of the shared list, played one per
    // FrameSeconds from Phase, turned about the hull's model origin. Value is
    // this frame's turn in root space.
    internal struct C3ShipRock : IComponentData
    {
        public int Start;
        public int Count;
        public float FrameSeconds;
        public float Phase;
        public float4x4 Model;
        public float4x4 Value;
    }

    // A ferry ladder's turn about its model X after its animation: lowered
    // onto the shore while moored. Angle is the full turn of the current
    // mooring, Value the turn shown now.
    internal struct C3RenderPartTilt : IComponentData
    {
        public float4x4 Value;
        public float Angle;
    }

    // Dead artillery drawn with its original <basename>_death model.
    internal struct C3ArtilleryWreckRenderState : IComponentData
    {
    }

    internal struct C3ObjectAnimationRuntime : IComponentData
    {
        public float4 Current;
        public float4 BlendSource;
        public float2 Transition;
        public FixedList128Bytes<int2> Clips;
        // death0..death2, empty where the model has none.
        public FixedList32Bytes<int2> WeaponDeathClips;
        public float IntervalSeconds;
        // The replica's state tag (C3RenderedAnimationKind).
        public byte RenderedKind;
        public byte BlendSourceKind;
        // The ACL state the unit plays (C3AnimationCycleState), its cycle, when that
        // started, and whether its transition steps still play.
        public byte State;
        public short Cycle;
        public float CycleStart;
        public byte Transitioning;
        // The walk's loop plays at the actor's interval (C3AnimationCycles.LoopsUnfactored).
        public byte Unfactored;
        // Its frame table is a skinned child's, its main model having no
        // skeleton: the timing counts the main's frames, so every part
        // plays its own clip (a ship's oars, not the hull's whole range).
        public byte ChildTable;
    }

    // Runs structural replica binding and refreshes before temporal sampling
    // starts parallel transform jobs so EntityManager structural changes
    // never stall on this frame's movement or separation work.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateBefore(typeof(C3ClientTemporalSamplingSystem))]
    internal partial class C3ReplicaBindingSystem : SystemBase
    {
        private C3ReplicaEntitiesGraphicsSystem? renderer;

        internal void Configure(C3ReplicaEntitiesGraphicsSystem sourceRenderer) => renderer = sourceRenderer;

        protected override void OnUpdate() => renderer?.RunStructuralPrep();
    }

    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateBefore(typeof(UpdatePresentationSystemGroup))]
    [UpdateBefore(typeof(C3SelectionSystem))]
    // Animation follows the combat and activity state sampled at this
    // frame's view tick, as the combat effects do; grounding follows
    // micro-collision so render parts receive this frame's separated pose.
    [UpdateAfter(typeof(C3ClientTemporalSamplingSystem))]
    [UpdateAfter(typeof(C3ClientMicroCollisionSystem))]
    internal partial class C3ReplicaEntitiesGraphicsSystem : SystemBase
    {
        private const int MinimumBlendFrames = 6;
        private const int MaximumBlendFrames = 8;
        private static readonly ProfilerMarker BindingMarker = new("C3.Presentation.Replicas.Bind");
        private static readonly ProfilerMarker AnimationUpdateMarker =
            new("C3.Presentation.Animation.Update");
        private static readonly ProfilerMarker AnimationRefreshMarker =
            new("C3.Presentation.Animation.Refresh");
        private static readonly ProfilerMarker VisualGroundMarker =
            new("C3.Presentation.VisualGround");
        private static readonly ProfilerCounterValue<int> AnimationRootsVisited =
            new(
                ProfilerCategory.Scripts,
                "C3 Presentation Animation Roots Visited",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> AnimationRootsUpdated =
            new(
                ProfilerCategory.Scripts,
                "C3 Presentation Animation Roots Updated",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> AnimationRootsDeferred =
            new(
                ProfilerCategory.Scripts,
                "C3 Presentation Animation Roots Deferred",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);

        private EntityQuery unboundReplicas;

        // Every replica is drawn: none waits for its rendering.
        internal bool AllBound => unboundReplicas.IsEmpty;
        private EntityQuery boundReplicas;
        private EntityQuery orphanedConstructionDecals;
        private EntityQuery animatedReplicas;
        private EntityQuery gameplayCatalogs;
        private EntityQuery changedSurfaceResourceVisuals;
        private EntityQuery changedFieldVisuals;
        private EntityQuery changedOwnerVisuals;
        private EntityQuery changedBuildingLives;
        private EntityQuery openingGates;
        private float openingClock = float.NaN;
        private bool openingClockStands;

        // This world's animation clock, set each frame (C3AnimationClock).
        internal float AnimationSeconds { get; private set; }

        // The native mesh copies selection picks in this world run on.
        internal C3PickMeshes.Resident? Picks => catalog?.Picks;
        private EntityQuery openingFerries;
        private EntityQuery transportRampWalkers;
        private EntityQuery destroyedVisuals;
        private readonly List<Entity> staleRenderParts = new();
        // Corpses bound before the replica clock places their death.
        private readonly List<Entity> unsynchronizedCorpses = new();
        private readonly List<Entity> retriedCorpses = new();
        private Entity dirtyQueue;
        private readonly Dictionary<C3ReplicaRenderTemplate, List<Entity>> bindBatches = new();
        // A bind's measured cost, which sizes a batch to the time left and
        // the play budget to the backlog.
        private double bindMillisecondsPerReplica = 0.02d;
        internal C3ReplicaRenderCatalog? catalog;
        private C3ReplicaRenderBinder? binder;
        private C3ControlSet interfaceControls;
        private C3ClientSession? client;
        internal C3GroundProjection? ground;
        private NativeArray<float> groundHeights;
        private NativeList<Entity> visibilityChanges;
        private C3CombatDueQueue animationBoundaries;
        private NativeHashMap<Entity, ulong> nextAnimationBoundary;
        // Roots whose parts take a new animation state, written by one job.
        private NativeList<PartAnimationWrite> partWrites;
        private NativeHashMap<Entity, int> partWriteIndex;
        private bool updating;
        // Moored ferries' ladders by ferry entity id, the ladder parts still
        // lowering or rising.
        private NativeHashMap<ulong, Entity> ladders;
        private readonly List<Entity> movingLadders = new();
        // Every rocking ship's frames, each ship type's once.
        private NativeList<quaternion> rockFrames;
        private readonly Dictionary<string, int2> rockRanges = new(StringComparer.OrdinalIgnoreCase);
        private EntityQuery rockingShips;
        private EntityQuery shipBuilds;
        private readonly Dictionary<Entity, (GameObject? Dummy, C3ShipUnderConstruction Shown)> shipDummies = new();
        private readonly List<Entity> staleShipDummies = new();
        private EntityQuery buildings;
        private readonly Dictionary<Entity, Buoy> portBuoys = new();
        private readonly List<Entity> stalePortBuoys = new();
        private readonly List<Buoy> placementBuoys = new();
        private int placementBuoysFrame;
        private EntityQuery localPlayers;
        private EntityQuery replicaClocks;
        private EntityQuery navigationMaps;
        internal bool presentationActive;
        private bool animationRefreshRequired;
        private bool structuralPrepDone;
        // The client performance log's breakdown of this frame's update.
        private C3SystemTimings? sections;
        private long playableTicks, partsTicks;
        private int boundRoots, updatedRoots;

        private long SectionStart() => sections != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        // Ends a part started at `started`; returns the start of the next.
        private long Section(string name, long started, int items = 0)
        {
            if (sections == null) return 0;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            sections.AddSection(name, now - started, items);
            return now;
        }

        private C3ReplicaRenderCatalog Catalog => catalog ??
            throw new InvalidOperationException(
                "The replica render catalog is not configured.");

        private C3ReplicaRenderBinder Binder => binder ??
            throw new InvalidOperationException(
                "The replica render binder is not configured.");

        private C3GroundProjection Ground => ground ??
            throw new InvalidOperationException(
                "The ground projection is not configured.");

        // The player this client joined as (C3LocalPlayer); replicas bind
        // only after the join, so it is known whenever a replica exists.
        private C3LocalPlayer LocalPlayer =>
            localPlayers.TryGetSingleton(out C3LocalPlayer local) ? local : default;

        // A terrain patch: the ground replicas stand on changes, and every
        // root over it re-grounds on the next transform pass.
        // New water (its terrain replaced: C3CombatTerrainWaterBuilder):
        // floating scenery stands again (C3CombatMath.StandHeight), and so
        // does a body lying on the water.
        private BlobAssetReference<C3CombatTerrainBlob> watered;

        private void WaterPatched()
        {
            foreach (var dummy in shipDummies.Values) C3GeneratedObject.Destroy(dummy.Dummy);
            shipDummies.Clear();
            using EntityQuery roots = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3EntitiesGraphicsBinding, C3PresentationTransformDirty, LocalTransform>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(EntityManager);
            using NativeArray<Entity> entities = roots.ToEntityArray(Allocator.Temp);
            foreach (Entity root in entities)
                if (EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(root).Floats ||
                    EntityManager.HasComponent<C3LifeState>(root) &&
                    !EntityManager.GetComponentData<C3LifeState>(root).IsAlive &&
                    EntityManager.HasComponent<C3UnitNavigationTraversal>(root) &&
                    EntityManager.GetComponentData<C3UnitNavigationTraversal>(root).Kind == C3NavigationTraversalKind.Land)
                    C3PresentationDirtyQueueCommands.EnqueueTransform(World, EntityManager, root);
        }

        internal void TerrainPatched(in C3TerrainPatch patch)
        {
            if (!groundHeights.IsCreated || ground == null) return;
            EntityManager.CompleteAllTrackedJobs();
            C3Terrain.C3Heightmap heightmap = ground.Heightmap;
            for (int x = 0; x < patch.Vertices.x; x++)
                for (int z = 0; z < patch.Vertices.y; z++)
                    groundHeights[(patch.Vertex.x + x) * (heightmap.Height + 1) + patch.Vertex.y + z] =
                        patch.Heights[x * patch.Vertices.y + z];
            float2 low = (float2)patch.Vertex - new float2(heightmap.Width, heightmap.Height) * 0.5f;
            float2 high = low + patch.Vertices;
            using EntityQuery roots = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3PresentationTransformDirty, LocalTransform>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(EntityManager);
            using NativeArray<Entity> entities = roots.ToEntityArray(Allocator.Temp);
            using EntityQuery terrains = EntityManager.CreateEntityQuery(typeof(C3CombatTerrain));
            using EntityQuery catalogs = EntityManager.CreateEntityQuery(typeof(C3NationUnitCatalogReference));
            C3CombatTerrain combatTerrain = terrains.GetSingleton<C3CombatTerrain>();
            C3NationUnitCatalogReference countryUnits = catalogs.GetSingleton<C3NationUnitCatalogReference>();
            foreach (Entity root in entities)
            {
                float2 at = EntityManager.GetComponentData<LocalTransform>(root).Position.xz;
                if (math.all(at >= low - 1f & at <= high + 1f))
                {
                    if (EntityManager.HasComponent<WorldEntityType>(root) && EntityManager.HasComponent<C3NationUnitIndex>(root) &&
                        EntityManager.HasComponent<C3EntitiesGraphicsBinding>(root) &&
                        C3TerrainPatching.GroundedActor(EntityManager, root, ref countryUnits.Blob.Value))
                    {
                        C3EntitiesGraphicsBinding binding = EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(root);
                        binding.InitialGroundHeight = C3ConstructionPlacement.TerrainHeight(ref combatTerrain.Blob.Value, at);
                        EntityManager.SetComponentData(root, binding);
                    }
                    C3PresentationDirtyQueueCommands.EnqueueTransform(World, EntityManager, root);
                }
            }
        }

        public void Configure(
            C3ReplicaRenderCatalog sourceCatalog,
            C3ClientSession sourceClient,
            C3GroundProjection sourceGround)
        {
            catalog = sourceCatalog;
            client = sourceClient;
            ground = sourceGround;
            if (groundHeights.IsCreated)
            {
                groundHeights.Dispose();
            }

            groundHeights = new NativeArray<float>(
                sourceGround.Heightmap.HeightSamples,
                Allocator.Persistent);
            binder?.DestroyPrototypes();
            binder = new C3ReplicaRenderBinder(
                World,
                EntityManager,
                sourceGround);
            C3CommandPredictionSystem? predictions = World.GetExistingSystemManaged<C3CommandPredictionSystem>();
            if (predictions != null)
                predictions.IsPresented = entity => EntityManager.HasComponent<C3EntitiesGraphicsBinding>(entity);
        }

        // at: where the ghost stands (Unity metres), whose ground's season it takes.
        public C3ReplicaRenderTemplate? RequestPlacementPreview(
            C3ConstructionDefinition definition, Vector3? at = null)
        {
            return client?.Bootstrap is C3ReplicaBootstrap bootstrap
                ? Catalog.RequestPlacementPreview(definition, LocalPlayer.PrimarySlot, bootstrap, at)
                : null;
        }

        // A fully grown field, for a mill's placement ghost.
        internal C3ReplicaRenderTemplate? GrownFieldPreview => catalog?.GrownField;

        public C3ReplicaRenderTemplate? RequestPlacementPreview(ContentKey content, WorldObjectKind kind = WorldObjectKind.Building,
            Vector3? at = null)
        {
            return client?.Bootstrap is C3ReplicaBootstrap bootstrap
                ? Catalog.RequestPlacementPreview(content, LocalPlayer.PrimarySlot, bootstrap, kind, at: at)
                : null;
        }

        // The placement ghost's model, for a palette picture: it waits for
        // everything the world draws.
        public C3ReplicaRenderTemplate? RequestPicture(ContentKey content, WorldObjectKind kind)
        {
            return client?.Bootstrap is C3ReplicaBootstrap bootstrap
                ? Catalog.RequestPlacementPreview(content, LocalPlayer.PrimarySlot, bootstrap, kind, C3TemplatePriority.Picture)
                : null;
        }

        internal bool PrepareCaptureContent(ContentKey content, WorldObjectKind kind,
            PlayerSlotId owner, bool selectable, byte deathStage = 0) =>
            client?.Bootstrap is C3ReplicaBootstrap bootstrap &&
            Catalog.PrepareCaptureContent(content, kind, owner, selectable, bootstrap, deathStage);

        public void SetPresentationActive(bool value)
        {
            if (value == presentationActive) return;
            if (value)
            {
                animationRefreshRequired = true;
            }

            presentationActive = value;
            if (!value)
            {
                foreach (Buoy buoy in portBuoys.Values) buoy.Root?.SetActive(false);
                foreach (Buoy buoy in placementBuoys) buoy.Root?.SetActive(false);
            }

            binder?.SetConstructionDecalsActive(value);
            SetRenderPartsEnabled(value);
        }

        private void RemoveAndDestroyBinding(C3ReplicaRenderBinder renderBinder, Entity root,
            bool keepConstructionDecal = false)
        {
            staleRenderParts.Clear();
            renderBinder.RemoveBinding(root, staleRenderParts, keepConstructionDecal);
            foreach (Entity renderPart in staleRenderParts)
                if (EntityManager.Exists(renderPart)) EntityManager.DestroyEntity(renderPart);
        }

        public void DestroyPresentationEntities()
        {
            if (!World.IsCreated)
            {
                return;
            }

            EntityManager.CompleteAllTrackedJobs();
            C3PresentationDirtyQueueCommands.Clear(World, EntityManager);
            if (binder is not C3ReplicaRenderBinder renderBinder)
            {
                return;
            }

            using NativeArray<Entity> roots = boundReplicas.ToEntityArray(
                Allocator.Temp);
            foreach (Entity root in roots) RemoveAndDestroyBinding(renderBinder, root);

            renderBinder.DestroyPrototypes();
        }

        public bool PrepareInitialReplicas(
            C3ReplicaBootstrap bootstrap,
            double maximumMilliseconds)
        {
            if (bootstrap == null || catalog is not C3ReplicaRenderCatalog ||
                binder is not C3ReplicaRenderBinder)
            {
                return false;
            }

            if (client?.World.GetExistingSystemManaged<
                    C3ClientReplicationReceiveSystem>()?.IsReady != true)
            {
                return false;
            }

            if (!placementPreviewsRequested) placementPreviewsRequested = PreparePlacementPreviews(bootstrap);

            bool visitedAll = BindNewReplicas(bootstrap, maximumMilliseconds);
            // Read before the next preparation starts: a template that finished
            // earlier has already been bound by the pass above.
            bool preparing = !Catalog.RequestsIdle;
            // Every replica known at join needs its visual before presentation
            // activates. Start their preparation while loading waits for them.
            Catalog.UpdateRequests(maximumMilliseconds);
            if (!visitedAll) return false;
            // A joining replica only receives the map objects that are still
            // alive. Wait for those, not for the original map object count.
            using NativeArray<WorldEntityIdentity> unbound = unboundReplicas
                .ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            foreach (WorldEntityIdentity identity in unbound)
            {
                if (Catalog.IsInitial(identity.Id))
                {
                    return false;
                }
            }

            // With no preparation left, what stays unbound has no visual to
            // wait for. The placement ghosts are waited for too.
            return (unbound.Length == 0 || !preparing) && Catalog.RequestsIdle;
        }

        private bool placementPreviewsRequested;

        // The ghosts of every building of the local player's nation, once
        // the local player is known.
        private bool PreparePlacementPreviews(C3ReplicaBootstrap bootstrap)
        {
            PlayerSlotId owner = LocalPlayer.PrimarySlot;
            string? nation = null;
            foreach (WorldParticipant participant in bootstrap.Blueprint.Participants)
                if (participant.SlotId == owner) nation = participant.CountrySid;
            if (nation == null) return false;
            Catalog.PreparePlacementPreviews(
                C3WorldCatalogAccess.Get(EntityManager).Construction.Definitions
                    .Where(building => building.Id.NationSid.ToString() == nation).ToArray(),
                owner, bootstrap);
            return true;
        }

        protected override void OnCreate()
        {
            localPlayers = GetEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
            replicaClocks = GetEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
            navigationMaps = GetEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            transportRampWalkers = GetEntityQuery(typeof(C3TransportRampWalker),
                typeof(C3EntitiesGraphicsBinding), typeof(LocalTransform));
            visibilityChanges = new NativeList<Entity>(Allocator.Persistent);
            animationBoundaries = new C3CombatDueQueue(Allocator.Persistent);
            nextAnimationBoundary = new NativeHashMap<Entity, ulong>(1024, Allocator.Persistent);
            partWrites = new NativeList<PartAnimationWrite>(256, Allocator.Persistent);
            partWriteIndex = new NativeHashMap<Entity, int>(256, Allocator.Persistent);
            ladders = new NativeHashMap<ulong, Entity>(4, Allocator.Persistent);
            rockFrames = new NativeList<quaternion>(Allocator.Persistent);
            shipBuilds = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ShipUnderConstruction, WorldEntityOwner, LocalTransform>()
                .Build(this);
            buildings = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ConstructionSite, C3NationUnitIndex, WorldEntityOwner, LocalTransform>()
                .Build(this);
            buildings.SetChangedVersionFilter(ComponentType.ReadOnly<C3ConstructionSite>());
            rockingShips = new EntityQueryBuilder(Allocator.Temp)
                .WithAllRW<C3ShipRock>()
                .WithAll<C3EntitiesGraphicsBinding>()
                .Build(this);
            gameplayCatalogs = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            unboundReplicas = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldContentReference,
                    WorldEntityType, LocalTransform>()
                .WithNone<C3EntitiesGraphicsBinding, C3HiddenWallCorpse>()
                .Build(this);
            orphanedConstructionDecals = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ConstructionDecalOwner>()
                .WithNone<WorldEntityIdentity>()
                .Build(this);
            boundReplicas = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3EntitiesGraphicsBinding, LocalTransform>()
                .Build(this);
            animatedReplicas = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ObjectAnimationRuntime, C3AnimationStateDirty>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            changedSurfaceResourceVisuals = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3EntitiesGraphicsBinding, C3SurfaceResource,
                    C3SurfaceResourceVisualDirty>()
                .Build(this);
            // Only chunks where the applier raised a flag since the last
            // pass: the forest's chunks are not scanned every frame.
            changedSurfaceResourceVisuals.SetChangedVersionFilter(
                ComponentType.ReadOnly<C3SurfaceResourceVisualDirty>());
            changedFieldVisuals = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3EntitiesGraphicsBinding, C3FieldGrowth,
                    C3FieldVisualDirty>()
                .Build(this);
            changedOwnerVisuals = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3EntitiesGraphicsBinding, C3OwnerVisualDirty>()
                .Build(this);
            changedBuildingLives = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<C3EntitiesGraphicsBinding>(),
                    ComponentType.ReadOnly<WorldEntityType>(),
                    ComponentType.ReadOnly<C3LifeState>()
                }
            });
            changedBuildingLives.SetChangedVersionFilter(
                ComponentType.ReadOnly<C3LifeState>());
            openingGates = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3OpeningRoot, C3Gate, LinkedEntityGroup>()
                .Build(this);
            openingGates.SetChangedVersionFilter(new[]
                { ComponentType.ReadOnly<C3Gate>(), ComponentType.ReadOnly<C3OpeningRoot>() });
            openingFerries = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3OpeningRoot, C3ReplicatedUnitActivityStep, C3LifeState, LinkedEntityGroup>()
                .Build(this);
            // A ferry that dies is unmoored with it, so its activity changes.
            openingFerries.SetChangedVersionFilter(new[]
                { ComponentType.ReadOnly<C3ReplicatedUnitActivityStep>(), ComponentType.ReadOnly<C3OpeningRoot>() });
            destroyedVisuals = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3EntitiesGraphicsBinding, C3DestroyedRenderState,
                    C3LifeState>()
                .Build(this);
            dirtyQueue = EntityManager.CreateEntity(
                typeof(C3PresentationDirtyQueue));
            EntityManager.AddBuffer<C3PresentationAnimationDirtyEntity>(
                dirtyQueue);
            EntityManager.AddBuffer<C3PresentationTransformDirtyEntity>(
                dirtyQueue);
        }

        protected override void OnDestroy()
        {
            EntityManager.CompleteAllTrackedJobs();
            visibilityChanges.Dispose();
            animationBoundaries.Dispose();
            nextAnimationBoundary.Dispose();
            partWrites.Dispose();
            partWriteIndex.Dispose();
            ladders.Dispose();
            rockFrames.Dispose();
            foreach (var dummy in shipDummies.Values) C3GeneratedObject.Destroy(dummy.Dummy);
            shipDummies.Clear();
            foreach (Buoy buoy in portBuoys.Values) C3GeneratedObject.Destroy(buoy.Root);
            portBuoys.Clear();
            foreach (Buoy buoy in placementBuoys) C3GeneratedObject.Destroy(buoy.Root);
            placementBuoys.Clear();
            if (groundHeights.IsCreated)
            {
                groundHeights.Dispose();
            }

            if (World.IsCreated && EntityManager.Exists(dirtyQueue))
            {
                EntityManager.DestroyEntity(dirtyQueue);
            }

            dirtyQueue = Entity.Null;
        }

        internal void RunStructuralPrep()
        {
            structuralPrepDone = true;
            C3ReplicaClock presented = replicaClocks.TryGetSingleton(out C3ReplicaClock clock) ? clock : default;
            AnimationSeconds = (float)(presented.IsSynchronized != 0
                ? presented.PresentedSeconds
                : World.Time.ElapsedTime);
            C3AnimationClock.Publish(AnimationSeconds);
            if (binder is not C3ReplicaRenderBinder renderBinder)
            {
                return;
            }

            sections = C3SystemTimings.Collecting(World);
            long part = SectionStart();
            if (!orphanedConstructionDecals.IsEmptyIgnoreFilter)
                renderBinder.ReleaseOrphanedConstructionDecals(orphanedConstructionDecals);
            part = Section("Prep.OrphanDecals", part);

            if (!presentationActive || catalog == null ||
                client?.Bootstrap is not C3ReplicaBootstrap bootstrap)
            {
                return;
            }

            Catalog.Clock = presented;
            RefreshSurfaceResourceVisuals(renderBinder);
            part = Section("Prep.SurfaceResources", part);
            RefreshFieldVisuals(renderBinder);
            part = Section("Prep.Fields", part);
            RefreshOwnerVisuals(renderBinder, bootstrap);
            part = Section("Prep.Owners", part);
            RefreshSeasonVisuals(renderBinder, bootstrap);
            part = Section("Prep.Seasons", part);
            RefreshBuildingDeathVisuals(renderBinder, bootstrap);
            part = Section("Prep.BuildingDeaths", part);
            RetryUnsynchronizedCorpses(renderBinder);
            part = Section("Prep.Corpses", part);
            RefreshDestroyedStages(renderBinder, bootstrap);
            part = Section("Prep.DestroyedStages", part);
            boundRoots = 0;
            BindNewReplicas(
                bootstrap,
                C3DynamicTemplateQueue.FrameBudgetMilliseconds);
            part = Section("Prep.Bind", part, boundRoots);
            Catalog.UpdateRequests();
            part = Section("Prep.TemplateRequests", part);
            UpdateShipDummies(bootstrap);
            part = Section("Prep.ShipDummies", part);
            UpdatePortBuoys(bootstrap);
            Section("Prep.Buoys", part);
        }

        protected override void OnUpdate()
        {
            if (!structuralPrepDone)
            {
                RunStructuralPrep();
            }

            structuralPrepDone = false;

            // A world without a synchronised replica clock (previews, a client
            // still joining) animates on its own time.
            AnimationSeconds = (float)(replicaClocks.TryGetSingleton(out C3ReplicaClock presented) && presented.IsSynchronized != 0
                ? presented.PresentedSeconds
                : SystemAPI.Time.ElapsedTime);
            C3AnimationClock.Publish(AnimationSeconds);
            if (binder is not C3ReplicaRenderBinder renderBinder)
            {
                return;
            }

            if (!presentationActive || catalog == null ||
                client?.Bootstrap is not C3ReplicaBootstrap)
            {
                return;
            }

            sections = C3SystemTimings.Collecting(World);
            long started = SectionStart();
            long part = started;
            Catalog.Clock = presented;
            RefreshInterfaceOwners();
            part = Section("Gfx.InterfaceOwners", part);
            UpdateVisualGround(renderBinder);
            JobHandle.ScheduleBatchedJobs();
            part = SectionStart();
            updating = true;
            try
            {
                UpdateAnimations();
            }
            finally
            {
                updating = false;
            }
            part = Section("Gfx.Anim", part);
            UpdateOpeningParts();
            part = Section("Gfx.OpeningParts", part);
            // Last: nothing after it on the main thread touches the parts.
            int written = partWrites.Length;
            ScheduleAnimationParts(true);
            part = Section("Gfx.ScheduleAnimParts", part, written);
            Section("Gfx.Update", started);
        }

        // A gate's door plays open or close once at four times its actor
        // speed (the original sets interval factor 4, a speed multiplier as
        // for walkintervalfactor and the sky clock's IntervalFactor). A
        // ferry's ladder plays open as it moors and close as it casts off at
        // its own speed. A part that comes into view rests in its root's
        // state. A toggle mid-animation restarts from the other clip's first
        // frame, as the original resets the blend and switches clips. While
        // the clock stands (a paused match, the editor's Edit) no clip plays,
        // so a toggle rests in its new state at once.
        private void UpdateOpeningParts()
        {
            openingClockStands = AnimationSeconds == openingClock;
            openingClock = AnimationSeconds;
            UpdateOpeningParts(openingGates);
            UpdateOpeningParts(openingFerries);
        }

        // Only roots whose gate or activity changed this frame (a
        // chunk-level filter), so idle gates and ferries cost nothing.
        private void UpdateOpeningParts(EntityQuery roots)
        {
            if (roots.IsEmpty) return;
            using NativeArray<Entity> changed = roots.ToEntityArray(Allocator.Temp);
            float now = AnimationSeconds;
            foreach (Entity root in changed)
            {
                foreach (LinkedEntityGroup member in EntityManager.GetBuffer<LinkedEntityGroup>(root, isReadOnly: true))
                {
                    if (EntityManager.HasComponent<C3OpeningPart>(member.Value))
                        UpdateOpeningPart(member.Value, root, now);
                }
            }
        }

        private void UpdateOpeningPart(Entity opening, Entity root, float now)
        {
            C3OpeningPart part = EntityManager.GetComponentData<C3OpeningPart>(opening);
            bool gate = EntityManager.HasComponent<C3Gate>(root);
            bool open = gate
                ? EntityManager.GetComponentData<C3Gate>(root).Open
                : EntityManager.HasComponent<C3ReplicatedUnitActivityStep>(root) &&
                    EntityManager.GetComponentData<C3ReplicatedUnitActivityStep>(root).LadderOpen != 0 &&
                    EntityManager.GetComponentData<C3LifeState>(root).IsAlive;
            byte shown = open ? (byte)2 : (byte)1;
            if (part.Shown == shown) return;
            int2 clip = open ? part.Open : part.Close;
            float start = part.Shown == 0 || openingClockStands ? now - 1e6f : now;
            float4 state = new(start, clip.x, gate ? -4f : -1f, clip.y);
            EntityManager.SetComponentData(opening, new C3AnimationState { Value = state });
            EntityManager.SetComponentData(opening, new C3AnimationBlendSource { Value = state });
            EntityManager.SetComponentData(opening, new C3AnimationTransition { Value = float4.zero });
            part.Shown = shown;
            EntityManager.SetComponentData(opening, part);
            if (EntityManager.HasComponent<C3RenderPartTilt>(opening) && !movingLadders.Contains(opening))
                movingLadders.Add(opening);
        }

        // A player whose match is over commands nothing from then on
        // (C3MatchPlayersClient): none of the replicas is its own any more.
        private void RefreshInterfaceOwners()
        {
            C3ControlSet controls = LocalPlayer.Controls;
            if (controls.Equals(interfaceControls))
            {
                return;
            }

            interfaceControls = controls;
            foreach ((RefRW<C3Owner> owner, RefRO<WorldEntityOwner> slot) in
                     SystemAPI.Query<RefRW<C3Owner>, RefRO<WorldEntityOwner>>())
            {
                owner.ValueRW.PlayerIndex = controls.Contains(slot.ValueRO.SlotId) ? 0 : 1;
            }
        }

        private void RefreshSurfaceResourceVisuals(
            C3ReplicaRenderBinder renderBinder)
        {

            using NativeArray<Entity> roots = changedSurfaceResourceVisuals
                .ToEntityArray(Allocator.Temp);
            foreach (Entity root in roots)
            {
                RemoveAndDestroyBinding(renderBinder, root);

                EntityManager.SetComponentEnabled<C3SurfaceResourceVisualDirty>(
                    root,
                    false);
            }
        }

        private void RefreshFieldVisuals(C3ReplicaRenderBinder renderBinder)
        {
            using NativeArray<Entity> roots = changedFieldVisuals.ToEntityArray(
                Allocator.Temp);
            foreach (Entity root in roots)
            {
                RemoveAndDestroyBinding(renderBinder, root);

                EntityManager.SetComponentEnabled<C3FieldVisualDirty>(
                    root,
                    false);
            }
        }

        // Replicas drawn in another season than their ground's (the catalog's
        // Provisional): each binds again once its season's template is ready.
        private void RefreshSeasonVisuals(C3ReplicaRenderBinder renderBinder, C3ReplicaBootstrap bootstrap)
        {
            if (Catalog.Provisional.Count == 0) return;
            seasonChecks.Clear();
            seasonChecks.AddRange(Catalog.Provisional);
            foreach (Entity root in seasonChecks)
            {
                if (!EntityManager.Exists(root) || !EntityManager.HasComponent<C3EntitiesGraphicsBinding>(root))
                {
                    Catalog.Provisional.Remove(root);
                    seasonTries.Remove(root);
                    continue;
                }
                if (Catalog.Resolve(EntityManager, root, bootstrap) != null && !Catalog.Provisional.Contains(root))
                {
                    RemoveAndDestroyBinding(renderBinder, root);
                    seasonTries.Remove(root);
                    continue;
                }
                // Its season's template is still preparing, or failed: it
                // keeps the one it has, checked again for a while. The wait
                // is in seconds: a stroke queues many templates, and at a
                // high frame rate a count of frames ran out before they were
                // ready, leaving trees in the old season for good.
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (!seasonTries.TryGetValue(root, out float since)) seasonTries[root] = since = now;
                if (now - since > SeasonWaitSeconds)
                {
                    Catalog.Provisional.Remove(root);
                    seasonTries.Remove(root);
                    continue;
                }
                Catalog.Provisional.Add(root);
            }
        }

        private readonly List<Entity> seasonChecks = new();
        private readonly Dictionary<Entity, float> seasonTries = new();
        // How long a replica waits for its season's template before it keeps the one it has.
        private const float SeasonWaitSeconds = 120f;

        // The ground's season changed over a rectangle (Unity metres): what
        // stands on it is drawn in its new season once that is prepared.
        internal void SeasonsPatched(float2 low, float2 high)
        {
            using NativeArray<Entity> roots = boundReplicas.ToEntityArray(Allocator.Temp);
            foreach (Entity root in roots)
            {
                float2 at = EntityManager.GetComponentData<LocalTransform>(root).Position.xz;
                if (math.all(at >= low & at <= high)) Catalog.Provisional.Add(root);
            }
        }

        private void RefreshOwnerVisuals(C3ReplicaRenderBinder renderBinder, C3ReplicaBootstrap bootstrap)
        {
            using NativeArray<Entity> roots = changedOwnerVisuals
                .ToEntityArray(Allocator.Temp);
            foreach (Entity root in roots)
            {
                if (EntityManager.HasComponent<C3Owner>(root))
                    EntityManager.SetComponentData(root, new C3Owner
                    {
                        PlayerIndex = LocalPlayer.Controls.Contains(
                            EntityManager.GetComponentData<WorldEntityOwner>(root).SlotId) ? 0 : 1
                    });
                // A building that changed hands and fell at once (a seek past
                // both) still draws its standing parts: the death refresh
                // rebinds it as a ruin, which then takes the owner's materials.
                if (!EntityManager.HasComponent<C3DestroyedRenderState>(root) &&
                    Catalog.TryGetDestroyedStage(EntityManager, root, bootstrap, out _))
                    continue;
                // Keep drawing while the new owner's materials are prepared.
                C3ReplicaRenderTemplate? template = Catalog.Resolve(EntityManager, root, bootstrap);
                if (template == null) continue;
                // Another shape binds anew below, as a season's model does:
                // a throw here would stop every later binding, walls included.
                if (!renderBinder.RefreshOwnerMaterials(root, template))
                    RemoveAndDestroyBinding(renderBinder, root);
                EntityManager.SetComponentEnabled<C3OwnerVisualDirty>(
                    root,
                    false);
            }
        }

        private void RefreshBuildingDeathVisuals(
            C3ReplicaRenderBinder renderBinder,
            C3ReplicaBootstrap bootstrap)
        {
            using NativeArray<Entity> roots = changedBuildingLives.ToEntityArray(
                Allocator.Temp);
            foreach (Entity root in roots)
            {
                if (Catalog.IsArtilleryWreck(EntityManager, root) &&
                    !EntityManager.HasComponent<C3ArtilleryWreckRenderState>(root))
                {
                    // Rebind; the catalog resolves the wreck template.
                    RemoveAndDestroyBinding(renderBinder, root);

                    continue;
                }

                ApplyCorpseStages(renderBinder, root);
                if (EntityManager.GetComponentData<WorldEntityType>(root).Kind ==
                        WorldObjectKind.Building &&
                    !EntityManager.GetComponentData<C3LifeState>(root).IsAlive &&
                    Catalog.IsWall(EntityManager, root))
                {
                    RemoveAndDestroyBinding(renderBinder, root);

                    EntityManager.AddComponent<C3HiddenWallCorpse>(root);
                    continue;
                }

                if (EntityManager.GetComponentData<C3LifeState>(root).IsAlive ||
                    !Catalog.TryGetDestroyedStage(
                        EntityManager,
                        root,
                        bootstrap,
                        out byte stage))
                {
                    continue;
                }

                RemoveAndDestroyBinding(renderBinder, root, keepConstructionDecal: true);

                if (EntityManager.HasComponent<C3DestroyedRenderState>(
                        root))
                {
                    EntityManager.SetComponentData(
                        root,
                        new C3DestroyedRenderState { Stage = stage });
                }
                else
                {
                    EntityManager.AddComponentData(
                        root,
                        new C3DestroyedRenderState { Stage = stage });
                }
            }
        }

        private void RefreshDestroyedStages(
            C3ReplicaRenderBinder renderBinder,
            C3ReplicaBootstrap bootstrap)
        {
            using NativeArray<Entity> roots = destroyedVisuals
                .ToEntityArray(Allocator.Temp);
            foreach (Entity root in roots)
            {
                if (!Catalog.TryGetDestroyedStage(
                        EntityManager,
                        root,
                        bootstrap,
                        out byte stage))
                {
                    EntityManager.RemoveComponent<C3DestroyedRenderState>(
                        root);
                    continue;
                }

                C3DestroyedRenderState current = EntityManager
                    .GetComponentData<C3DestroyedRenderState>(root);
                float sink = Catalog.IsShip(EntityManager, root) ? ShipSink(root) : 0f;
                if (sink != current.Sink)
                {
                    current.Sink = sink;
                    EntityManager.SetComponentData(root, current);
                    C3PresentationDirtyQueueCommands.EnqueueTransform(World, EntityManager, root);
                }

                if (current.Stage == stage)
                {
                    continue;
                }

                RemoveAndDestroyBinding(renderBinder, root, keepConstructionDecal: true);

                current.Stage = stage;
                EntityManager.SetComponentData(root, current);
            }
        }

        private float ShipSink(Entity root)
        {
            if (!replicaClocks.TryGetSingleton(out C3ReplicaClock clock)) return 0f;
            if (clock.IsSynchronized == 0 || clock.TicksPerSecond == 0) return 0f;
            double seconds = (clock.PresentedTick - EntityManager.GetComponentData<C3LifeState>(root).DeathTick) /
                clock.TicksPerSecond;
            if (gameplayCatalogs.CalculateEntityCount() != 1) return 0f;
            return C3CorpseStages.Of(C3CorpseProfile.Ship, 0,
                gameplayCatalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value.Death).Sink((float)seconds);
        }

        private void RetryUnsynchronizedCorpses(C3ReplicaRenderBinder renderBinder)
        {
            if (unsynchronizedCorpses.Count == 0)
            {
                return;
            }

            retriedCorpses.Clear();
            retriedCorpses.AddRange(unsynchronizedCorpses);
            unsynchronizedCorpses.Clear();
            foreach (Entity root in retriedCorpses)
            {
                if (EntityManager.Exists(root) && EntityManager.HasComponent<C3EntitiesGraphicsBinding>(root))
                {
                    ApplyCorpseStages(renderBinder, root);
                }
            }
        }

        // A land corpse's fades and sink run in the shader against the
        // animation clock, so nothing touches it again until it despawns.
        private void ApplyCorpseStages(C3ReplicaRenderBinder renderBinder, Entity root)
        {
            if (!EntityManager.HasComponent<C3LifeState>(root) ||
                !EntityManager.HasComponent<C3NationUnitIndex>(root))
            {
                return;
            }

            C3LifeState life = EntityManager.GetComponentData<C3LifeState>(root);
            if (life.IsAlive)
            {
                if (EntityManager.HasComponent<C3CorpseRenderRotation>(root))
                {
                    EntityManager.RemoveComponent<C3CorpseRenderRotation>(root);
                    C3PresentationDirtyQueueCommands.EnqueueTransform(World, EntityManager, root);
                }
                return;
            }

            C3NationUnitCatalogReference gameplay = gameplayCatalogs
                .GetSingleton<C3NationUnitCatalogReference>();
            bool hasRotation = EntityManager.HasComponent<C3CorpseRenderRotation>(root);
            if (!hasRotation || EntityManager.GetComponentData<C3CorpseRenderRotation>(root).Seed != life.CorpseSeed)
            {
                ref C3GameplayDefinitionBlob definition = ref gameplay.Blob.Value.DefinitionAt(
                    EntityManager.GetComponentData<C3NationUnitIndex>(root).BlobArrayIndex);
                var rotation = new C3CorpseRenderRotation
                {
                    Value = quaternion.RotateY(C3CorpseYaw.Radians(ref definition, life)), Seed = life.CorpseSeed
                };
                if (hasRotation) EntityManager.SetComponentData(root, rotation);
                else EntityManager.AddComponentData(root, rotation);
                // A corpse rests: nothing else redraws its parts with the turn.
                C3PresentationDirtyQueueCommands.EnqueueTransform(World, EntityManager, root);
            }
            if (renderBinder.HasCorpseStages(root)) return;
            C3CorpseStages stages = C3CorpseStages.Of(
                gameplay.Blob.Value.DefinitionAt(EntityManager
                    .GetComponentData<C3NationUnitIndex>(root).BlobArrayIndex).CorpseProfile,
                life.CorpseSeed, gameplay.Blob.Value.Death);
            if (!stages.Fades)
            {
                return;
            }

            C3ReplicaClock clock = replicaClocks.TryGetSingleton(out C3ReplicaClock replicaClock)
                ? replicaClock
                : default;
            if (clock.IsSynchronized == 0 || clock.TicksPerSecond == 0)
            {
                unsynchronizedCorpses.Add(root);
                return;
            }

            float death = AnimationSeconds -
                (float)((clock.PresentedTick - life.DeathTick) / clock.TicksPerSecond);

            renderBinder.ApplyCorpseStages(
                root,
                new float4(death + stages.FadeStart, death + stages.SinkStart,
                    death + stages.FinalFadeStart, death + stages.End),
                new float4(death + stages.SinkStart, stages.SinkSpeed, stages.SinkDepth, 0f));
        }

        // True once the pass has visited every unbound replica. A backlog
        // stretches the budget so it clears in a few frames, up to a cap.
        private bool BindNewReplicas(
            C3ReplicaBootstrap bootstrap,
            double maximumMilliseconds)
        {
            const int BacklogFrames = 4;
            const double MaximumBacklogMilliseconds = 16d;
            using var marker = BindingMarker.Auto();
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            using NativeArray<Entity> entities = unboundReplicas.ToEntityArray(
                Allocator.Temp);
            double budget = Math.Max(maximumMilliseconds, Math.Min(MaximumBacklogMilliseconds,
                entities.Length * bindMillisecondsPerReplica / BacklogFrames));
            long maximumTicks = Math.Max(1L, (long)Math.Ceiling(
                budget * System.Diagnostics.Stopwatch.Frequency / 1000d));
            int next = 0;
            while (next < entities.Length)
            {
                long left = maximumTicks - (System.Diagnostics.Stopwatch.GetTimestamp() - startedAt);
                if (left <= 0) return false;
                // The batch fills the time left at the measured cost.
                int capacity = (int)Math.Clamp(left * 1000d / System.Diagnostics.Stopwatch.Frequency /
                    bindMillisecondsPerReplica, 1d, 4096d);
                int collected = 0;
                long resolveStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                while (next < entities.Length && collected < capacity)
                {
                    Entity entity = entities[next++];
                    if (EntityManager.HasComponent<C3LifeState>(entity) &&
                        !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive &&
                        Catalog.IsWall(EntityManager, entity))
                    {
                        EntityManager.AddComponent<C3HiddenWallCorpse>(entity);
                        continue;
                    }

                    C3ReplicaRenderTemplate? template = Catalog.Resolve(
                        EntityManager,
                        entity,
                        bootstrap);
                    if (template == null)
                    {
                        if (System.Diagnostics.Stopwatch.GetTimestamp() - startedAt >= maximumTicks) break;
                        continue;
                    }

                    if (!bindBatches.TryGetValue(template, out List<Entity> batch))
                    {
                        batch = new List<Entity>();
                        bindBatches.Add(template, batch);
                    }

                    batch.Add(entity);
                    collected++;
                }

                long bindStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                sections?.AddSection("Bind.Resolve", bindStartedAt - resolveStartedAt, collected);
                boundRoots += collected;
                BindBatches(bootstrap);
                sections?.AddSection("Bind.Bind", System.Diagnostics.Stopwatch.GetTimestamp() - bindStartedAt);
                if (collected > 0)
                {
                    double measured = (System.Diagnostics.Stopwatch.GetTimestamp() - bindStartedAt) * 1000d /
                        System.Diagnostics.Stopwatch.Frequency / collected;
                    bindMillisecondsPerReplica = Math.Max(0.001d, (bindMillisecondsPerReplica + measured) / 2d);
                }
            }

            return true;
        }

        private void BindBatches(C3ReplicaBootstrap bootstrap)
        {
            foreach ((C3ReplicaRenderTemplate template, List<Entity> batch) in bindBatches)
            {
                if (batch.Count == 0) continue;
                NativeArray<Entity> roots = new(batch.Count, Allocator.Temp);
                for (int index = 0; index < batch.Count; index++) roots[index] = batch[index];
                batch.Clear();
                Binder.Bind(roots, template, presentationActive, LocalPlayer.Controls);
                foreach (Entity entity in roots)
                {
                    AddShipRock(entity, template);
                    ApplyCorpseStages(Binder, entity);
                    if (Catalog.IsArtilleryWreck(EntityManager, entity) &&
                        !EntityManager.HasComponent<C3ArtilleryWreckRenderState>(entity))
                    {
                        EntityManager.AddComponent<C3ArtilleryWreckRenderState>(entity);
                    }
                    if (Catalog.TryGetDestroyedStage(
                            EntityManager,
                            entity,
                            bootstrap,
                            out byte deathStage))
                    {
                        if (EntityManager.HasComponent<
                                C3DestroyedRenderState>(entity))
                        {
                            EntityManager.SetComponentData(
                                entity,
                                new C3DestroyedRenderState
                                {
                                    Stage = deathStage
                                });
                        }
                        else
                        {
                            EntityManager.AddComponentData(
                                entity,
                                new C3DestroyedRenderState
                                {
                                    Stage = deathStage
                                });
                        }
                    }
                }
            }

            // Templates come and go (owners, stages); hold none past the batch.
            bindBatches.Clear();
        }

        private void UpdateVisualGround(C3ReplicaRenderBinder renderBinder)
        {
            using var updateScope = VisualGroundMarker.Auto();
            long part = SectionStart();
            UpdateLadders();
            RockShips();
            part = Section("Ground.LaddersShips", part);
            DynamicBuffer<C3PresentationTransformDirtyEntity> roots =
                EntityManager.GetBuffer<C3PresentationTransformDirtyEntity>(
                    dirtyQueue);
            if (roots.Length > 0)
            {
                int queued = roots.Length;
                visibilityChanges.Clear();
                // A plain job's Run waits for none of the system's jobs: the
                // temporal sampling's construction and activity jobs may still
                // be writing what this reads.
                EntityManager.CompleteDependencyBeforeRO<C3EntitiesGraphicsBinding>();
                EntityManager.CompleteDependencyBeforeRO<C3ConstructionSite>();
                EntityManager.CompleteDependencyBeforeRO<C3MinePresentationState>();
                EntityManager.CompleteDependencyBeforeRO<C3UnitActivity>();
                part = Section("Ground.WaitSampling", part);
                new CollectVisibilityChangesJob
                {
                    Entries = roots.AsNativeArray(),
                    Bindings = GetComponentLookup<C3EntitiesGraphicsBinding>(true),
                    Construction = GetComponentLookup<C3ConstructionSite>(true),
                    Mines = GetComponentLookup<C3MinePresentationState>(true),
                    Activities = GetComponentLookup<C3UnitActivity>(true),
                    Output = visibilityChanges
                }.Run();
                roots.Clear();
                C3PresentationDirtyQueueCommands.ClearQueuedTransforms(World);
                part = Section("Ground.CollectDirty", part, queued);
                foreach (Entity root in visibilityChanges)
                {
                    if (!EntityManager.HasComponent<LocalTransform>(root)) continue;
                    UpdatePlayableState(root);
                    RefreshPartVisibility(root);
                    if (renderBinder.HasConstructionDecal(root))
                    {
                        renderBinder.MoveConstructionDecal(root, EntityManager.GetComponentData<LocalTransform>(root),
                            EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(root));
                    }
                }
                part = Section("Ground.Visibility", part, visibilityChanges.Length);
            }

            bool groundRamps = !ladders.IsEmpty && !transportRampWalkers.IsEmptyIgnoreFilter;
            if (SystemAPI.TryGetSingleton(out C3CombatTerrain combatTerrain) && combatTerrain.Blob != watered)
            {
                bool reflood = watered.IsCreated;
                watered = combatTerrain.Blob;
                if (reflood)
                {
                    // Rocking ships still write the transform dirty flags
                    // that the refloat sets from the main thread.
                    Dependency.Complete();
                    WaterPatched();
                }
            }
            part = Section("Ground.Water", part);
            Dependency = new UpdateRootGroundOffsetJob
            {
                Destroyed = GetComponentLookup<C3DestroyedRenderState>(true),
                Traversals = GetComponentLookup<C3UnitNavigationTraversal>(true),
                Lives = GetComponentLookup<C3LifeState>(true),
                Terrain = watered,
                Heights = groundHeights,
                Navigation = navigationMaps.TryGetSingleton(out C3NavigationMap navigation) ? navigation.Blob : default,
                Width = Ground.Heightmap.Width,
                Height = Ground.Heightmap.Height
            }.ScheduleParallel(Dependency);
            part = Section("Ground.ScheduleOffsets", part);
            if (groundRamps)
            {
                Dependency.Complete();
                GroundTransportCorridors();
            }
            part = Section("Ground.Ramps", part);
            Dependency = new UpdateRenderPartTransformsJob
            {
                CorpseRotations = GetComponentLookup<C3CorpseRenderRotation>(true),
                RenderPartLocalMatrices = GetComponentLookup<
                    C3RenderPartLocalMatrix>(true),
                Wheels = GetComponentLookup<C3RenderPartWheel>(true),
                Tilts = GetComponentLookup<C3RenderPartTilt>(true),
                Rocks = GetComponentLookup<C3ShipRock>(true),
                WheelRolls = GetComponentLookup<C3WheelRoll>(),
                LocalToWorlds = GetComponentLookup<LocalToWorld>()
            }.ScheduleParallel(Dependency);
            Section("Ground.ScheduleParts", part);
        }

        [BurstCompile]
        private struct CollectVisibilityChangesJob : IJob
        {
            [ReadOnly] public NativeArray<C3PresentationTransformDirtyEntity> Entries;
            [ReadOnly] public ComponentLookup<C3EntitiesGraphicsBinding> Bindings;
            [ReadOnly] public ComponentLookup<C3ConstructionSite> Construction;
            [ReadOnly] public ComponentLookup<C3MinePresentationState> Mines;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            public NativeList<Entity> Output;

            public void Execute()
            {
                foreach (var entry in Entries)
                {
                    Entity root = entry.Value;
                    if (!Bindings.HasComponent(root)) continue;
                    if (Construction.HasComponent(root) || Mines.HasComponent(root) ||
                        Activities.HasComponent(root) && Activities[root].Kind is
                            C3UnitActivityKind.Interior or C3UnitActivityKind.LeavingInterior)
                    {
                        Output.Add(root);
                    }
                }
            }
        }

        // A port building a ship shows it at its water point, one stage
        // model at a time, until the ship itself sails out.
        private void UpdateShipDummies(C3ReplicaBootstrap bootstrap)
        {
            staleShipDummies.Clear();
            foreach (Entity port in shipDummies.Keys)
            {
                if (!EntityManager.Exists(port) || !EntityManager.HasComponent<C3ShipUnderConstruction>(port))
                    staleShipDummies.Add(port);
            }

            foreach (Entity port in staleShipDummies)
            {
                C3GeneratedObject.Destroy(shipDummies[port].Dummy);
                shipDummies.Remove(port);
            }

            if (shipBuilds.IsEmpty || !SystemAPI.TryGetSingleton(out C3CombatTerrain terrain)) return;
            using NativeArray<Entity> ports = shipBuilds.ToEntityArray(Allocator.Temp);
            foreach (Entity port in ports)
            {
                C3ShipUnderConstruction build = EntityManager.GetComponentData<C3ShipUnderConstruction>(port);
                if (shipDummies.TryGetValue(port, out var shown) &&
                    shown.Shown.Product.Equals(build.Product) && shown.Shown.Stage == build.Stage)
                    continue;
                if (shown.Dummy != null) C3GeneratedObject.Destroy(shown.Dummy);
                GameObject? dummy = null;
                if (!navigationMaps.TryGetSingleton(out C3NavigationMap map)) return;
                if (C3ConstructionPlacement.TryPortResourcePoint(
                        EntityManager.GetComponentData<LocalTransform>(port).Position.xz, ref map.Blob.Value,
                        out float2 point, C3WorldCatalogAccess.Get(EntityManager).Construction.Placement.PortPointMinimumDistance,
                            C3BuildingTurn.Of(EntityManager, port)))
                {
                    dummy = Catalog.CreateShipDummy(C3WorldCatalogAccess.Get(EntityManager).NationUnits
                            .DefinitionAt(build.Product).Id.ObjectSid.ToString(), build.Stage,
                        EntityManager.GetComponentData<WorldEntityOwner>(port).SlotId, bootstrap, point,
                        C3BuildingTurn.Turn(C3ShipConstruction.Facing(C3WorldCatalogAccess.Get(EntityManager).Rules.ShipConstructionRoll),
                            C3BuildingTurn.Of(EntityManager, port)),
                        terrain.Blob.Value.ShipHeight(point));
                }

                shipDummies[port] = (dummy, build);
            }
        }

        private readonly struct Buoy
        {
            public Buoy(GameObject? root, Matrix4x4 matrix, uint phase)
            {
                Root = root;
                Matrix = matrix;
                Phase = phase;
            }

            public GameObject? Root { get; }
            public Matrix4x4 Matrix { get; }
            public uint Phase { get; }
        }

        // A built port's buoy floats at its water point and hides while the
        // port builds a ship or once it is destroyed.
        private void UpdatePortBuoys(C3ReplicaBootstrap bootstrap)
        {
            stalePortBuoys.Clear();
            foreach (Entity port in portBuoys.Keys)
            {
                if (!EntityManager.Exists(port) || !EntityManager.HasComponent<C3ConstructionSite>(port))
                    stalePortBuoys.Add(port);
            }

            foreach (Entity port in stalePortBuoys)
            {
                C3GeneratedObject.Destroy(portBuoys[port].Root);
                portBuoys.Remove(port);
            }

            if (!buildings.IsEmpty && navigationMaps.TryGetSingleton(out C3NavigationMap map))
            {
                using NativeArray<Entity> changed = buildings.ToEntityArray(Allocator.Temp);
                foreach (Entity port in changed)
                {
                    if (portBuoys.ContainsKey(port) || !Catalog.IsPort(EntityManager, port) ||
                        EntityManager.GetComponentData<C3ConstructionSite>(port).Status != C3ConstructionStatus.Complete ||
                        !C3ConstructionPlacement.TryPortResourcePoint(
                            EntityManager.GetComponentData<LocalTransform>(port).Position.xz, ref map.Blob.Value,
                            out float2 point, C3WorldCatalogAccess.Get(EntityManager).Construction.Placement.PortPointMinimumDistance,
                            C3BuildingTurn.Of(EntityManager, port)))
                        continue;
                    GameObject? root = Catalog.CreateBuoy(EntityManager.GetComponentData<WorldEntityOwner>(port).SlotId,
                        bootstrap, point, out Matrix4x4 matrix);
                    ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(port).Id.Value;
                    portBuoys.Add(port, new Buoy(root, matrix, math.hash(new uint2((uint)id, (uint)(id >> 32)))));
                }
            }

            if (portBuoys.Count == 0 && placementBuoys.Count == 0) return;
            bool rocks = Catalog.TryBuoyRock(out quaternion[] frames, out float frameSeconds);
            float now = AnimationSeconds;
            foreach (KeyValuePair<Entity, Buoy> entry in portBuoys)
            {
                if (entry.Value.Root == null) continue;
                bool shown = !EntityManager.HasComponent<C3ShipUnderConstruction>(entry.Key) &&
                    (!EntityManager.HasComponent<C3LifeState>(entry.Key) ||
                        EntityManager.GetComponentData<C3LifeState>(entry.Key).IsAlive);
                entry.Value.Root.SetActive(shown);
                if (shown && rocks) RockBuoy(entry.Value, frames, frameSeconds, now);
            }

            // The placement ghost refreshes its buoys every frame it shows them.
            foreach (Buoy buoy in placementBuoys)
            {
                if (buoy.Root == null) continue;
                bool shown = placementBuoysFrame >= UnityEngine.Time.frameCount - 1;
                buoy.Root.SetActive(shown);
                if (shown && rocks) RockBuoy(buoy, frames, frameSeconds, now);
            }
        }

        private static void RockBuoy(in Buoy buoy, quaternion[] frames, float frameSeconds, float now)
        {
            float frame = now / frameSeconds + buoy.Phase % (uint)frames.Length;
            int first = (int)math.floor(frame);
            quaternion turn = math.slerp(frames[first % frames.Length], frames[(first + 1) % frames.Length],
                frame - first);
            C3MoveOrderFeedback.SetLocalMatrix(buoy.Root!.transform, buoy.Matrix * Matrix4x4.Rotate(turn));
        }

        // A valid port ghost shows four buoys around its water point; an empty
        // list hides them.
        public void ShowPlacementBuoys(IReadOnlyList<float2> points)
        {
            if (client?.Bootstrap is not C3ReplicaBootstrap bootstrap || catalog == null) return;
            placementBuoysFrame = points.Count == 0 ? 0 : UnityEngine.Time.frameCount;
            for (int index = 0; index < points.Count; index++)
            {
                if (index == placementBuoys.Count)
                {
                    GameObject? root = Catalog.CreateBuoy(LocalPlayer.PrimarySlot, bootstrap, points[index],
                        out Matrix4x4 created);
                    placementBuoys.Add(new Buoy(root, created, (uint)index * 71u));
                }

                Buoy buoy = placementBuoys[index];
                Matrix4x4 matrix = buoy.Matrix;
                matrix.SetColumn(3, new Vector4(points[index].x, 0f, points[index].y, 1f));
                placementBuoys[index] = new Buoy(buoy.Root, matrix, buoy.Phase);
                if (buoy.Root != null) C3MoveOrderFeedback.SetLocalMatrix(buoy.Root.transform, matrix);
            }

            for (int index = points.Count; index < placementBuoys.Count; index++)
                placementBuoys[index].Root?.SetActive(false);
        }

        private void AddShipRock(Entity ship, C3ReplicaRenderTemplate template)
        {
            string name = template.Instance.Record.BaseName;
            if (Catalog.Ships.Children(name).Count == 0) return;
            if (!rockRanges.TryGetValue(name, out int2 range))
            {
                range = int2.zero;
                if (Catalog.TryShipRock(name, out quaternion[] frames, out float frameSeconds) && frameSeconds > 0f)
                {
                    range = new int2(rockFrames.Length, frames.Length);
                    foreach (quaternion frame in frames) rockFrames.Add(frame);
                }

                rockRanges.Add(name, range);
            }

            if (range.y == 0) return;
            Matrix4x4 model = Matrix4x4.identity;
            foreach (C3MapObjectBuilder.PartInstance part in template.Instance.Parts)
            {
                if (part.IsMain) model = part.LocalMatrix;
            }

            Catalog.TryShipRock(name, out _, out float seconds);
            ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(ship).Id.Value;
            EntityManager.AddComponentData(ship, new C3ShipRock
            {
                Start = range.x,
                Count = range.y,
                FrameSeconds = seconds,
                // Ships rock out of step with each other.
                Phase = math.hash(new uint2((uint)id, (uint)(id >> 32))) % (uint)range.y,
                Model = model,
                Value = float4x4.identity
            });
        }

        // The original plays the list with the hull's animation, idle or
        // sailing, so a ship rocks the whole time it lives on the water.
        private void RockShips()
        {
            if (rockingShips.IsEmpty) return;
            Dependency = new RockShipsJob
            {
                Now = AnimationSeconds,
                Frames = rockFrames.AsArray(),
                Rocks = GetComponentTypeHandle<C3ShipRock>(),
                Lives = GetComponentTypeHandle<C3LifeState>(true),
                TransformDirty = GetComponentTypeHandle<C3PresentationTransformDirty>()
            }.ScheduleParallel(rockingShips, Dependency);
        }

        [BurstCompile]
        private struct RockShipsJob : IJobChunk
        {
            public float Now;
            [ReadOnly] public NativeArray<quaternion> Frames;
            public ComponentTypeHandle<C3ShipRock> Rocks;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            public ComponentTypeHandle<C3PresentationTransformDirty> TransformDirty;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                NativeArray<C3ShipRock> rocks = chunk.GetNativeArray(ref Rocks);
                bool hasLives = chunk.Has(ref Lives);
                NativeArray<C3LifeState> lives = hasLives ? chunk.GetNativeArray(ref Lives) : default;
                bool hasDirty = chunk.Has(ref TransformDirty);
                for (int index = 0; index < chunk.Count; index++)
                {
                    C3ShipRock rock = rocks[index];
                    quaternion turn = quaternion.identity;
                    if (!hasLives || lives[index].IsAlive)
                    {
                        float frame = Now / rock.FrameSeconds + rock.Phase;
                        int first = (int)math.floor(frame);
                        turn = math.slerp(Frames[rock.Start + first % rock.Count],
                            Frames[rock.Start + (first + 1) % rock.Count], frame - first);
                    }

                    rock.Value = math.mul(rock.Model, math.mul(new float4x4(turn, float3.zero), math.inverse(rock.Model)));
                    rocks[index] = rock;
                    if (hasDirty) chunk.SetComponentEnabled(ref TransformDirty, index, true);
                }
            }
        }

        // A moored ferry lowers its open ladder about the hinge at the hull
        // until the tip rests on the shore, sampled per mooring, easing in
        // with the open clip and out with the close clip. The original's
        // open pose stays level (ladder frames 79-81); lowering it
        // is ours. Units walking the ladder (their replicated host is the
        // ferry) are drawn on it and on the deck, not on the ground under the
        // water: the original's exit track runs from the landing point to the
        // hull origin (the ferry's ExitPoints), where a boarder hides
        // and a lander appears. Work runs only while a ladder moves and for
        // the units on one.
        private void UpdateLadders()
        {
            float now = AnimationSeconds;
            for (int index = movingLadders.Count - 1; index >= 0; index--)
            {
                Entity part = movingLadders[index];
                if (!EntityManager.Exists(part) || !EntityManager.HasComponent<C3RenderPartTilt>(part))
                {
                    movingLadders.RemoveAt(index);
                    continue;
                }

                if (MoveLadder(part, now)) movingLadders.RemoveAt(index);
            }

            using (NativeArray<ulong> ferries = ladders.GetKeyArray(Allocator.Temp))
            {
                foreach (ulong ferry in ferries)
                {
                    if (!EntityManager.Exists(ladders[ferry])) ladders.Remove(ferry);
                }
            }

        }

        private void GroundTransportCorridors()
        {
            if (ladders.IsEmpty || !Catalog.TryFerryLadderPose(out var pose)) return;
            using var entities = transportRampWalkers.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in entities)
            {
                var walker = EntityManager.GetComponentData<C3TransportRampWalker>(unit);
                if (!ladders.TryGetValue(walker.HostEntityId, out Entity part)) continue;
                Entity ferry = EntityManager.GetComponentData<C3RenderPart>(part).Root;
                if (EntityManager.GetComponentData<C3ReplicatedUnitActivityStep>(ferry).Moored == 0) continue;
                var hull = EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(ferry)
                    .GroundedTransform(EntityManager.GetComponentData<LocalTransform>(ferry));
                float4x4 ladder = math.mul(hull.ToMatrix(), math.mul(
                    EntityManager.GetComponentData<C3RenderPartLocalMatrix>(part).Value,
                    EntityManager.GetComponentData<C3RenderPartTilt>(part).Value));
                float3 hinge = math.transform(ladder, pose.Hinge);
                float3 tip = math.transform(ladder, pose.Tip);
                var root = EntityManager.GetComponentData<LocalTransform>(unit);
                float2 arm = hinge.xz - tip.xz;
                float progress = math.saturate(math.dot(root.Position.xz - tip.xz, arm) / math.lengthsq(arm));
                float surface = math.lerp(tip.y, hinge.y, progress);
                var binding = EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(unit);
                // The same transformed geometry used to draw the ladder supports
                // its walkers; deck-side positions keep the hinge height.
                binding.VisualGroundOffset.y = surface - root.Position.y;
                EntityManager.SetComponentData(unit, binding);
            }
        }

        // Turns the ladder for this frame and tracks open ferries; true
        // once it rests.
        private bool MoveLadder(Entity part, float now)
        {
            Entity ferry = EntityManager.GetComponentData<C3RenderPart>(part).Root;
            ulong ferryId = EntityManager.GetComponentData<WorldEntityIdentity>(ferry).Id.Value;
            C3OpeningPart opening = EntityManager.GetComponentData<C3OpeningPart>(part);
            C3RenderPartTilt tilt = EntityManager.GetComponentData<C3RenderPartTilt>(part);
            bool open = opening.Shown == 2;
            LocalTransform hull = EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(ferry)
                .GroundedTransform(EntityManager.GetComponentData<LocalTransform>(ferry));
            float4x4 ladder = math.mul(hull.ToMatrix(),
                EntityManager.GetComponentData<C3RenderPartLocalMatrix>(part).Value);
            if (!Catalog.TryFerryLadderPose(out (float3 Hinge, float3 Tip) pose)) return true;
            (float3 hingePoint, float3 tipPoint) = pose;
            float3 hinge = math.transform(ladder, hingePoint);
            if (open)
            {
                float3 tip = math.transform(ladder, tipPoint);
                // Never below the waterline at the hull origin.
                float ground = math.max(Ground.Height(tip.x, tip.z), hull.Position.y);
                float rise = (ground - hinge.y) / math.length(ladder.c2.xyz);
                float2 arm = tipPoint.yz - hingePoint.yz;
                // The turn about X that brings the arm's end to that height.
                float reach = math.asin(math.clamp(rise / math.length(arm), -1f, 1f));
                float target = (arm.x < 0f ? math.PI - reach : reach) - math.atan2(arm.y, arm.x);
                target = math.atan2(math.sin(target), math.cos(target));
                tilt.Angle = math.clamp(target, -FerryLadderMaximumTilt, FerryLadderMaximumTilt);
            }

            float elapsed = now - EntityManager.GetComponentData<C3AnimationState>(part).Value.x;
            int2 clip = open ? opening.Open : opening.Close;
            float progress = math.saturate(elapsed / math.max(clip.y * opening.FrameSeconds, 1e-3f));
            float angle = tilt.Angle * (open ? progress : 1f - progress);
            tilt.Value = math.mul(float4x4.Translate(hingePoint),
                math.mul(float4x4.RotateX(angle), float4x4.Translate(-hingePoint)));
            EntityManager.SetComponentData(part, tilt);
            C3PresentationDirtyQueueCommands.EnqueueTransform(World, EntityManager, ferry);
            if (open)
            {
                ladders[ferryId] = part;
            }
            else
            {
                ladders.Remove(ferryId);
            }

            return progress >= 1f;
        }

        private const float FerryLadderMaximumTilt = 0.7f;

        [BurstCompile]
        private partial struct UpdateRootGroundOffsetJob : IJobEntity
        {
            [ReadOnly]
            public ComponentLookup<C3UnitNavigationTraversal> Traversals;
            [ReadOnly]
            public NativeArray<float> Heights;
            [ReadOnly]
            public ComponentLookup<C3DestroyedRenderState> Destroyed;
            [ReadOnly]
            public ComponentLookup<C3LifeState> Lives;
            // A land unit on a bridge cell walks its deck (C3Bridge.Stand).
            public BlobAssetReference<C3NavigationMapBlob> Navigation;
            // For floating scenery: the water as well as the ground.
            [ReadOnly]
            public BlobAssetReference<C3CombatTerrainBlob> Terrain;

            public int Width;
            public int Height;

            private void Execute(
                Entity entity,
                ref C3EntitiesGraphicsBinding binding,
                in LocalTransform root,
                EnabledRefRO<C3PresentationTransformDirty> dirty)
            {
                float mapX = math.clamp(
                    root.Position.x + Width * 0.5f,
                    0f,
                    Width);
                float mapZ = math.clamp(
                    root.Position.z + Height * 0.5f,
                    0f,
                    Height);
                int left = (int)math.floor(mapX);
                int bottom = (int)math.floor(mapZ);
                int right = math.min(left + 1, Width);
                int top = math.min(bottom + 1, Height);
                float horizontal = mapX - left;
                float vertical = mapZ - bottom;
                float lower = math.lerp(
                    Sample(left, bottom),
                    Sample(right, bottom),
                    horizontal);
                float upper = math.lerp(
                    Sample(left, top),
                    Sample(right, top),
                    horizontal);
                float ground = math.lerp(lower, upper, vertical);
                bool unit = Traversals.TryGetComponent(entity, out C3UnitNavigationTraversal traversal);
                // A land unit on a bridge tilts its ring with the walkway.
                bool landUnit = unit && traversal.Kind == C3NavigationTraversalKind.Land;
                bool ship = unit && traversal.Kind == C3NavigationTraversalKind.Water;
                binding.VisualGroundSlope = float2.zero;
                if (landUnit && Navigation.IsCreated &&
                    C3Bridge.Stand(ground, ref Navigation.Value, root.Position) > ground)
                {
                    const float step = 0.25f;
                    ref C3NavigationMapBlob map = ref Navigation.Value;
                    float3 at = root.Position;
                    binding.VisualGroundSlope = new float2(
                        C3Bridge.Stand(ground, ref map, at + new float3(step, 0f, 0f)) -
                        C3Bridge.Stand(ground, ref map, at - new float3(step, 0f, 0f)),
                        C3Bridge.Stand(ground, ref map, at + new float3(0f, 0f, step)) -
                        C3Bridge.Stand(ground, ref map, at - new float3(0f, 0f, step))) / (2f * step);
                }
                // Scenery and buildings follow the ground edited under them
                // since they were bound; floating scenery rides the water; a
                // bridge piece stays where it was laid.
                float heightOffset = unit || binding.KeepsHeight
                    ? 0f
                    : binding.Floats && Terrain.IsCreated
                        ? C3CombatMath.StandHeight(ref Terrain.Value, root.Position.xz, true) - root.Position.y
                        : ground - binding.InitialGroundHeight;
                if (Destroyed.TryGetComponent(entity, out C3DestroyedRenderState destroyed))
                    heightOffset -= destroyed.Sink;
                // A land unit dead over water, drowned off a ferry's ladder,
                // lies on the surface where it stood, not on the bed under
                // it: from the state every replica holds, so a rejoin or a
                // seek draws it as watching it drown did.
                if (landUnit && Terrain.IsCreated && Lives.TryGetComponent(entity, out C3LifeState life) &&
                    !life.IsAlive)
                    heightOffset = math.max(heightOffset,
                        C3CombatMath.SurfaceHeight(ref Terrain.Value, root.Position.xz) - root.Position.y);
                binding.VisualGroundOffset = landUnit || ship
                    ? new float3(0f, heightOffset, 0f)
                    : math.rotate(root.Rotation, new float3(0f, heightOffset * root.Scale, 0f));
            }

            private float Sample(int x, int y)
            {
                return Heights[x * (Height + 1) + y];
            }
        }

        // Signed travel along the facing; reversing rolls the wheels backwards.
        internal static float WheelRollDistance(float3 delta, quaternion rotation) =>
            math.dot(delta, math.rotate(rotation, math.forward()));

        [BurstCompile]
        private partial struct UpdateRenderPartTransformsJob : IJobEntity
        {
            [ReadOnly] public ComponentLookup<C3CorpseRenderRotation> CorpseRotations;
            [ReadOnly]
            public ComponentLookup<C3RenderPartLocalMatrix>
                RenderPartLocalMatrices;
            [ReadOnly]
            public ComponentLookup<C3RenderPartWheel> Wheels;
            [ReadOnly]
            public ComponentLookup<C3RenderPartTilt> Tilts;
            [ReadOnly]
            public ComponentLookup<C3ShipRock> Rocks;
            [NativeDisableParallelForRestriction]
            public ComponentLookup<C3WheelRoll> WheelRolls;
            [NativeDisableParallelForRestriction]
            public ComponentLookup<LocalToWorld> LocalToWorlds;

            private void Execute(
                Entity root,
                in LocalTransform rootTransform,
                in C3EntitiesGraphicsBinding binding,
                in DynamicBuffer<LinkedEntityGroup> group,
                EnabledRefRW<C3PresentationTransformDirty> dirty)
            {
                float4x4 rootMatrix = binding.GroundedTransform(rootTransform)
                    .ToMatrix();
                if (CorpseRotations.TryGetComponent(root, out C3CorpseRenderRotation corpse))
                    rootMatrix = math.mul(rootMatrix, new float4x4(corpse.Value, float3.zero));
                if (Rocks.TryGetComponent(root, out C3ShipRock rock))
                    rootMatrix = math.mul(rootMatrix, rock.Value);
                float distance = 0f;
                if (WheelRolls.HasComponent(root))
                {
                    // The original's MoveDir is the model's forward; reversing turns
                    // the wheels backwards.
                    C3WheelRoll roll = WheelRolls[root];
                    roll.Distance += WheelRollDistance(rootTransform.Position - roll.LastPosition,
                        rootTransform.Rotation);
                    roll.LastPosition = rootTransform.Position;
                    WheelRolls[root] = roll;
                    distance = roll.Distance;
                }
                foreach (LinkedEntityGroup member in group)
                {
                    Entity renderPart = member.Value;
                    if (!RenderPartLocalMatrices.HasComponent(renderPart) ||
                        !LocalToWorlds.HasComponent(renderPart))
                    {
                        continue;
                    }

                    float4x4 local = RenderPartLocalMatrices[renderPart].Value;
                    if (Wheels.HasComponent(renderPart))
                    {
                        // The wheel turns by distance / radius about RollDir (model X).
                        local = math.mul(local, float4x4.RotateX(
                            distance / Wheels[renderPart].Radius));
                    }

                    if (Tilts.TryGetComponent(renderPart, out C3RenderPartTilt tilt))
                        local = math.mul(local, tilt.Value);

                    float4x4 world = math.mul(rootMatrix, local);
                    float4x4 current = LocalToWorlds[renderPart].Value;
                    if (math.any(world.c0 != current.c0 | world.c1 != current.c1 |
                                 world.c2 != current.c2 | world.c3 != current.c3))
                    {
                        LocalToWorlds[renderPart] = new LocalToWorld
                        {
                            Value = world
                        };
                    }
                }

                dirty.ValueRW = false;
            }
        }

        internal void UpdateAnimations()
        {
            using var updateScope = AnimationUpdateMarker.Auto();
            // A restored replica can bind before its clock arrives. Keep its
            // animation queued so death clips anchor to the death tick rather
            // than the unrelated loading time, which a pause never advances.
            if (client?.Bootstrap != null && replicaClocks.TryGetSingleton(out C3ReplicaClock pendingClock) &&
                pendingClock.IsSynchronized == 0)
                return;
            long part = SectionStart();
            if (animationRefreshRequired)
            {
                DynamicBuffer<C3PresentationAnimationDirtyEntity> queued =
                    EntityManager.GetBuffer<C3PresentationAnimationDirtyEntity>(
                        dirtyQueue);
                queued.Clear();
                animationBoundaries.Dispose();
                animationBoundaries = new C3CombatDueQueue(Allocator.Persistent);
                nextAnimationBoundary.Clear();
                RefreshAnimationRoots(queued);
                animationRefreshRequired = false;
                part = Section("Anim.RefreshAll", part, queued.Length);
            }

            DynamicBuffer<C3PresentationAnimationDirtyEntity> roots =
                EntityManager.GetBuffer<C3PresentationAnimationDirtyEntity>(
                    dirtyQueue);
            // The shader evaluates animation timestamps against the match time
            // of this world (C3AnimationClock), so they run at the match speed.
            float now = AnimationSeconds;
            C3ReplicaClock clock = replicaClocks.TryGetSingleton(out C3ReplicaClock replicaClock)
                ? replicaClock
                : default;
            // Fractional view ticks preserve ACL boundaries between authority ticks.
            ulong viewTick = (ulong)math.max(0d, math.floor(clock.PresentedTick * 1024d));
            while (animationBoundaries.TryDequeueDue(viewTick, out Entity dueRoot, out ulong boundary))
            {
                if (!nextAnimationBoundary.TryGetValue(dueRoot, out ulong expected) || expected != boundary)
                    continue;
                nextAnimationBoundary.Remove(dueRoot);
                if (!EntityManager.Exists(dueRoot) || !EntityManager.HasComponent<C3AnimationStateDirty>(dueRoot) ||
                    EntityManager.IsComponentEnabled<C3AnimationStateDirty>(dueRoot)) continue;
                EntityManager.SetComponentEnabled<C3AnimationStateDirty>(dueRoot, true);
                roots.Add(new C3PresentationAnimationDirtyEntity { Value = dueRoot });
            }
            part = Section("Anim.DueBoundaries", part);
            int rootCount = roots.Length;
            playableTicks = partsTicks = 0;
            updatedRoots = 0;
            int visited = 0;
            for (int index = 0; index < rootCount; index++)
            {
                Entity root = roots[index].Value;
                if (!EntityManager.Exists(root) ||
                    !EntityManager.HasComponent<C3EntitiesGraphicsBinding>(root) ||
                    !EntityManager.HasComponent<C3ObjectAnimationRuntime>(root) ||
                    !EntityManager.HasComponent<C3AnimationStateDirty>(root) ||
                    !EntityManager.IsComponentEnabled<C3AnimationStateDirty>(
                        root))
                {
                    continue;
                }

                AnimationRootsVisited.Value++;
                visited++;
                long playable = SectionStart();
                UpdatePlayableState(root);
                if (sections != null) playableTicks += System.Diagnostics.Stopwatch.GetTimestamp() - playable;
                bool updated = UpdateAnimation(root, now, clock, out double nextTick);
                if (updated)
                {
                    AnimationRootsUpdated.Value++;
                    updatedRoots++;
                }

                if (double.IsFinite(nextTick) && nextTick > clock.PresentedTick)
                {
                    AnimationRootsDeferred.Value++;
                    ulong dueTick = (ulong)math.ceil(nextTick * 1024d);
                    if (!nextAnimationBoundary.TryGetValue(root, out ulong scheduled) || scheduled != dueTick)
                    {
                        nextAnimationBoundary[root] = dueTick;
                        animationBoundaries.Enqueue(root, dueTick);
                    }
                }
                else nextAnimationBoundary.Remove(root);

                EntityManager.SetComponentEnabled<C3AnimationStateDirty>(
                    root,
                    false);
            }

            // RemoveRange bounds-checks its start index even for an empty range.
            if (rootCount > 0) roots.RemoveRange(0, rootCount);
            if (sections != null)
            {
                long loop = System.Diagnostics.Stopwatch.GetTimestamp() - part;
                sections.AddSection("Anim.Playable", playableTicks);
                sections.AddSection("Anim.Parts", partsTicks, updatedRoots);
                sections.AddSection("Anim.Resolve", loop - playableTicks - partsTicks, visited);
            }
            if (!updating) ScheduleAnimationParts(false);
        }

        private void RefreshAnimationRoots(
            DynamicBuffer<C3PresentationAnimationDirtyEntity> queue)
        {
            using var refreshScope = AnimationRefreshMarker.Auto();
            using NativeArray<Entity> roots = animatedReplicas.ToEntityArray(
                Allocator.Temp);
            foreach (Entity root in roots)
            {
                if (!EntityManager.Exists(root) ||
                    !EntityManager.HasComponent<C3AnimationStateDirty>(root))
                {
                    continue;
                }

                EntityManager.SetComponentEnabled<C3AnimationStateDirty>(
                    root,
                    true);
                queue.Add(new C3PresentationAnimationDirtyEntity
                {
                    Value = root
                });
            }
        }

        private void UpdatePlayableState(Entity root)
        {
            if (!EntityManager.HasComponent<C3MapObject>(root))
            {
                return;
            }

            bool alive = !EntityManager.HasComponent<C3LifeState>(root) ||
                EntityManager.GetComponentData<C3LifeState>(root).IsAlive;
            C3UnitActivityKind activity = EntityManager.HasComponent<C3UnitActivity>(root)
                ? EntityManager.GetComponentData<C3UnitActivity>(root).Kind : C3UnitActivityKind.Idle;
            bool unavailable = activity is C3UnitActivityKind.Interior or C3UnitActivityKind.LeavingInterior;
            if (unavailable && !EntityManager.HasComponent<C3MinePresentationState>(root))
                EntityManager.AddComponent<C3MinePresentationState>(root);
            else if (!unavailable && EntityManager.HasComponent<C3MinePresentationState>(root))
                EntityManager.RemoveComponent<C3MinePresentationState>(root);

            if ((!alive || unavailable) &&
                EntityManager.HasComponent<C3Selected>(root) &&
                EntityManager.IsComponentEnabled<C3Selected>(root) &&
                SystemAPI.TryGetSingletonBuffer(out DynamicBuffer<C3SelectionRequest> selectionRequests))
            {
                selectionRequests.Add(new C3SelectionRequest
                {
                    Kind = C3SelectionRequestKind.Deselect,
                    Entity = root
                });
            }
        }

        internal bool UpdateAnimation(
            Entity root,
            float now,
            C3ReplicaClock clock,
            out double nextTick)
        {
            nextTick = double.PositiveInfinity;
            C3ObjectAnimationRuntime animation = EntityManager.GetComponentData<
                C3ObjectAnimationRuntime>(root);
            bool editing = SystemAPI.TryGetSingleton(out C3MatchTime matchTime) && matchTime.IsEditing != 0;
            if (editing && animation.Transition.y > 0)
            {
                animation.BlendSource = animation.Current;
                animation.BlendSourceKind = animation.RenderedKind;
                animation.Transition = new float2(now, 0);
                EntityManager.SetComponentData(root, animation);
                ApplyAnimationToParts(root, animation, (C3RenderedAnimationKind)animation.RenderedKind);
            }
            // A replay seek back leaves a kept replica's clip anchored in a
            // future that is gone: it moves back with the clock, as far into
            // its clip as it was.
            if (animation.Transition.x > now)
            {
                float shift = now - animation.Transition.x;
                animation.Current.x += shift;
                animation.BlendSource.x += shift;
                animation.Transition = new float2(now, 0f);
                EntityManager.SetComponentData(root, animation);
                ApplyAnimationToParts(root, animation, (C3RenderedAnimationKind)animation.RenderedKind);
            }

            C3RenderedAnimationKind tag = ResolveAnimationKind(root, clock, out nextTick);
            if (!EntityManager.HasComponent<C3NationUnitIndex>(root) ||
                gameplayCatalogs.CalculateEntityCount() != 1)
                return UpdateLegacyAnimation(root, animation, tag, now, editing);
            BlobAssetReference<C3NationUnitCatalogBlob> catalog =
                gameplayCatalogs.GetSingleton<C3NationUnitCatalogReference>().Blob;
            ref C3GameplayDefinitionBlob definition = ref catalog.Value.DefinitionAt(
                EntityManager.GetComponentData<C3NationUnitIndex>(root).BlobArrayIndex);
            ref C3AnimationCyclesBlob animationCycles = ref definition.AnimationCycles;
            if (animationCycles.Cycles.Length == 0) return UpdateLegacyAnimation(root, animation, tag, now, editing);

            C3AnimationCycleState state = AnimationTarget(root, clock, ref animationCycles, ref definition, animation, tag, now,
                out float anchor, out bool anchored, out float releaseTime, out int intervalMilliseconds,
                out bool playOnce, out bool approaching, out double stateChangeTick);
            double tagChangeTick = nextTick;
            C3AnimationCycleState previous = (C3AnimationCycleState)animation.State;
            bool switched = state != previous ||
                anchored && math.abs(anchor - animation.CycleStart) >= animation.IntervalSeconds;
            int cycle = switched ? C3AnimationCycles.Find(ref animationCycles, state, previous) : animation.Cycle;
            float cycleStart = switched ? anchored ? anchor : now : animation.CycleStart;
            float rate = animation.IntervalSeconds * 1000f / math.max(intervalMilliseconds, 1);
            if (switched && !anchored && cycle >= 0 && animationCycles.Cycles[cycle].From == state &&
                EntityManager.HasComponent<WorldEntityIdentity>(root) &&
                ((animationCycles.Cycles[cycle].Flags & C3AnimationCycleFlags.RandomFrame) != 0 ||
                 C3UnitAnimation.RandomPhase(previous, state)))
                cycleStart -= LoopPhaseSeconds(EntityManager.GetComponentData<WorldEntityIdentity>(root).Id.Value,
                    C3AnimationCycles.Frames(ref animationCycles, cycle), rate, animation.IntervalSeconds);
            double framesPerSecond = rate / animation.IntervalSeconds;
            // An unfactored walk plays its transition at the walk's rate and
            // its loop at the actor's; picking up a target re-times the loop
            // from the frame it is on.
            bool unfactored = switched ? C3AnimationCycles.LoopsUnfactored(ref animationCycles, state, cycle, approaching)
                : animation.Unfactored != 0 && !approaching;
            float loopRate = animation.IntervalSeconds * 1000f / math.max(animationCycles.IntervalMilliseconds, 1);
            double loopFramesPerSecond = loopRate / animation.IntervalSeconds;
            double headFrames = cycle >= 0 && animationCycles.Cycles[cycle].From != state ? C3AnimationCycles.Frames(ref animationCycles, cycle) : 0;
            double headSeconds = headFrames / framesPerSecond;
            double Elapsed(double seconds, bool slow) => !slow || seconds <= headSeconds
                ? seconds * framesPerSecond
                : headFrames + (seconds - headSeconds) * loopFramesPerSecond;
            double Seconds(double frames) => !unfactored || frames <= headFrames
                ? frames / framesPerSecond
                : headSeconds + (frames - headFrames) / loopFramesPerSecond;
            if (!switched && animation.Unfactored != 0 && !unfactored)
                cycleStart = now - (float)(Elapsed(now - cycleStart, true) / framesPerSecond);
            double elapsed = Elapsed(now - cycleStart, unfactored);
            double release = float.IsInfinity(releaseTime) ? double.PositiveInfinity
                : (releaseTime - cycleStart) * framesPerSecond;
            int2 clip = C3AnimationCycles.ClipAt(ref animationCycles, cycle, state, elapsed, release, out double clipStart,
                out double nextClip);
            if (clip.y == 0) clip = ClipFor(animation.Clips, tag);
            // Clip boundaries can cross a view tick without a state update.
            nextTick = !double.IsInfinity(nextClip) && clock.TicksPerSecond != 0
                ? clock.PresentedTick + (Seconds(nextClip) - (now - cycleStart)) * clock.TicksPerSecond
                : double.PositiveInfinity;
            // So can the presented tick passing a lowering's start or end or
            // a shot's release, which no record marks: a unit standing through
            // a lowering would otherwise walk on the spot, or one that only
            // turns never draw it.
            nextTick = math.min(nextTick, math.min(tagChangeTick, stateChangeTick));
            float clipRate = unfactored && clipStart >= headFrames ? loopRate : rate;
            float playbackRate = playOnce || !double.IsInfinity(nextClip) ? -clipRate : clipRate;
            float clipStartTime = cycleStart + (float)Seconds(clipStart);
            if (!switched && animation.Current.y == clip.x && animation.Current.w == clip.y &&
                animation.Current.z == playbackRate && animation.RenderedKind == (byte)tag)
                return false;

            // Steps within a cycle follow each other uncut; a switch blends
            // or cuts as the unit script does (C3UnitAnimation.Cuts).
            if (switched)
            {
                int blendFrames = 0;
                float frameSeconds = C3AnimationCycles.IsWalk(state) || state is >= C3AnimationCycleState.Death and <= C3AnimationCycleState.DeathWeapon3
                    ? animation.IntervalSeconds / rate
                    : animation.IntervalSeconds;
                if (!editing && !C3UnitAnimation.Cuts(previous, state, animation.Transitioning != 0))
                    animation.BlendSource = BlendWindow(animation.Current, now, animation.IntervalSeconds,
                        frameSeconds, out blendFrames);
                animation.Transition = new float2(now, blendFrames * frameSeconds);
                animation.BlendSourceKind = animation.RenderedKind;
                animation.State = (byte)state;
                animation.Cycle = (short)cycle;
                animation.CycleStart = cycleStart;
            }

            animation.RenderedKind = (byte)tag;
            animation.CycleStart = cycleStart;
            animation.Unfactored = (byte)(unfactored ? 1 : 0);
            animation.Transitioning = (byte)(cycle >= 0 && animationCycles.Cycles[cycle].From != state &&
                clipStart < C3AnimationCycles.Frames(ref animationCycles, cycle) ? 1 : 0);
            animation.Current = new float4(clipStartTime, clip.x, playbackRate, clip.y);
            EntityManager.SetComponentData(root, animation);
            ApplyAnimationToParts(root, animation, tag);
            return true;
        }

        // An animated object without an ACL plays its clip for the state.
        private bool UpdateLegacyAnimation(Entity root, C3ObjectAnimationRuntime animation,
            C3RenderedAnimationKind tag, float now, bool editing)
        {
            int2 clip = tag == C3RenderedAnimationKind.Dead
                ? DeathClip(animation.WeaponDeathClips, ClipFor(animation.Clips, tag), DeathWeapon(root))
                : ClipFor(animation.Clips, tag);
            if (animation.RenderedKind == (byte)tag && animation.Current.y == clip.x && animation.Current.w == clip.y)
                return false;
            int blendFrames = 0;
            if (!editing)
                animation.BlendSource = BlendWindow(animation.Current, now, animation.IntervalSeconds,
                    animation.IntervalSeconds, out blendFrames);
            animation.BlendSourceKind = animation.RenderedKind;
            animation.RenderedKind = (byte)tag;
            animation.Current = new float4(now, clip.x, 1f, clip.y);
            animation.Transition = new float2(now, blendFrames * animation.IntervalSeconds);
            EntityManager.SetComponentData(root, animation);
            ApplyAnimationToParts(root, animation, tag);
            return true;
        }

        // The state the unit script switches to for what the replica shows,
        // the server tick it started at where the server times it, and the
        // frame interval it plays at: an attack at its weapon's, a walk at the
        // walkintervalfactor, a death at its random factor.
        private C3AnimationCycleState AnimationTarget(Entity root, C3ReplicaClock clock, ref C3AnimationCyclesBlob animationCycles,
            ref C3GameplayDefinitionBlob definition, in C3ObjectAnimationRuntime animation,
            C3RenderedAnimationKind tag, float now, out float anchor, out bool anchored, out float releaseTime,
            out int intervalMilliseconds, out bool playOnce, out bool approaching, out double changeTick)
        {
            changeTick = double.PositiveInfinity;
            anchor = now;
            anchored = false;
            releaseTime = float.PositiveInfinity;
            playOnce = false;
            int actorMilliseconds = (int)math.round(animation.IntervalSeconds * 1000f);
            bool hasCombat = EntityManager.HasComponent<C3CombatRuntime>(root);
            C3CombatRuntime combat = hasCombat ? EntityManager.GetComponentData<C3CombatRuntime>(root) : default;
            approaching = hasCombat && combat.Phase == C3CombatPhase.Approaching;
            if (tag == C3RenderedAnimationKind.Dead)
            {
                byte weapon = DeathWeapon(root);
                var weaponDeath = (C3AnimationCycleState)((int)C3AnimationCycleState.DeathWeapon1 + math.max(weapon - 1, 0));
                double deathTick = EntityManager.HasComponent<C3LifeState>(root) &&
                    !EntityManager.GetComponentData<C3LifeState>(root).IsAlive
                        ? EntityManager.GetComponentData<C3LifeState>(root).DeathTick
                        : EntityManager.HasComponent<C3CombatPresentationCue>(root)
                            ? EntityManager.GetComponentData<C3CombatPresentationCue>(root).Tick : 0;
                anchor = TickTime(clock, now, deathTick);
                anchored = true;
                playOnce = true;
                intervalMilliseconds = C3AnimationCycles.FactorInterval(actorMilliseconds,
                    DeathIntervalFactor(EntityManager.GetComponentData<WorldEntityIdentity>(root).Id.Value));
                return weapon > 0 && C3AnimationCycles.Has(ref animationCycles, weaponDeath) ? weaponDeath : C3AnimationCycleState.Death;
            }

            if (tag == C3RenderedAnimationKind.Attacking && hasCombat)
            {
                anchor = TickTime(clock, now, combat.StartTick);
                anchored = true;
                playOnce = true;
                if (combat.ReleaseState == C3CombatReleaseState.Released)
                    releaseTime = TickTime(clock, now, combat.ReleaseTick);
                intervalMilliseconds = AnimationWeapon(root, combat.WeaponSlot).AnimationIntervalMilliseconds;
                return C3AnimationCycles.Attack(combat.WeaponSlot);
            }

            C3AnimationCycleState work = tag switch
            {
                C3RenderedAnimationKind.GatheringWood => C3AnimationCycleState.WorkWood,
                C3RenderedAnimationKind.GatheringStone => C3AnimationCycleState.WorkStone,
                C3RenderedAnimationKind.GatheringFood => C3AnimationCycleState.WorkFood,
                C3RenderedAnimationKind.Building => C3AnimationCycleState.Construct,
                _ => C3AnimationCycleState.None
            };
            C3AnimationCycleState carrying = tag switch
            {
                C3RenderedAnimationKind.WalkingWithWood or C3RenderedAnimationKind.IdleWithWood => C3AnimationCycleState.IdleWood,
                C3RenderedAnimationKind.WalkingWithFood or C3RenderedAnimationKind.IdleWithFood => C3AnimationCycleState.IdleFood,
                C3RenderedAnimationKind.WalkingWithStone or C3RenderedAnimationKind.IdleWithStone => C3AnimationCycleState.IdleStone,
                _ => C3AnimationCycleState.None
            };
            // A walk off the stance lowers the weapon first, and a charge
            // raises it: the server holds the unit from the tick it starts.
            bool lowering = hasCombat && combat.UnprepareSlot != 0 && combat.ReadySlot == 0 &&
                clock.PresentedTick >= combat.UnprepareStartTick && clock.PresentedTick < combat.UnprepareEndTick;
            bool charging = hasCombat && combat.ChargeReadyTick != 0 &&
                combat.Phase is C3CombatPhase.Approaching or C3CombatPhase.Turning;
            bool walks = tag is C3RenderedAnimationKind.Moving or C3RenderedAnimationKind.WalkingWithWood or
                C3RenderedAnimationKind.WalkingWithFood or C3RenderedAnimationKind.WalkingWithStone ||
                hasCombat && C3AnimationCycles.CombatWalks(combat.Phase, tag == C3RenderedAnimationKind.Idle);
            bool moving = walks || lowering;
            // Only a lowering that decides the walk is worth a later look.
            if (!walks && hasCombat && combat.UnprepareSlot != 0 && combat.ReadySlot == 0)
            {
                if (clock.PresentedTick < combat.UnprepareStartTick) changeTick = combat.UnprepareStartTick;
                else if (clock.PresentedTick < combat.UnprepareEndTick) changeTick = combat.UnprepareEndTick;
            }
            byte stance = !hasCombat ? (byte)0 : charging ? (byte)(combat.WeaponSlot + 1) : combat.ReadySlot;
            C3AnimationCycleState state = C3AnimationCycles.Select(ref animationCycles, moving, work, carrying, stance, (C3AnimationCycleState)animation.State);
            if (lowering || charging)
            {
                anchor = TickTime(clock, now, lowering ? combat.UnprepareStartTick : combat.ChargeStartTick);
                anchored = true;
            }

            intervalMilliseconds = C3AnimationCycles.IntervalMilliseconds(ref animationCycles, state, definition.WalkAnimationRate);
            return state;
        }

        private static float TickTime(C3ReplicaClock clock, float now, double tick) =>
            clock.IsSynchronized == 0 || clock.TicksPerSecond == 0 || tick == 0 || clock.PresentedTick <= tick
                ? now
                : now - (float)((clock.PresentedTick - tick) / clock.TicksPerSecond);

        // The server applies the Attacking activity a wind-up requests on the
        // next tick, so a release from the ready stance (wind-up and release
        // in one tick) reaches the view tick one tick before its activity.
        // changeTick: the presented tick at which that ends, else infinity.
        private C3RenderedAnimationKind ResolveAnimationKind(Entity root, C3ReplicaClock clock, out double changeTick)
        {
            changeTick = double.PositiveInfinity;
            C3RenderedAnimationKind kind = C3AnimationStateDirtyCommands.Resolve(EntityManager, root);
            if (kind != C3RenderedAnimationKind.Idle || !EntityManager.HasComponent<C3CombatRuntime>(root))
                return kind;
            C3CombatRuntime combat = EntityManager.GetComponentData<C3CombatRuntime>(root);
            if (combat.Phase != C3CombatPhase.Recovering || combat.ReleaseState != C3CombatReleaseState.Released ||
                clock.PresentedTick >= combat.ReleaseTick + 1.0)
                return kind;
            changeTick = combat.ReleaseTick + 1.0;
            return C3RenderedAnimationKind.Attacking;
        }

        private byte DeathWeapon(Entity root) => EntityManager.HasComponent<C3LifeState>(root)
            ? EntityManager.GetComponentData<C3LifeState>(root).DeathWeapon
            : (byte)0;

        // The weapon drawn at death picks death{slot} where the model has it.
        internal static int2 DeathClip(FixedList32Bytes<int2> weaponDeathClips, int2 death, byte deathWeapon) =>
            deathWeapon > 0 && deathWeapon <= weaponDeathClips.Length && weaponDeathClips[deathWeapon - 1].y > 0
                ? weaponDeathClips[deathWeapon - 1]
                : death;

        // Units die at 0.7 to 1.3 times their animation interval so the dead
        // of one volley fall out of step. The original draws it from the
        // unsynchronized random; the entity id does.
        internal static float DeathIntervalFactor(ulong entityId) =>
            0.7f + Unity.Mathematics.Random.CreateFromIndex(
                math.hash(new uint2((uint)entityId, (uint)(entityId >> 32)))).NextFloat() * 0.6f;

        // The frames of the outgoing clip the original fades out over, from
        // the one the shader draws for `timing` now (C3ObjectSkinning.hlsl),
        // as a clip that plays once at the new frame rate (the object's 6-8
        // window): up to 8 frames, ending at the clip's last; with fewer than
        // 6 left, 6 frames that end there, or the clip's first 6 when 3 or
        // fewer are left.
        internal static float4 BlendWindow(float4 timing, float now, float intervalSeconds, float frameSeconds,
            out int frames)
        {
            int last = math.max((int)timing.w, 1) - 1;
            float frame = math.max(now - timing.x, 0f) * math.abs(timing.z) / math.max(intervalSeconds, 0.001f);
            frame = timing.z < 0f ? math.min(frame, last) : frame - math.floor(frame / (last + 1)) * (last + 1);
            int current = math.min((int)math.floor(frame), last);
            int length = math.min(MaximumBlendFrames, last);
            int minimum = math.min(MinimumBlendFrames, length);
            frames = math.min(length, last - current);
            int start = current;
            if (frames < minimum)
            {
                start = frames > minimum * 0.5f ? current - (minimum - frames) : 0;
                frames = minimum;
            }

            return new float4(now, timing.y + start, -intervalSeconds / math.max(frameSeconds, 0.001f), frames + 1);
        }

        private ref C3WeaponMountBlob AnimationWeapon(Entity root, byte slot)
        {
            var catalog = gameplayCatalogs.GetSingleton<C3NationUnitCatalogReference>().Blob;
            ref C3GameplayDefinitionBlob definition = ref catalog.Value.DefinitionAt(
                EntityManager.GetComponentData<C3NationUnitIndex>(root).BlobArrayIndex);
            return ref C3CombatDefinitions.WeaponAt(ref definition, slot);
        }

        // A loop's random start, where the engine offsets it. The entity id
        // stands in for the original's random, as above.
        internal static float LoopPhaseSeconds(
            ulong entityId,
            int frameCount,
            float playbackRate,
            float intervalSeconds)
        {
            if (playbackRate <= 0f) return 0f;
            float phase = Unity.Mathematics.Random.CreateFromIndex(
                math.hash(new uint2((uint)entityId, (uint)(entityId >> 32)))).NextFloat();
            return phase * frameCount * intervalSeconds / playbackRate;
        }

        // The parts take the root's state in a job after the roots are
        // resolved; a root resolved twice in a frame writes its last state.
        private void ApplyAnimationToParts(
            Entity root,
            C3ObjectAnimationRuntime animation,
            C3RenderedAnimationKind rendered)
        {
            long started = SectionStart();
            if (EntityManager.HasBuffer<LinkedEntityGroup>(root))
            {
                var write = new PartAnimationWrite
                {
                    Root = root,
                    Current = animation.Current,
                    BlendSource = animation.BlendSource,
                    Transition = animation.Transition,
                    RootClips = PartsRootClips(animation),
                    Rendered = rendered,
                    BlendSourceKind = (C3RenderedAnimationKind)animation.BlendSourceKind,
                    DeathWeapon = DeathWeapon(root),
                    GatheringTool = GatheringToolFor(rendered),
                    Hidden = !presentationActive ||
                        EntityManager.HasComponent<C3UnitActivity>(root) &&
                        EntityManager.GetComponentData<C3UnitActivity>(root).Kind == C3UnitActivityKind.Interior,
                    DeadBuilding = EntityManager.HasComponent<C3Building>(root) &&
                        EntityManager.HasComponent<C3LifeState>(root) &&
                        !EntityManager.GetComponentData<C3LifeState>(root).IsAlive
                };
                if (partWriteIndex.TryGetValue(root, out int index)) partWrites[index] = write;
                else
                {
                    partWriteIndex.Add(root, partWrites.Length);
                    partWrites.Add(write);
                }
            }
            if (sections != null) partsTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
        }

        // In a system update the job joins the system's dependency, which
        // whatever reads the parts next waits for; outside one it completes.
        private void ScheduleAnimationParts(bool inUpdate)
        {
            if (partWrites.Length == 0) return;
            if (!inUpdate) EntityManager.CompleteAllTrackedJobs();
            NativeArray<PartAnimationWrite> writes = partWrites.ToArray(Allocator.TempJob);
            partWrites.Clear();
            partWriteIndex.Clear();
            JobHandle written = new WriteAnimationPartsJob
            {
                Writes = writes,
                Groups = GetBufferLookup<LinkedEntityGroup>(true),
                Parts = GetComponentLookup<C3RenderPart>(true),
                PartClips = GetComponentLookup<C3RenderPartAnimation>(true),
                Openings = GetComponentLookup<C3OpeningPart>(true),
                Tools = GetComponentLookup<C3GatheringToolRenderVariant>(true),
                States = GetComponentLookup<C3AnimationState>(),
                BlendSources = GetComponentLookup<C3AnimationBlendSource>(),
                Transitions = GetComponentLookup<C3AnimationTransition>(),
                Meshes = GetComponentLookup<MaterialMeshInfo>()
            }.Schedule(writes.Length, 16, inUpdate ? Dependency : default);
            written = writes.Dispose(written);
            if (inUpdate) Dependency = written;
            else written.Complete();
        }

        private struct PartAnimationWrite
        {
            public Entity Root;
            public float4 Current;
            public float4 BlendSource;
            public float2 Transition;
            public FixedList128Bytes<int2> RootClips;
            public C3RenderedAnimationKind Rendered;
            public C3RenderedAnimationKind BlendSourceKind;
            public byte DeathWeapon;
            // The tool the root's clip shows, and whether its gathering
            // tool parts are hidden whatever the clip (RenderPartIsVisible).
            public C3GatheringToolVariant GatheringTool;
            public bool Hidden;
            public bool DeadBuilding;
        }

        // Each root's parts are its own, so roots write in parallel.
        [BurstCompile]
        private struct WriteAnimationPartsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<PartAnimationWrite> Writes;
            [ReadOnly] public BufferLookup<LinkedEntityGroup> Groups;
            [ReadOnly] public ComponentLookup<C3RenderPart> Parts;
            [ReadOnly] public ComponentLookup<C3RenderPartAnimation> PartClips;
            [ReadOnly] public ComponentLookup<C3OpeningPart> Openings;
            [ReadOnly] public ComponentLookup<C3GatheringToolRenderVariant> Tools;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3AnimationState> States;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3AnimationBlendSource> BlendSources;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3AnimationTransition> Transitions;
            [NativeDisableParallelForRestriction] public ComponentLookup<MaterialMeshInfo> Meshes;

            public void Execute(int index)
            {
                PartAnimationWrite write = Writes[index];
                if (!Groups.TryGetBuffer(write.Root, out DynamicBuffer<LinkedEntityGroup> group)) return;
                for (int member = 0; member < group.Length; member++)
                {
                    Entity entity = group[member].Value;
                    if (!Parts.HasComponent(entity) || !PartClips.TryGetComponent(entity, out C3RenderPartAnimation clips) ||
                        Openings.HasComponent(entity) || clips.LoopsIndependently || !States.HasComponent(entity))
                        continue;
                    States[entity] = new C3AnimationState
                    {
                        Value = PartAnimationState(write.Current, write.RootClips, clips, write.Rendered, write.DeathWeapon)
                    };
                    BlendSources[entity] = new C3AnimationBlendSource
                    {
                        Value = PartAnimationState(write.BlendSource, write.RootClips, clips, write.BlendSourceKind,
                            write.DeathWeapon)
                    };
                    Transitions[entity] = new C3AnimationTransition { Value = new float4(write.Transition, 0f, 0f) };
                    if (Tools.TryGetComponent(entity, out C3GatheringToolRenderVariant tool) && Meshes.HasComponent(entity))
                    {
                        Meshes.SetComponentEnabled(entity, !write.Hidden &&
                            !(write.DeadBuilding && Parts[entity].IsMain == 0) &&
                            write.GatheringTool != C3GatheringToolVariant.None && tool.Value == write.GatheringTool);
                    }
                }
            }
        }

        // The tool for a clip depends only on the catalog's names: each
        // kind's is found once per catalog.
        private C3GatheringToolVariant GatheringToolFor(C3RenderedAnimationKind kind)
        {
            if (!ReferenceEquals(gatheringToolsCatalog, catalog))
            {
                gatheringTools.Clear();
                gatheringToolsCatalog = catalog;
            }
            if (!gatheringTools.TryGetValue(kind, out C3GatheringToolVariant tool))
                gatheringTools[kind] = tool = GatheringToolFor(kind, catalog?.AnimationNames ?? default);
            return tool;
        }

        private readonly Dictionary<C3RenderedAnimationKind, C3GatheringToolVariant> gatheringTools = new();
        private C3ReplicaRenderCatalog? gatheringToolsCatalog;

        // The root table its parts compare theirs with: none when it is a
        // child's, so a part that shares it still plays its own clip.
        internal static FixedList128Bytes<int2> PartsRootClips(in C3ObjectAnimationRuntime animation) =>
            animation.ChildTable != 0 ? default : animation.Clips;

        // A part animated by the root's own frame table plays the clip the
        // root resolved, including the weapon's prepare{slot} and
        // attack{slot} and the drawn idle{slot} stance; a part with its own
        // table plays its clip for the kind.
        internal static float4 PartAnimationState(
            float4 timing,
            FixedList128Bytes<int2> rootClips,
            C3RenderPartAnimation clips,
            C3RenderedAnimationKind kind,
            byte deathWeapon)
        {
            if (clips.Clips == rootClips) return timing;
            int2 clip = kind == C3RenderedAnimationKind.Dead
                ? DeathClip(clips.WeaponDeathClips, ClipFor(clips.Clips, kind), deathWeapon)
                : ClipFor(clips.Clips, kind);
            timing.y = clip.x;
            timing.w = math.max(clip.y, 1);
            return timing;
        }

        internal static int2 ClipFor(
            FixedList128Bytes<int2> clips,
            C3RenderedAnimationKind kind)
        {
            int index = (int)kind;
            return index >= 0 && index < clips.Length
                ? clips[index]
                : new int2(0, 1);
        }

        private void SetRenderPartsEnabled(bool value)
        {
            if (!World.IsCreated)
            {
                return;
            }

            using EntityQuery query = EntityManager.CreateEntityQuery(
                new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<C3PresentationRenderEntity>(),
                        ComponentType.ReadOnly<MaterialMeshInfo>()
                    },
                    Options = EntityQueryOptions.IgnoreComponentEnabledState
                });
            using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                bool enabled = value;
                if (enabled && EntityManager.HasComponent<C3RenderPart>(entity))
                {
                    C3RenderPart part = EntityManager.GetComponentData<
                        C3RenderPart>(entity);
                    enabled = RenderPartIsVisible(part.Root, entity);
                }

                EntityManager.SetComponentEnabled<MaterialMeshInfo>(entity, enabled);
            }
        }

        private void RefreshPartVisibility(Entity root)
        {
            DynamicBuffer<LinkedEntityGroup> group = EntityManager
                .GetBuffer<LinkedEntityGroup>(root);
            foreach (LinkedEntityGroup member in group)
            {
                Entity renderPart = member.Value;
                if (!EntityManager.HasComponent<C3RenderPart>(renderPart) ||
                    !EntityManager.HasComponent<MaterialMeshInfo>(
                        renderPart))
                {
                    continue;
                }

                EntityManager.SetComponentEnabled<MaterialMeshInfo>(
                    renderPart,
                    RenderPartIsVisible(root, renderPart));
            }
        }

        // Whether any ferry has its ladder down on this client.
        public bool AnyLadderDown => !ladders.IsEmpty;

        private bool RenderPartIsVisible(
            Entity root,
            Entity renderPart,
            C3RenderedAnimationKind? rendered = null)
        {
            if (!presentationActive ||
                EntityManager.HasComponent<C3UnitActivity>(root) &&
                EntityManager.GetComponentData<C3UnitActivity>(root).Kind ==
                    C3UnitActivityKind.Interior)
            {
                return false;
            }

            // The original's building death hides attached objects, including the mill blades.
            if (EntityManager.HasComponent<C3Building>(root) &&
                EntityManager.HasComponent<C3LifeState>(root) &&
                !EntityManager.GetComponentData<C3LifeState>(root).IsAlive &&
                EntityManager.GetComponentData<C3RenderPart>(renderPart).IsMain == 0)
            {
                return false;
            }
            if (EntityManager.HasComponent<C3GatheringToolRenderVariant>(
                    renderPart))
            {
                C3GatheringToolVariant desired = GatheringToolFor(
                    rendered ?? C3AnimationStateDirtyCommands.Resolve(EntityManager, root),
                    catalog?.AnimationNames ?? default);
                return desired != C3GatheringToolVariant.None &&
                    EntityManager.GetComponentData<
                        C3GatheringToolRenderVariant>(renderPart).Value == desired;
            }

            return !EntityManager.HasComponent<C3ConstructionRenderVariant>(
                    renderPart) ||
                ConstructionVariantIsVisible(root, renderPart);
        }

        private bool ConstructionVariantIsVisible(Entity root, Entity renderPart)
        {
            if (!EntityManager.Exists(root) ||
                !EntityManager.HasComponent<C3ConstructionSite>(root))
            {
                return false;
            }

            C3ConstructionSite site = EntityManager.GetComponentData<
                C3ConstructionSite>(root);
            byte desired = site.Status == C3ConstructionStatus.Complete
                ? (byte)4
                : site.VisualStage;
            return EntityManager.GetComponentData<C3ConstructionRenderVariant>(
                renderPart).Value == desired;
        }

        // The tool a peasant's first child shows for the clip the original
        // plays in that state; none for any other.
        private static C3GatheringToolVariant GatheringToolFor(
            C3RenderedAnimationKind animation, in C3AnimationNames names)
        {
            string? plays = C3ReplicaRenderBinder.Role(names.Presentation, animation).Plays;
            if (string.IsNullOrEmpty(plays)) return C3GatheringToolVariant.None;
            foreach (C3PeasantTool tool in names.PeasantTools ?? System.Array.Empty<C3PeasantTool>())
                if (tool.Clip.Equals(plays, System.StringComparison.OrdinalIgnoreCase))
                    return C3GatheringTools.Variant(tool.Actor);
            return C3GatheringToolVariant.None;
        }

    }
}
