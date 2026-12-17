// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Objects;
using C3Presentation;
using C3Terrain;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Audio
{
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ClientTemporalSamplingSystem))]
    [UpdateAfter(typeof(C3AnimationCallbackSystem))]
    [UpdateAfter(typeof(C3SelectionSystem))]
    [UpdateAfter(typeof(C3ReplicaCombatPresentationSystem))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    internal partial class C3ClientAudioPresentationSystem : SystemBase
    {
        private readonly C3SoundRequestAggregator requests = new();
        private readonly List<C3SoundPlay> plays = new();
        private readonly System.Random variantPicks = new();
        private readonly C3WalkingSoundCounters walkingSounds = new();
        private readonly HashSet<string> selectionFamilies = new();
        private IReadOnlyList<string> nationSids =
            Array.Empty<string>();
        // Each nation's music (C3NationDefinition.Music), by nation id.
        private Dictionary<string, string> nationMusic =
            new(StringComparer.OrdinalIgnoreCase);
        private C3AudioProcessLease? process;
        private C3AudioCueResolver? cueResolver;
        private C3AmbientDirector? ambient;
        private UnitControlView? unitControl;
        private C3AnimationCallbackSystem? animationCallbacks;
        private C3ReplicaCombatPresentationSystem? combat;
        private C3ClientReplicationReceiveSystem? replication;
        private EntityQuery localPlayers;
        private EntityQuery ambientBuildings;
        private EntityQuery ambientTerrain;
        private EntityQuery walkingUnits;
        private EntityQuery selectedEntities;
        private NativeList<Walker> walkers;
        private int selectionConfirmationVersion;
        private ulong lastEventSequence;
        private uint eventRestarts;
        private float walkingCounterElapsed;
        private int walkingProgressTick;
        private uint localVariantSequence;
        private Camera? listenerCamera;
        private C3TerrainCameraController? listenerController;
        private bool active;

        public void Configure(
            C3AudioProcessLease sourceProcess,
            WorldBootstrap bootstrap,
            C3AnimationCallbackSystem sourceAnimationCallbacks,
            C3ReplicaCombatPresentationSystem sourceCombat,
            UnitControlView sourceUnitControl)
        {
            process = sourceProcess;
            nationSids =
                bootstrap.Catalogs.NationSids;
            nationMusic = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (bootstrap.Catalogs.Data is C3World.C3GameplayData data)
            {
                foreach (C3World.C3NationDefinition nation in data.Nations)
                {
                    if (!string.IsNullOrEmpty(nation.Music))
                    {
                        nationMusic[nation.Id] = nation.Music!;
                    }
                }
            }
            cueResolver = new C3AudioCueResolver(bootstrap,
                C3WorldCatalogAccess.Get(EntityManager).NationUnits);
            ambient = new C3AmbientDirector(
                sourceProcess.Catalog,
                sourceProcess.Voices,
                EntityManager,
                ambientBuildings,
                ambientTerrain,
                cueResolver);
            unitControl = sourceUnitControl;
            animationCallbacks = sourceAnimationCallbacks;
            replication = World.GetExistingSystemManaged<
                C3ClientReplicationReceiveSystem>();
            sourceUnitControl.InterfaceCancelled += OnInterfaceCancelled;
            sourceUnitControl.ConstructionPlaced += OnConstructionPlaced;
            sourceUnitControl.MoveOrdered += OnMoveOrdered;
            sourceAnimationCallbacks.Reached += OnAnimationReached;
            combat = sourceCombat;
            sourceCombat.SoundCued += OnCombatSound;
        }

        public void SetPresentationActive(bool value)
        {
            active = value;
            if (!value)
            {
                return;
            }

            C3AudioProcessLease audio = Process;
            string countrySid = nationSids.Count > 0
                ? nationSids[0]
                : string.Empty;
            C3ReplicaBootstrap? bootstrap = World.GetExistingSystemManaged<
                C3ClientContentStreamingSystem>()?.Bootstrap;
            if (bootstrap != null)
            {
                foreach (WorldParticipant participant in
                         bootstrap.Blueprint.Participants)
                {
                    if (participant.SlotId == LocalPlayer.PrimarySlot)
                    {
                        countrySid = participant.CountrySid;
                        break;
                    }
                }
            }

            var music = new List<string>(nationSids.Count);
            foreach (string nation in nationSids)
            {
                if (nationMusic.TryGetValue(nation, out string? track))
                {
                    music.Add(track);
                }
            }

            audio.BeginGameplay(music,
                nationMusic.TryGetValue(countrySid, out string? local) ? local : string.Empty);
            ambient?.Start();
        }

        // The player this client joined as; empty before the join.
        private C3LocalPlayer LocalPlayer =>
            localPlayers.TryGetSingleton(out C3LocalPlayer local) ? local : default;

        protected override void OnCreate()
        {
            localPlayers = GetEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
            ambientBuildings = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ConstructionSite, C3LifeState,
                    C3NationUnitIndex, LocalTransform>()
                .Build(this);
            ambientTerrain = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            walkingUnits = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3UnitActivity, LocalTransform,
                    C3NationUnitIndex>()
                .Build(this);
            selectedEntities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Selected, C3NationUnitIndex>()
                .Build(this);
            walkers = new NativeList<Walker>(64, Allocator.Persistent);
        }

        protected override void OnUpdate()
        {
            if (!active || process == null || cueResolver == null)
            {
                return;
            }

            Camera? camera = Camera.main;
            C3GroundProjection? ground = camera != null ? ListenerGround(camera) : null;
            ProcessEvents();
            UpdateWalkingSounds(camera);
            PlayWorldSounds(camera, ground);
            UpdateSelectionSound();
            ambient?.Update(camera, ground);
            // Match results play no cue and change no music: the original has
            // none.
        }

        protected override void OnDestroy()
        {
            if (unitControl != null)
            {
                unitControl.InterfaceCancelled -= OnInterfaceCancelled;
                unitControl.ConstructionPlaced -= OnConstructionPlaced;
                unitControl.MoveOrdered -= OnMoveOrdered;
            }

            if (animationCallbacks != null)
            {
                animationCallbacks.Reached -= OnAnimationReached;
            }

            if (combat != null)
            {
                combat.SoundCued -= OnCombatSound;
            }

            if (walkers.IsCreated) walkers.Dispose();
            ambient?.Dispose();
            ambient = null;
            process?.Dispose();
            process = null;
            cueResolver = null;
            unitControl = null;
            animationCallbacks = null;
            combat = null;
            replication = null;
            nationSids = Array.Empty<string>();
            nationMusic.Clear();
            active = false;
        }

        private C3AudioProcessLease Process => process ??
            throw new InvalidOperationException(
                "The client audio presentation is not configured.");

        private void ProcessEvents()
        {
            if (!SystemAPI.HasSingleton<C3ClientEventTrackState>())
            {
                return;
            }

            Entity eventEntity = SystemAPI.GetSingletonEntity<
                C3ClientEventTrackState>();
            uint restarts = EntityManager.GetComponentData<C3ClientEventTrackState>(eventEntity).Restarts;
            if (restarts != eventRestarts)
            {
                eventRestarts = restarts;
                lastEventSequence = 0;
            }

            DynamicBuffer<C3VisualEvent> events = EntityManager.GetBuffer<
                C3VisualEvent>(eventEntity);
            using NativeArray<C3VisualEvent> snapshot = events.ToNativeArray(
                Allocator.Temp);
            foreach (C3VisualEvent entry in snapshot)
            {
                C3ReplicatedEvent value = entry.Value;
                if (value.Sequence <= lastEventSequence)
                {
                    continue;
                }

                lastEventSequence = value.Sequence;
                if (value.Kind == C3ReplicatedEventKind.AttackStarted)
                {
                    continue;
                }

                if (value.Kind == C3ReplicatedEventKind.MeleeRelease)
                {
                    ProcessMeleeRelease(value);
                    continue;
                }

                if ((value.Kind is
                        C3ReplicatedEventKind.ConstructionCompleted or
                        C3ReplicatedEventKind.ResearchCompleted) &&
                    !EntityOwnedByLocalPlayer(value.SourceEntityId))
                {
                    continue;
                }

                C3AudioCue cue = cueResolver!.Resolve(
                    value,
                    DefinitionId(value.SourceEntityId),
                    DefinitionId(value.TargetEntityId));
                if (!cue.IsValid)
                {
                    continue;
                }

                if (value.Kind is
                    C3ReplicatedEventKind.ConstructionCompleted or
                    C3ReplicatedEventKind.ResearchCompleted)
                {
                    PlayLocal(cue);
                    continue;
                }

                Hear(cue, value.Position);
            }
        }

        // The blow sounds at its source; the event carries no position.
        private void ProcessMeleeRelease(C3ReplicatedEvent value)
        {
            C3ClientReplicationReceiveSystem? receive = replication;
            if (receive == null ||
                !receive.TryGetEntity(value.SourceEntityId, out Entity source) ||
                !EntityManager.Exists(source) ||
                !EntityManager.HasComponent<C3NationUnitIndex>(source) ||
                !EntityManager.HasComponent<LocalTransform>(source))
            {
                return;
            }

            C3AudioCue cue = cueResolver!.MeleeRelease(
                EntityManager.GetComponentData<C3NationUnitIndex>(source).Value,
                value.WeaponSlot);
            Hear(cue, EntityManager.GetComponentData<LocalTransform>(source).Position);
        }

        // The alarm C3MatchNotices raises.
        // An ally's ping. A burst rings once: a ping within the gap of the
        // last one heard stays silent.
        public void PlayPing()
        {
            if (!PingSounds(ref lastPingSound, UnityEngine.Time.realtimeSinceStartupAsDouble)) return;
            PlayLocal("ping", C3AudioBus.Interface);
        }

        internal const double PingSoundGapSeconds = 1.5;
        private double lastPingSound = double.NegativeInfinity;

        internal static bool PingSounds(ref double last, double now)
        {
            if (now - last < PingSoundGapSeconds) return false;
            last = now;
            return true;
        }

        public void PlayAlarm()
        {
            PlayLocal("alarm", C3AudioBus.Interface);
            Process.Music.NotifyAlarm(UnityEngine.Time.time);
        }

        private bool EntityOwnedByLocalPlayer(ulong entityId)
        {
            C3ClientReplicationReceiveSystem? receive = replication;
            if (receive == null ||
                !receive.TryGetEntity(entityId, out Entity entity) ||
                !EntityManager.Exists(entity) ||
                !EntityManager.HasComponent<WorldEntityOwner>(entity))
            {
                return false;
            }

            return LocalPlayer.Controls.Contains(
                EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId);
        }

        private uint DefinitionId(ulong entityId)
        {
            C3ClientReplicationReceiveSystem? receive = replication;
            if (entityId == 0 || receive == null ||
                !receive.TryGetEntity(entityId, out Entity entity) ||
                !EntityManager.Exists(entity) ||
                !EntityManager.HasComponent<C3NationUnitIndex>(entity))
            {
                return 0;
            }

            return EntityManager.GetComponentData<C3NationUnitIndex>(
                entity).Value;
        }

        private void UpdateSelectionSound()
        {
            int currentVersion = SystemAPI.TryGetSingleton(out C3SelectionView view)
                ? view.ConfirmationVersion : 0;
            if (currentVersion == selectionConfirmationVersion)
            {
                return;
            }

            selectionConfirmationVersion = currentVersion;
            using NativeArray<Entity> entities = selectedEntities.ToEntityArray(
                Allocator.Temp);
            selectionFamilies.Clear();
            foreach (Entity entity in entities)
            {
                uint definitionId = EntityManager.GetComponentData<
                    C3NationUnitIndex>(entity).Value;
                C3AudioCue cue = cueResolver!.Selection(definitionId);
                if (cue.IsValid && selectionFamilies.Add(cue.Family))
                {
                    PlayLocal(cue);
                }
            }
        }

        private void UpdateWalkingSounds(Camera? camera)
        {
            if (SystemAPI.HasSingleton<C3MatchTime>() &&
                SystemAPI.GetSingleton<C3MatchTime>().IsPaused != 0)
            {
                walkingCounterElapsed = 0f;
                return;
            }

            walkingCounterElapsed += SystemAPI.Time.DeltaTime;
            if (walkingCounterElapsed <= 0.09f)
            {
                return;
            }

            // The original stores the current time here instead of retaining the
            // excess, so one slow frame cannot produce several counter passes.
            walkingCounterElapsed = 0f;
            walkingProgressTick++;
            if (walkingProgressTick % 3 != 0)
            {
                return;
            }

            walkingSounds.Clear();
            if (camera == null || !TryGetWalkingFrustum(
                    camera,
                    out Vector2 frustumCenter,
                    out float frustumRadius))
            {
                return;
            }

            foreach (Walker walker in FindWalkers(new Unity.Mathematics.float2(frustumCenter.x, frustumCenter.y),
                         frustumRadius))
                walkingSounds.Add(cueResolver!.Walking(walker.DefinitionId, walker.CarryingStone), walker.Distance);

            walkingSounds.Flush(
                process!.Catalog,
                process.Voices,
                frustumRadius);
        }

        // Valid until the next call. A chunk job refuses Temp containers, so
        // the list persists across passes.
        internal NativeArray<Walker> FindWalkers(Unity.Mathematics.float2 center, float radius)
        {
            walkingUnits.CompleteDependency();
            walkers.Clear();
            new CollectWalkers
            {
                Fog = Fog,
                Center = center,
                Radius = radius,
                Activity = GetComponentTypeHandle<C3UnitActivity>(true),
                Transform = GetComponentTypeHandle<LocalTransform>(true),
                Definition = GetComponentTypeHandle<C3NationUnitIndex>(true),
                Cargo = GetComponentTypeHandle<C3SurfaceWorkerCargo>(true),
                Walkers = walkers
            }.Run(walkingUnits);
            return walkers.AsArray();
        }

        internal struct Walker
        {
            public uint DefinitionId;
            public bool CarryingStone;
            public float Distance;
        }

        // The units walking within the frustum's reach that the fog shows,
        // in the query's order.
        [Unity.Burst.BurstCompile]
        private struct CollectWalkers : IJobChunk
        {
            public C3ClientFogView Fog;
            public Unity.Mathematics.float2 Center;
            public float Radius;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activity;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transform;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definition;
            [ReadOnly] public ComponentTypeHandle<C3SurfaceWorkerCargo> Cargo;
            public NativeList<Walker> Walkers;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activity);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transform);
                NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definition);
                bool carries = chunk.Has(ref Cargo);
                NativeArray<C3SurfaceWorkerCargo> cargo = carries ? chunk.GetNativeArray(ref Cargo) : default;
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (activities[index].Kind != C3UnitActivityKind.Navigating) continue;
                    Unity.Mathematics.float3 at = transforms[index].Position;
                    if (!Fog.IsVisible(at.xz)) continue;
                    float distance = Unity.Mathematics.math.distance(at.xz, Center);
                    if (distance >= Radius) continue;
                    Walkers.Add(new Walker
                    {
                        DefinitionId = definitions[index].Value,
                        CarryingStone = carries && chunk.IsComponentEnabled(ref Cargo, index) &&
                            cargo[index].Kind == C3ResourceKind.Stone,
                        Distance = distance
                    });
                }
            }
        }

        private static bool TryGetWalkingFrustum(
            Camera camera,
            out Vector2 center,
            out float radius)
        {
            Plane ground = new(Vector3.up, Vector3.zero);
            if (!TryProjectToGround(camera, ground, 0f, 1f, out Vector2 topLeft) ||
                !TryProjectToGround(camera, ground, 1f, 1f, out Vector2 topRight) ||
                !TryProjectToGround(camera, ground, 1f, 0f, out Vector2 bottomRight) ||
                !TryProjectToGround(camera, ground, 0f, 0f, out Vector2 bottomLeft))
            {
                center = default;
                radius = 0f;
                return false;
            }

            center = (topLeft + topRight + bottomRight + bottomLeft) * 0.25f;
            float minimumX = Mathf.Min(
                topLeft.x,
                topRight.x,
                bottomRight.x,
                bottomLeft.x);
            float maximumX = Mathf.Max(
                topLeft.x,
                topRight.x,
                bottomRight.x,
                bottomLeft.x);
            float minimumZ = Mathf.Min(
                topLeft.y,
                topRight.y,
                bottomRight.y,
                bottomLeft.y);
            float maximumZ = Mathf.Max(
                topLeft.y,
                topRight.y,
                bottomRight.y,
                bottomLeft.y);
            radius = ((maximumX - minimumX) + (maximumZ - minimumZ)) *
                0.25f + 8f;
            return radius > 0f && float.IsFinite(radius);
        }

        private static bool TryProjectToGround(
            Camera camera,
            Plane ground,
            float viewportX,
            float viewportY,
            out Vector2 point)
        {
            Ray ray = camera.ViewportPointToRay(new Vector3(
                viewportX,
                viewportY,
                0f));
            if (!ground.Raycast(ray, out float distance))
            {
                point = default;
                return false;
            }

            Vector3 world = ray.GetPoint(distance);
            point = new Vector2(world.x, world.z);
            return float.IsFinite(point.x) && float.IsFinite(point.y);
        }

        private void OnInterfaceCancelled()
        {
            if (active)
            {
                PlayLocal("cancel", C3AudioBus.Interface);
            }
        }

        private void OnConstructionPlaced()
        {
            if (active)
            {
                PlayLocal("construct", C3AudioBus.Interface);
            }
        }

        private void OnMoveOrdered()
        {
            if (!active)
            {
                return;
            }

            // Each voice plays once, however many of the selection sound it.
            selectionFamilies.Clear();
            using NativeArray<Entity> entities = selectedEntities.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                bool inSquad = EntityManager.HasComponent<C3SquadRuntime>(entity) &&
                    EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId != 0;
                foreach (string voice in cueResolver!.OrderVoices(
                             EntityManager.GetComponentData<C3NationUnitIndex>(entity).Value, inSquad))
                {
                    if (selectionFamilies.Add(voice)) PlayLocal(cueResolver.Sound(voice));
                }
            }
        }

        private void OnCombatSound(C3CombatSoundCue sound)
        {
            if (!active)
            {
                return;
            }

            C3AudioCue cue = cueResolver!.Sound(sound.Sound);
            if (Hear(cue, sound.Position)) CombatSoundsStarted++;
        }

        // Combat sounds requested since presentation started, for live checks.
        public int CombatSoundsStarted { get; private set; }

        private void OnAnimationReached(C3AnimationCallback callback)
        {
            if (active)
            {
                Hear(cueResolver!.Work(callback.DefinitionId, callback.Activity), callback.Position);
            }
        }

        // A sound by what it is for (C3NamedSoundRow).
        private void PlayLocal(string role, C3AudioBus expectedBus)
        {
            if (!Process.Catalog.TryResolveRole(
                    role,
                    out C3SoundDefinition definition) ||
                definition.Bus != expectedBus)
            {
                return;
            }

            Process.Voices.PlayEffect(
                definition);
        }

        private void PlayLocal(C3AudioCue cue)
        {
            if (!cue.IsValid)
            {
                return;
            }

            int variant = (int)(localVariantSequence++ %
                (uint)cue.Variants.Count);
            string name = cue.Variants[variant];
            if (!Process.Catalog.TryResolve(name, out C3SoundDefinition definition))
            {
                return;
            }

            Process.Voices.PlayEffect(
                definition);
        }

        private C3GroundProjection? ListenerGround(Camera camera)
        {
            if (listenerCamera != camera)
            {
                listenerCamera = camera;
                listenerController = camera.GetComponent<C3TerrainCameraController>();
            }

            return listenerController != null ? listenerController.Ground : null;
        }

        // World sounds play at their sound-grid emitter, heard from the
        // ground at the screen centre. A variant already playing on an emitter does not
        // restart; with every variant playing, the request is lost.
        private void PlayWorldSounds(Camera? camera, C3GroundProjection? ground)
        {
            C3AudioVoicePool voices = process!.Voices;
            if (camera == null || !TryGetListener(camera, ground, out Vector3 centre))
            {
                return;
            }

            Vector3 listener = NudgeListener(centre, camera.transform.position);

            Vector3 right = camera.transform.right;
            Vector2 horizontalRight = new Vector2(right.x, right.z);
            voices.SetListener(
                new Vector2(listener.x, listener.z),
                horizontalRight.sqrMagnitude > 0f ? horizontalRight.normalized : Vector2.right);
            plays.Clear();
            if (!requests.Collect(
                    UnityEngine.Time.unscaledTime,
                    new Vector3(centre.x, listener.y, centre.z),
                    plays))
            {
                return;
            }

            foreach (C3SoundPlay play in plays)
            {
                IReadOnlyList<string> variants = play.Cue.Variants;
                int start = variantPicks.Next(variants.Count);
                for (int offset = 0; offset < variants.Count; offset++)
                {
                    string name = variants[(start + offset) % variants.Count];
                    if (voices.IsPlayingAt(play.Emitter, name))
                    {
                        continue;
                    }

                    if (process.Catalog.TryResolve(name, out C3SoundDefinition definition))
                    {
                        voices.PlayAt(definition, play.Emitter, play.Position, play.Cue.Radius);
                    }

                    break;
                }
            }
        }

        // The listener sits short of the screen-centre ground, toward the
        // camera: 0.3 of the way along original X, 0.15 up, none along
        // original Z. The cull keeps the plain centre with the nudged height.
        internal static Vector3 NudgeListener(Vector3 centre, Vector3 camera)
        {
            Vector3 toward = camera - centre;
            return new Vector3(centre.x + toward.x * 0.3f, centre.y + toward.y * 0.15f, centre.z);
        }

        internal static bool TryGetListener(
            Camera camera,
            C3GroundProjection? ground,
            out Vector3 listener,
            BlobAssetReference<C3CombatTerrainBlob> terrain = default)
        {
            Ray ray = camera.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f));
            bool hitsGround;
            if (ground != null)
            {
                // Past the edge, the ground carries on at the border's
                // height. The listener still moves with the view.
                hitsGround = ground.TryIntersect(ray, beyondMap: false, out listener) ||
                    ground.TryIntersect(ray, beyondMap: true, out listener);
            }
            else
            {
                hitsGround = new Plane(Vector3.up, Vector3.zero).Raycast(ray, out float distance);
                listener = hitsGround ? ray.GetPoint(distance) : default;
            }

            if (terrain.IsCreated && terrain.Value.WaterBounds.Length > 0)
            {
                float depth = camera.farClipPlane - camera.nearClipPlane;
                float waterLimit = depth / Vector3.Dot(ray.direction, camera.transform.forward);
                if (ground != null && hitsGround)
                    waterLimit = Mathf.Min(waterLimit, Vector3.Dot(listener - ray.origin, ray.direction));
                if (waterLimit > 0f &&
                    terrain.Value.TryIntersectWater(ray.origin, ray.GetPoint(waterLimit), out var hit))
                {
                    listener = hit;
                    return true;
                }
            }

            return hitsGround;
        }

        // A sound reveals nothing the fog hides, as picking and bars do not.
        // A replay holds every entity and draws the watched player's fog.
        // The original plays fogged sounds; muting them is deliberate.
        private C3ClientFogView Fog =>
            World.GetExistingSystemManaged<C3ClientFogSystem>() is { } fog ? fog.View : default;

        private bool Hear(C3AudioCue cue, Unity.Mathematics.float3 position) =>
            Hear(requests, Fog, cue, position);

        internal static bool Hear(
            C3SoundRequestAggregator requests,
            C3ClientFogView fog,
            C3AudioCue cue,
            Unity.Mathematics.float3 position)
        {
            if (!cue.IsValid || !fog.IsVisible(position.xz))
            {
                return false;
            }

            requests.Add(cue, ToVector3(position));
            return true;
        }

        private static Vector3 ToVector3(Unity.Mathematics.float3 value) =>
            new(value.x, value.y, value.z);
    }
}
