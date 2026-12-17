// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Runtime;
using C3World;
using C3UI.Screens.UnitControl;
using C3Terrain;
using Unity.Collections;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Entities;
using Unity.Profiling;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using C3Replication;

namespace C3Objects
{
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ClientTemporalSamplingSystem))]
    [UpdateAfter(typeof(Unity.Rendering.UpdatePresentationSystemGroup))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    public partial class C3SelectionSystem : SystemBase
    {
        // Photo mode's Markers off: no ring under any unit or selection.
        public bool MarkersHidden { get; set; }

        internal const int InterfacePlayerIndex = 0;
        private const float DoubleClickTolerancePixels = 4f;
        // A box needs a real drag, at interface scale 1: this far from the
        // press, held this long, or a sweep this far at once.
        private const float DragPixels = 8f;
        private const double DragSeconds = 0.1;
        private const float SweepPixels = 32f;
        private const double DoubleClickSeconds = 0.5;
        // Pressing through to a force click rolls the finger a little, often
        // past the drag threshold; a rectangle this small still counts as the
        // click.
        private const float ForceClickSlopPixels = 24f;
        private static readonly ProfilerMarker SynchronizeHighlightsMarker =
            new("C3.Selection.SynchronizeHighlights");
        private static readonly ProfilerMarker RefreshHighlightsMarker =
            new("C3.Selection.RefreshHighlights");
        private static readonly ProfilerMarker DrawHighlightsMarker =
            new("C3.Selection.DrawHighlights");

        private static readonly ProfilerMarker RefreshTransformsMarker = new("C3.Selection.RefreshTransforms");
        private static readonly ProfilerMarker RefreshDurabilityMarker = new("C3.Selection.RefreshDurability");
        private static readonly ProfilerMarker ApplySelectionMarker = new("C3.Selection.Apply");

        private NativeParallelHashSet<Entity> highlightedMembership;
        private NativeList<Entity> highlightedEntities;
        private NativeList<Entity> addedHighlights;
        private NativeList<Entity> removedHighlights;
        private EntityQuery changedSelectableMetadata;

        private NativeList<Entity> picked;
        // The selection before the press: a Shift box adds to it, not to
        // what the box itself picked on earlier updates.
        private NativeList<Entity> gestureBase;
        private readonly List<Entity> cursorPicked = new();
        private NativeList<Entity> changedSelection;
        private NativeParallelHashSet<Entity> desiredSelection;
        private NativeParallelHashSet<ulong> expandedSquads;
        private NativeList<Entity> desiredOrder;
        private NativeReference<bool> pickedSomething;
        private readonly Dictionary<int, HashSet<Entity>> controlGroups = new();
        // Changes whenever a control group may have.
        public int ControlGroupsVersion { get; private set; }
        // Whether type-selecting a loose unit of this type leaves formed
        // squads out, per country and type.
        private readonly Dictionary<(FixedString64Bytes, FixedString128Bytes), bool> freeLeaderTypes = new();
        private bool selectionOwned;
        private int lastRecalledGroup = -1;
        private double lastGroupRecallTime = double.NegativeInfinity;
        private readonly HashSet<string> keptTypes = new(StringComparer.Ordinal);
        private readonly HashSet<string> excludedTypes = new(StringComparer.Ordinal);
        private Entity viewEntity;
        internal C3SelectionPicker? picker;
        private UnitControlView? unitControl;
        private C3GroundProjection? groundProjection;
        internal EntityQuery allSelectable;
        private EntityQuery changedSelectableTransforms;
        private EntityQuery changedSelectableDurability;
        private EntityQuery changedSelectableActivity;
        private EntityQuery selectedRoots;
        private EntityQuery squadMembers;
        private EntityQuery squadMembershipEvents;
        private NativeReference<uint> squadStamp;
        private uint squadMembersChangeVersion;
        // Alive members per squad, rebuilt only after the roster changed.
        private NativeParallelMultiHashMap<ulong, Entity> squads;
        internal bool squadsStale = true;
        private int squadMembersOrderVersion = -1;
        private readonly HashSet<ulong> selectedSquadIds = new();
        private readonly HashSet<ulong> currentSquadIds = new();
        private NativeParallelHashSet<ulong> selectedSquadIdsScratch;
        private EntityTypeHandle entityTypeHandle;
        private C3SelectionRectangleOverlay? rectangleOverlay;
        internal C3SelectionHighlightRenderer? highlights;
        internal C3Process? process;
        private C3ClientReplicationReceiveSystem? replication;
        private PointerOwner pointerOwner;
        private Vector2 pressScreenPosition;
        private double pressTime;
        private Vector3 pressWorldPosition;
        private bool hasPressWorldPosition;
        private bool dragging;
        private bool appendGesture;
        private bool doubleClickGesture;
        private bool forceClickGesture;
        // The press went on to a force click: it stays a click until release.
        private bool forceClicked;
        private bool gesturePickedSomething;
        private bool allowAllOwners;
        private EntityQuery localPlayers;
        private EntityQuery diplomacy;
        private Entity lastClickEntity;
        private Entity legacyForeignHit;
        private C3InspectionMode lastInspectionMode;
        private Vector2 lastClickScreenPosition;
        private double lastClickTime = double.NegativeInfinity;
        private int synchronizedSelectableCount = -1;
        private int synchronizedSelectableOrderVersion = -1;
        // The global system version before the last membership sync: chunks
        // whose order has not changed since hold the members they held then.
        private uint synchronizedMembershipVersion;

        // For the player-view track: the press a selection box is dragged
        // from while one is, and the double clicks made so far.
        public Vector2? BoxStart => dragging ? pressScreenPosition : null;
        public int DoubleClicks { get; private set; }

        // A followed replay player's selection, shown read-only in place of
        // the viewer's own. A selection of the viewer's own ends it, back to
        // null, and stays.
        public IReadOnlyList<WorldEntityId>? FollowedSelection { get; set; }
        // What was shown, and the selectable replicas it was resolved
        // against: members may arrive after their ids.
        private (IReadOnlyList<WorldEntityId>? Ids, int Count, int Order)? shownFollowed;
        // The followed player's click or box picked something: their
        // selection speaks once it shows, as theirs did. Nothing else of
        // theirs speaks: a box that grows it, a group they recall, a unit
        // that leaves it.
        private bool followedConfirmation;
        public void ConfirmFollowed() => followedConfirmation = true;
        // For the player-view track: the clicks and boxes that picked
        // something so far, each voiced.
        public int Confirmations { get; private set; }
        // The ground the selection's clicks and boxes land on.
        public C3GroundProjection? Ground => groundProjection;

        private C3SelectionPicker Picker => picker ??
            throw new InvalidOperationException("selection system is not configured");
        private UnitControlView UnitControl => unitControl ??
            throw new InvalidOperationException("selection system is not configured");
        private C3GroundProjection GroundProjection => groundProjection ??
            throw new InvalidOperationException("selection system is not configured");
        private C3SelectionHighlightRenderer Highlights => highlights ??
            throw new InvalidOperationException("selection system is not configured");
        private C3Process Process => process ??
            throw new InvalidOperationException("selection system is not configured");

        // A spectator controls nothing and selects anything, read-only.
        private bool SelectsAllOwners => allowAllOwners ||
            (localPlayers.TryGetSingleton(out C3LocalPlayer local) && local.Controls.IsEmpty);

        private bool ModernInspection => SelectsAllOwners || Process.Settings.Effective.InspectionMode == C3InspectionMode.Modern;

        private C3PickTargets PickTargets => ModernInspection
            ? C3PickTargets.AllObjects
            : C3PickTargets.OwnObjects;

        internal void ApplyRequests()
        {
            DynamicBuffer<C3SelectionRequest> requests = EntityManager.GetBuffer<C3SelectionRequest>(viewEntity);
            if (requests.IsEmpty) return;
            keptTypes.Clear();
            excludedTypes.Clear();
            foreach (C3SelectionRequest request in requests)
            {
                switch (request.Kind)
                {
                    case C3SelectionRequestKind.Deselect:
                        Deselect(request.Entity);
                        break;
                    case C3SelectionRequestKind.KeepType:
                        keptTypes.Add(request.TypeKey.ToString());
                        break;
                    case C3SelectionRequestKind.ExcludeType:
                        excludedTypes.Add(request.TypeKey.ToString());
                        break;
                }
            }

            requests.Clear();
            if (keptTypes.Count == 0 && excludedTypes.Count == 0) return;
            using NativeArray<Entity> entities = selectedRoots.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                string key = SelectionKey(entity);
                if (keptTypes.Count > 0 && !keptTypes.Contains(key) || excludedTypes.Contains(key))
                    Deselect(entity);
            }
        }

        // A viewer's own pick from a panel: like a click, it ends showing a
        // followed replay player's selection, which leaves the follow
        // (C3SpectatorControlsPresenter).
        internal void ApplyViewerSelection(NativeArray<Entity> entities, bool append)
        {
            FollowedSelection = null;
            shownFollowed = null;
            ApplySelection(entities, append);
        }

        private void ShowFollowedSelection()
        {
            bool confirmed = followedConfirmation;
            followedConfirmation = false;
            if (FollowedSelection is not { } ids)
            {
                shownFollowed = null;
                ApplySelection(default, append: false);
                return;
            }
            var shown = (ids, allSelectable.CalculateEntityCount(),
                allSelectable.GetCombinedComponentOrderVersion(includeEntityType: false));
            if (shownFollowed != shown)
            {
                shownFollowed = shown;
                using NativeList<Entity> entities = new(ids.Count, Allocator.TempJob);
                foreach (WorldEntityId id in ids)
                    if (replication!.TryGetEntity(id.Value, out Entity entity) && EntityManager.Exists(entity))
                        entities.Add(entity);
                ApplySelection(entities.AsArray(), append: false, prioritizeGroup: false, filterGuards: false);
            }
            if (confirmed && !selectedRoots.IsEmpty) ChangeView(confirmation: true);
        }

        internal void Deselect(Entity entity)
        {
            if (!EntityManager.Exists(entity) ||
                !EntityManager.HasComponent<C3Selected>(entity) ||
                !EntityManager.IsComponentEnabled<C3Selected>(entity))
            {
                return;
            }

            EntityManager.SetComponentEnabled<C3Selected>(entity, false);
            ChangeView(selection: true);
            highlights?.Refresh(this, entity, InterfacePlayerIndex);
        }

        private void ChangeView(bool selection = false, bool confirmation = false)
        {
            C3SelectionView view = EntityManager.GetComponentData<C3SelectionView>(viewEntity);
            unchecked
            {
                if (selection) view.Version++;
                if (confirmation) view.ConfirmationVersion++;
            }

            EntityManager.SetComponentData(viewEntity, view);
        }

        internal void Configure(
            C3Process process,
            string gameRoot,
            C3GroundProjection projection,
            bool allowAllOwners,
            UnitControlView sourceUnitControl)
        {
            highlights?.Dispose();
            this.process = process;
            groundProjection = projection;
            highlights = new C3SelectionHighlightRenderer(
                process,
                gameRoot,
                groundProjection.Heightmap);
            picker = new C3SelectionPicker(groundProjection, InterfacePlayerIndex);
            this.allowAllOwners = allowAllOwners;
            unitControl = sourceUnitControl;
            highlightedMembership.Clear();
            highlightedEntities.Clear();
            freeLeaderTypes.Clear();
            squadsStale = true;
            synchronizedSelectableCount = -1;
            synchronizedSelectableOrderVersion = -1;
        }

        protected override void OnCreate()
        {
            process = World.GetExistingSystemManaged<C3ClientRootsSystem>()?.Process;
            localPlayers = GetEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
            diplomacy = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            eventTracks = GetEntityQuery(ComponentType.ReadOnly<C3ClientEventTrackState>(),
                ComponentType.ReadOnly<C3VisualEvent>());
            picked = new NativeList<Entity>(Allocator.Persistent);
            gestureBase = new NativeList<Entity>(Allocator.Persistent);
            changedSelection = new NativeList<Entity>(Allocator.Persistent);
            desiredSelection = new NativeParallelHashSet<Entity>(256, Allocator.Persistent);
            expandedSquads = new NativeParallelHashSet<ulong>(16, Allocator.Persistent);
            desiredOrder = new NativeList<Entity>(Allocator.Persistent);
            pickedSomething = new NativeReference<bool>(Allocator.Persistent);
            squads = new NativeParallelMultiHashMap<ulong, Entity>(256, Allocator.Persistent);
            highlightedMembership = new NativeParallelHashSet<Entity>(16, Allocator.Persistent);
            selectedSquadIdsScratch = new NativeParallelHashSet<ulong>(16, Allocator.Persistent);
            highlightedEntities = new NativeList<Entity>(Allocator.Persistent);
            addedHighlights = new NativeList<Entity>(Allocator.Persistent);
            removedHighlights = new NativeList<Entity>(Allocator.Persistent);
            squadMembershipEvents = GetEntityQuery(ComponentType.ReadWrite<C3ReplicaSquadMembershipChange>());
            squadMembers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<C3SquadRuntime>(), ComponentType.ReadOnly<C3Selected>(),
                    ComponentType.ReadOnly<C3LifeState>() },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            squadStamp = new NativeReference<uint>(Allocator.Persistent);
            allSelectable = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<C3MapObject>(),
                    ComponentType.ReadOnly<C3Owner>(),
                    ComponentType.ReadOnly<C3Selectable>(),
                    ComponentType.ReadOnly<C3Selected>()
                },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            changedSelectableMetadata = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MapObject, C3Owner, C3Selectable, C3Selected>()
                .WithAll<LocalTransform, C3Health>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            changedSelectableMetadata.SetChangedVersionFilter(new[]
            {
                ComponentType.ReadOnly<C3Owner>(), ComponentType.ReadOnly<C3Selectable>()
            });
            changedSelectableTransforms = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<C3MapObject>(),
                    ComponentType.ReadOnly<C3Owner>(),
                    ComponentType.ReadOnly<C3Selectable>(),
                    ComponentType.ReadOnly<C3Selected>(),
                    ComponentType.ReadOnly<LocalTransform>()
                },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            changedSelectableTransforms.SetChangedVersionFilter(
                ComponentType.ReadOnly<LocalTransform>());
            changedSelectableDurability = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<C3MapObject>(),
                    ComponentType.ReadOnly<C3Owner>(),
                    ComponentType.ReadOnly<C3Selectable>(),
                    ComponentType.ReadOnly<C3Selected>(),
                    ComponentType.ReadOnly<C3Health>()
                },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            changedSelectableDurability.SetChangedVersionFilter(
                ComponentType.ReadOnly<C3Health>());
            // A unit going into a ferry or a mine, or out of it, keeps its
            // health: its activity says whether it has a ring.
            changedSelectableActivity = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<C3MapObject>(),
                    ComponentType.ReadOnly<C3Owner>(),
                    ComponentType.ReadOnly<C3Selectable>(),
                    ComponentType.ReadOnly<C3Selected>(),
                    ComponentType.ReadOnly<C3Health>(),
                    ComponentType.ReadOnly<C3UnitActivity>()
                },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            changedSelectableActivity.SetChangedVersionFilter(
                ComponentType.ReadOnly<C3UnitActivity>());
            selectedRoots = GetEntityQuery(
                ComponentType.ReadOnly<C3Selectable>(),
                ComponentType.ReadOnly<C3Selected>());
            entityTypeHandle = GetEntityTypeHandle();
            GetComponentTypeHandle<C3EntitiesGraphicsBinding>(true);
            replication = World.GetExistingSystemManaged<
                C3ClientReplicationReceiveSystem>();
            highlights = new C3SelectionHighlightRenderer();
            viewEntity = EntityManager.CreateSingleton<C3SelectionView>("C3 Selection View");
            EntityManager.AddBuffer<C3SelectionRequest>(viewEntity);
        }

        protected override void OnDestroy()
        {
            Dependency.Complete();
            highlightedMembership.Dispose();
            selectedSquadIdsScratch.Dispose();
            highlightedEntities.Dispose();
            addedHighlights.Dispose();
            removedHighlights.Dispose();
            picked.Dispose();
            gestureBase.Dispose();
            changedSelection.Dispose();
            desiredSelection.Dispose();
            expandedSquads.Dispose();
            desiredOrder.Dispose();
            pickedSomething.Dispose();
            squads.Dispose();
            squadStamp.Dispose();
            if (EntityManager.Exists(viewEntity)) EntityManager.DestroyEntity(viewEntity);
            highlights?.Dispose();
            highlights = null;
            if (rectangleOverlay != null)
            {
                rectangleOverlay.Hide();
                rectangleOverlay = null;
            }
        }

        protected override void OnUpdate()
        {
            int squadOrderVersion = squadMembers.GetCombinedComponentOrderVersion(includeEntityType: false);
            squadStamp.Value = 0;
            new SquadChangeVersionJob
            {
                SquadRuntimes = GetComponentTypeHandle<C3SquadRuntime>(true),
                Lives = GetComponentTypeHandle<C3LifeState>(true),
                Latest = squadStamp
            }.Run(squadMembers);
            squadsStale |= squadOrderVersion != squadMembersOrderVersion ||
                squadStamp.Value != squadMembersChangeVersion;
            squadMembersOrderVersion = squadOrderVersion;
            squadMembersChangeVersion = squadStamp.Value;
            ApplyRequests();
            if (replication?.IsReady != true)
            {
                CancelGesture();
                return;
            }

            if (lastInspectionMode != Process.Settings.Effective.InspectionMode)
            {
                lastInspectionMode = Process.Settings.Effective.InspectionMode;
                if (!ModernInspection) ApplySelection(default, append: true);
            }

            RefreshSquadSelection();
            SelectUpgradedGates();

            int version = EntityManager.GetComponentData<C3SelectionView>(viewEntity).Version;
            if (UnitControl.IsKeyboardInputBlocked)
            {
                CancelGesture();
            }
            else
            {
                Mouse mouse = Mouse.current;
                Camera camera = Camera.main;
                ProcessControlGroups(camera);
                ProcessSelectionHotkeys(camera);
                if (mouse != null && camera != null)
                {
                    ProcessInput(mouse, camera);
                }

                else
                {
                    CancelGesture();
                }
            }

            if (FollowedSelection != null && EntityManager.GetComponentData<C3SelectionView>(viewEntity).Version != version)
            {
                FollowedSelection = null;
                shownFollowed = null;
            }
            if (FollowedSelection != null || shownFollowed != null) ShowFollowedSelection();
            else followedConfirmation = false;

            // Another side's rings tell an enemy from an ally as the
            // interface player's diplomacy reads them; a change redraws all.
            ulong hostile = HostileSlots();
            if (hostile != Highlights.HostileSlots)
            {
                Highlights.HostileSlots = hostile;
                synchronizedSelectableCount = -1;
            }

            int selectableCount = allSelectable.CalculateEntityCount();
            int selectableOrderVersion = allSelectable
                .GetCombinedComponentOrderVersion(includeEntityType: false);
            if (selectableCount != synchronizedSelectableCount ||
                selectableOrderVersion != synchronizedSelectableOrderVersion)
            {
                using (SynchronizeHighlightsMarker.Auto())
                    SynchronizeHighlightMembership(selectableCount);
                synchronizedSelectableCount = selectableCount;
                synchronizedSelectableOrderVersion = selectableOrderVersion;
            }
            entityTypeHandle.Update(this);
            using (RefreshHighlightsMarker.Auto())
            {
                using (RefreshDurabilityMarker.Auto())
                {
                    if (!changedSelectableDurability.IsEmpty)
                    {
                        Highlights.CollectPresenceChanges(EntityManager, changedSelectableDurability, addedHighlights);
                        Highlights.Refresh(this, addedHighlights.AsArray(), InterfacePlayerIndex);
                    }
                    if (!changedSelectableActivity.IsEmpty)
                    {
                        Highlights.CollectPresenceChanges(EntityManager, changedSelectableActivity, addedHighlights);
                        Highlights.Refresh(this, addedHighlights.AsArray(), InterfacePlayerIndex);
                    }
                    if (!changedSelectableMetadata.IsEmpty) ReleaseLostEntities();
                    RefreshChanged(changedSelectableMetadata);
                }
                using (RefreshTransformsMarker.Auto())
                {
                    JobHandle moveHandle = Highlights.ScheduleRefreshTransforms(this, changedSelectableTransforms, Dependency);
                    Highlights.CompleteRefreshTransforms(EntityManager, moveHandle);
                }
            }

            using (DrawHighlightsMarker.Auto())
            {
                if (!MarkersHidden) Highlights.Draw();
            }
        }

        // The slots the interface player is hostile to, bit slot - 1; with
        // no side of its own, every slot.
        private ulong HostileSlots()
        {
            if (!localPlayers.TryGetSingleton(out C3LocalPlayer local) || !local.PrimarySlot.IsValid) return ulong.MaxValue;
            if (!diplomacy.TryGetSingletonBuffer(out DynamicBuffer<C3DiplomacyMask> masks, true)) return ulong.MaxValue;
            var snapshot = new C3DiplomacySnapshot(masks);
            ulong hostile = 0;
            for (uint slot = 1; slot <= 64; slot++)
                if (snapshot.IsHostile(local.PrimarySlot.Value, slot)) hostile |= 1UL << (int)(slot - 1);
            return hostile;
        }

        private void SynchronizeHighlightMembership(int count)
        {
            highlightedMembership.Capacity = math.max(highlightedMembership.Capacity, count);
            addedHighlights.Clear();
            removedHighlights.Clear();
            bool all = synchronizedSelectableCount < 0;
            new RemoveHighlightMembersJob
            {
                Storage = GetEntityStorageInfoLookup(),
                Version = synchronizedMembershipVersion,
                MapObjects = GetComponentLookup<C3MapObject>(true),
                Owners = GetComponentLookup<C3Owner>(true),
                Selectable = GetComponentLookup<C3Selectable>(true),
                Selected = GetComponentLookup<C3Selected>(true),
                Known = highlightedMembership,
                Members = highlightedEntities,
                Removed = removedHighlights
            }.Run();
            entityTypeHandle.Update(this);
            new AddHighlightMembersJob
            {
                All = all,
                Version = synchronizedMembershipVersion,
                Entities = entityTypeHandle,
                Known = highlightedMembership,
                Members = highlightedEntities,
                Added = addedHighlights
            }.Run(allSelectable);
            synchronizedMembershipVersion = GlobalSystemVersion - 1;
            if (all)
                Highlights.Synchronize(this, addedHighlights.AsArray(), InterfacePlayerIndex);
            else
            {
                Highlights.Remove(removedHighlights.AsArray());
                Highlights.Refresh(this, addedHighlights.AsArray(), InterfacePlayerIndex);
            }
        }

        [BurstCompile]
        private struct AddHighlightMembersJob : IJobChunk
        {
            public bool All;
            public uint Version;
            [ReadOnly] public EntityTypeHandle Entities;
            public NativeParallelHashSet<Entity> Known;
            public NativeList<Entity> Members;
            public NativeList<Entity> Added;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (!All && !chunk.DidOrderChange(Version)) return;
                foreach (Entity entity in chunk.GetNativeArray(Entities))
                {
                    if (!Known.Add(entity)) continue;
                    Members.Add(entity);
                    Added.Add(entity);
                }
            }
        }

        [BurstCompile]
        private struct RemoveHighlightMembersJob : IJob
        {
            [ReadOnly] public EntityStorageInfoLookup Storage;
            public uint Version;
            [ReadOnly] public ComponentLookup<C3MapObject> MapObjects;
            [ReadOnly] public ComponentLookup<C3Owner> Owners;
            [ReadOnly] public ComponentLookup<C3Selectable> Selectable;
            [ReadOnly] public ComponentLookup<C3Selected> Selected;
            public NativeParallelHashSet<Entity> Known;
            public NativeList<Entity> Members;
            public NativeList<Entity> Removed;

            public void Execute()
            {
                for (int index = Members.Length - 1; index >= 0; index--)
                {
                    Entity entity = Members[index];
                    // A member stays in its chunk until the chunk's order changes.
                    if (Storage.Exists(entity) && !Storage[entity].Chunk.DidOrderChange(Version)) continue;
                    if (MapObjects.HasComponent(entity) && Owners.HasComponent(entity) &&
                        Selectable.HasComponent(entity) && Selected.HasComponent(entity)) continue;
                    Known.Remove(entity);
                    Removed.Add(entity);
                    Members.RemoveAtSwapBack(index);
                }
            }
        }

        private void ProcessControlGroups(Camera camera)
        {
            Keyboard keyboard = Keyboard.current;
            // Alt belongs to spectator view switching, including Shift+Alt.
            if (keyboard == null || keyboard.altKey.isPressed) return;
            for (int number = 0; number < 10; number++)
            {
                Key key = number == 0 ? Key.Digit0 : (Key)((int)Key.Digit1 + number - 1);
                if (!keyboard[key].wasPressedThisFrame) continue;
                RecallControlGroup(number, keyboard.ctrlKey.isPressed, keyboard.shiftKey.isPressed, camera);
            }
        }

        // A number key or a click on the group's slot in the HUD: a second
        // plain recall within the double-click time centres the camera on it.
        internal void RecallControlGroup(int number, bool control, bool shift, Camera? camera)
        {
            // A spectator has no units to group: the keys make and recall none.
            if (localPlayers.TryGetSingleton(out C3LocalPlayer local) && local.IsSpectator) return;
            UpdateControlGroup(number, control, shift);
            if (control || shift) return;
            double now = UnityEngine.Time.timeAsDouble;
            if (lastRecalledGroup == number && now - lastGroupRecallTime <= DoubleClickSeconds && camera != null)
            {
                using NativeArray<Entity> selected = selectedRoots.ToEntityArray(Allocator.Temp);
                if (selected.Length > 0)
                {
                    Vector3 center = Vector3.zero;
                    foreach (Entity entity in selected)
                        center += (Vector3)EntityManager.GetComponentData<LocalTransform>(entity).Position;
                    center /= selected.Length;
                    camera.GetComponent<C3TerrainCameraController>()?.CenterOnWorldPoint(
                        center, GroundProjection.Heightmap.Width, GroundProjection.Heightmap.Height);
                }
            }
            lastRecalledGroup = number;
            lastGroupRecallTime = now;
        }

        // The group's members that a recall would select.
        internal void LiveControlGroupMembers(int number, List<Entity> members)
        {
            members.Clear();
            if (!controlGroups.TryGetValue(number, out var group)) return;
            foreach (Entity entity in group)
            {
                if (EntityManager.Exists(entity) &&
                    (!EntityManager.HasComponent<C3LifeState>(entity) || EntityManager.GetComponentData<C3LifeState>(entity).IsAlive) &&
                    (ModernInspection || !EntityManager.HasComponent<C3Owner>(entity) ||
                     EntityManager.GetComponentData<C3Owner>(entity).PlayerIndex == InterfacePlayerIndex))
                    members.Add(entity);
            }
        }

        // A unit type as the control group HUD counts it: officers and
        // drummers apart from their troops, a squad's units with free ones.
        // Formatted once per type, so counting big groups allocates nothing.
        internal string ControlGroupType(Entity entity)
        {
            C3Selectable selectable = EntityManager.GetComponentData<C3Selectable>(entity);
            uint owner = EntityManager.HasComponent<WorldEntityOwner>(entity)
                ? EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value : 0;
            var key = (owner, selectable.CountryId, selectable.TypeId);
            if (!controlGroupTypes.TryGetValue(key, out string? type))
                controlGroupTypes.Add(key, type = owner + "/" + selectable.CountryId + "/" + selectable.TypeId);
            return type;
        }

        private readonly Dictionary<(uint, FixedString64Bytes, FixedString128Bytes), string> controlGroupTypes = new();

        // Selects the group's units of one type, or adds them to the
        // selection; the group stays as it is.
        internal void SelectControlGroupType(int number, string type, bool append)
        {
            LiveControlGroupMembers(number, groupScratch);
            picked.Clear();
            foreach (Entity entity in groupScratch)
                if (string.Equals(ControlGroupType(entity), type, StringComparison.Ordinal)) picked.Add(entity);
            if (picked.Length == 0) return;
            ApplyViewerSelection(picked.AsArray(), append);
        }

        private readonly List<Entity> groupScratch = new();

        // Ctrl assigns the selection to the group and Ctrl+Shift adds it in;
        // a plain number selects the group and Shift adds it to the
        // selection.
        internal void UpdateControlGroup(int number, bool control, bool shift)
        {
            ControlGroupsVersion++;
            if (!controlGroups.TryGetValue(number, out var group))
                controlGroups.Add(number, group = new HashSet<Entity>());
            if (control)
            {
                if (!shift) group.Clear();
                using NativeArray<Entity> selected = selectedRoots.ToEntityArray(Allocator.Temp);
                // An inspected foreign object never joins a control group.
                foreach (Entity entity in selected)
                    if (SelectsAllOwners || EntityManager.GetComponentData<C3Owner>(entity).PlayerIndex == InterfacePlayerIndex)
                        group.Add(entity);
                return;
            }
            LiveControlGroupMembers(number, groupScratch);
            picked.Clear();
            foreach (Entity entity in groupScratch) picked.Add(entity);
            group.Clear();
            foreach (Entity entity in picked) group.Add(entity);
            // A viewer's own pick: it leaves a followed player's selection.
            ApplyViewerSelection(picked.AsArray(), append: shift);
        }

        // A unit that stops being ours (capture, mutiny) leaves our selection
        // and control groups in every inspection mode. Reapplying the
        // selection drops it beside our remaining units (own units outrank
        // foreign ones); a selection it no longer shares with any of ours
        // empties instead of turning into an inspection of it.
        private void ReleaseLostEntities()
        {
            if (SelectsAllOwners) return;
            bool wasOwned = selectionOwned;
            ApplySelection(default, append: true);
            if (wasOwned && !selectionOwned) ApplySelection(default, append: false);
            addedHighlights.Clear();
            new CollectEntitiesJob { Entities = entityTypeHandle, Output = addedHighlights }.Run(changedSelectableMetadata);
            foreach (Entity entity in addedHighlights)
            {
                if (EntityManager.GetComponentData<C3Owner>(entity).PlayerIndex == InterfacePlayerIndex) continue;
                foreach (HashSet<Entity> group in controlGroups.Values)
                    if (group.Remove(entity)) ControlGroupsVersion++;
            }
        }

        // The members of the control groups, by group then id.
        public (int Group, WorldEntityId Id)[] ControlGroupMembers()
        {
            List<(int, WorldEntityId)> members = new();
            foreach (var (number, group) in controlGroups)
            {
                foreach (Entity entity in group)
                    if (EntityManager.Exists(entity) && EntityManager.HasComponent<WorldEntityIdentity>(entity))
                        members.Add((number, EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id));
            }
            return members.OrderBy(member => member.Item1).ThenBy(member => member.Item2.Value).ToArray();
        }

        // A rejoin or a continue resumes the reported selection and groups;
        // ids without a replica are gone.
        public void Restore(IEnumerable<WorldEntityId> selection, IEnumerable<(int Group, WorldEntityId Id)> groups)
        {
            Entity Resolve(WorldEntityId id) =>
                replication != null && replication.TryGetReplicaEntity(id.Value, out Entity entity) ? entity : Entity.Null;
            foreach (var (number, id) in groups)
            {
                if (Resolve(id) is var entity && entity == Entity.Null) continue;
                if (!controlGroups.TryGetValue(number, out var group)) controlGroups.Add(number, group = new HashSet<Entity>());
                group.Add(entity);
            }
            ControlGroupsVersion++;
            using NativeArray<Entity> selected = new(selection.Select(Resolve).Where(entity => entity != Entity.Null).ToArray(),
                Allocator.TempJob);
            if (selected.Length > 0) ApplySelection(selected, append: false);
        }

        public void SelectById(IEnumerable<WorldEntityId> ids, bool append)
        {
            using var entities = new NativeList<Entity>(Allocator.TempJob);
            foreach (WorldEntityId id in ids)
                if (replication != null && replication.TryGetReplicaEntity(id.Value, out Entity entity))
                    entities.Add(entity);
            ApplyViewerSelection(entities.AsArray(), append);
        }

        private void RefreshChanged(EntityQuery query)
        {
            // In the Entities version used by this project,
            // ToEntityArray() on a changed-version-filtered query can expose
            // unwritten array slots as bogus entities. Chunks are the native
            // representation of that filter and yield only their realized
            // entity storage.
            if (query.IsEmpty) return;
            addedHighlights.Clear();
            new CollectEntitiesJob { Entities = entityTypeHandle, Output = addedHighlights }.Run(query);
            Highlights.Refresh(this, addedHighlights.AsArray(), InterfacePlayerIndex);
        }

        [BurstCompile]
        private struct CollectEntitiesJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            public NativeList<Entity> Output;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask) =>
                Output.AddRange(chunk.GetNativeArray(Entities));
        }

        internal void ProcessInput(Mouse mouse, Camera camera)
        {
            bool forceClick = process?.Trackpad.TakeForceClick() ?? false;
            if (mouse.middleButton.isPressed || mouse.rightButton.isPressed)
            {
                CancelGesture();
                return;
            }

            Vector2 mousePosition = mouse.position.ReadValue();
            if (mouse.leftButton.wasPressedThisFrame)
            {
                BeginGesture(camera, mousePosition);
            }

            if (pointerOwner == PointerOwner.World && !forceClicked &&
                (mouse.leftButton.isPressed || mouse.leftButton.wasReleasedThisFrame))
            {
                UpdateGesture(camera, mousePosition);
            }

            // A trackpad's force click on a unit is a double click on it, also
            // when pressing through started a small rectangle.
            if (forceClick && pointerOwner == PointerOwner.World && !forceClicked &&
                mouse.leftButton.isPressed && !mouse.leftButton.wasPressedThisFrame &&
                (!dragging || (mousePosition - pressScreenPosition).sqrMagnitude <=
                    ForceClickSlopPixels * ForceClickSlopPixels))
            {
                dragging = false;
                rectangleOverlay?.Hide();
                forceClicked = true;
                forceClickGesture = true;
                ApplyClick(camera);
                forceClickGesture = false;
            }

            if (!mouse.leftButton.wasReleasedThisFrame)
            {
                return;
            }

            if (pointerOwner == PointerOwner.World)
            {
                CompleteGesture();
            }

            ResetGesture();
        }

        private void BeginGesture(Camera camera, Vector2 mousePosition)
        {
            ResetGesture();
            if (UnitControl.IsSelectionInputBlocked(mousePosition))
            {
                ResetClickSequence();
                pointerOwner = PointerOwner.Ui;
                return;
            }

            pointerOwner = PointerOwner.World;
            pressScreenPosition = mousePosition;
            pressTime = UnityEngine.Time.unscaledTimeAsDouble;
            // A box may start, and end, past the map's edge.
            hasPressWorldPosition = GroundProjection.TryProject(
                camera,
                mousePosition,
                out pressWorldPosition,
                beyondMap: true);
            appendGesture = Keyboard.current?.shiftKey.isPressed ?? false;
            gestureBase.Clear();
            using (NativeArray<Entity> selected = selectedRoots.ToEntityArray(Allocator.Temp))
                gestureBase.AddRange(selected);
            ApplyClick(camera);
        }

        private void UpdateGesture(Camera camera, Vector2 mousePosition)
        {
            Vector2 selectionStart = hasPressWorldPosition
                ? (Vector2)camera.WorldToScreenPoint(pressWorldPosition)
                : pressScreenPosition;
            if (UnitControl.IsWorldInputBlocked(mousePosition))
            {
                if (dragging)
                {
                    rectangleOverlay!.Show(selectionStart, mousePosition);
                }
                return;
            }

            if (!GroundProjection.TryProject(
                    camera,
                    mousePosition,
                    out Vector3 currentWorldPosition,
                    beyondMap: true))
            {
                if (dragging) rectangleOverlay!.Show(selectionStart, mousePosition);
                return;
            }

            if (!hasPressWorldPosition)
            {
                pressWorldPosition = currentWorldPosition;
                hasPressWorldPosition = true;
                return;
            }

            // The original starts its box as soon as the cursor's ground
            // point moves past an epsilon, so a click made while the mouse
            // still moves boxes everything under the stroke. Here a press
            // stays a click, picked by what is drawn under it, until it is
            // a real drag.
            float moved = (mousePosition - pressScreenPosition).magnitude / Process.UiScale.Multiplier;
            bool drag = moved >= SweepPixels ||
                moved >= DragPixels && UnityEngine.Time.unscaledTimeAsDouble - pressTime >= DragSeconds;
            if (!dragging && drag)
            {
                dragging = true;
            }

            if (!dragging)
            {
                return;
            }

            rectangleOverlay ??= new C3SelectionRectangleOverlay(Process.UiScale, UnitControl, camera);
            rectangleOverlay.Show(
                selectionStart,
                mousePosition);
            picked.Clear();
            if (Keyboard.current?.shiftKey.isPressed ?? appendGesture) picked.AddRange(gestureBase.AsArray());
            if (!Picker.PickRectangle(
                    EntityManager,
                    allSelectable,
                    camera,
                    selectionStart,
                    mousePosition,
                    PickTargets,
                    picked,
                    Grades()))
            {
                return;
            }

            ApplySelection(picked.AsArray(), append: false);
        }

        private void CompleteGesture()
        {
            if (!dragging && legacyForeignHit != Entity.Null && EntityManager.Exists(legacyForeignHit))
            {
                ApplySelection(default, append: false);
                ShowEnemyInfo(legacyForeignHit);
            }
            if (dragging)
            {
                ResetClickSequence();
            }

            if (gesturePickedSomething)
            {
                Confirmations++;
                ChangeView(confirmation: true);
            }
        }

        private void ApplyClick(Camera camera)
        {
            cursorPicked.Clear();
            if (!Picker.PickUnderCursor(
                    EntityManager,
                    allSelectable,
                    camera,
                    pressScreenPosition,
                    C3PickTargets.AllObjects,
                    cursorPicked,
                    // Legacy keeps no owner order: the original picks the
                    // foreign object to describe among all owners.
                    selectionRank: ModernInspection ? Grades().Of : null))
            {
                ResetClickSequence();
                ApplySelection(default, appendGesture);
                return;
            }

            Entity hit = cursorPicked.Count > 0 ? cursorPicked[0] : Entity.Null;
            double currentTime = UnityEngine.Time.timeAsDouble;
            // A walking unit leaves the first press's spot: a second press
            // there that finds nothing, or a unit of the same type and owner,
            // still means the first unit, and so does a press that follows
            // the unit to where it is drawn now. Any other hit is a new click.
            doubleClickGesture = currentTime - lastClickTime <= DoubleClickSeconds &&
                Picker.IsPickable(EntityManager, allSelectable, lastClickEntity, C3PickTargets.AllObjects) &&
                (hit == lastClickEntity ||
                 (pressScreenPosition - lastClickScreenPosition).sqrMagnitude <=
                    DoubleClickTolerancePixels * DoubleClickTolerancePixels &&
                 (hit == Entity.Null || SameTypeAndOwner(hit, lastClickEntity)));
            if (doubleClickGesture)
            {
                hit = lastClickEntity;
                DoubleClicks++;
            }
            picked.Clear();
            picked.Add(hit);

            if (hit == Entity.Null)
            {
                ResetClickSequence();
                ApplySelection(default, appendGesture);
                return;
            }

            bool owned = EntityManager.GetComponentData<C3Owner>(hit).PlayerIndex == InterfacePlayerIndex;
            if (!ModernInspection && !owned)
            {
                ResetClickSequence();
                legacyForeignHit = hit;
                return;
            }
            if (doubleClickGesture || forceClickGesture ||
                Keyboard.current is { } keyboard && keyboard.ctrlKey.isPressed)
            {
                EnsureSquadSnapshot();
                C3FormationCatalog formations = C3WorldCatalogAccess.Get(EntityManager).Formations;
                C3SquadRuntime squad = EntityManager.HasComponent<C3SquadRuntime>(hit)
                    ? EntityManager.GetComponentData<C3SquadRuntime>(hit) : default;
                bool includeSquads = true;
                if (squad.SquadId != 0 && squads.TryGetFirstValue(squad.SquadId, out Entity member, out var iterator) &&
                    formations.TryGet(squad.FormationDefinitionId, out var formation))
                {
                    // The first member in roster order that is an ordinary troop.
                    Entity troop = Entity.Null;
                    int troopSlot = int.MaxValue;
                    do
                    {
                        int slot = EntityManager.GetComponentData<C3SquadRuntime>(member).SlotIndex;
                        if (slot < formation.UnitCount && slot < troopSlot) (troop, troopSlot) = (member, slot);
                    } while (squads.TryGetNextValue(out member, ref iterator));
                    if (troop != Entity.Null) hit = troop;
                }
                else
                {
                    includeSquads = !IsFreeLeaderType(formations, EntityManager.GetComponentData<C3Selectable>(hit));
                }
                picked.Clear();
                Picker.PickSameTypeOnScreen(
                    EntityManager,
                    allSelectable,
                    camera,
                    EntityManager.GetComponentData<C3Selectable>(hit),
                    PickTargets,
                    picked);
                int clickedOwner = EntityManager.GetComponentData<C3Owner>(hit).PlayerIndex;
                for (int index = picked.Length - 1; index >= 0; index--)
                {
                    Entity entity = picked[index];
                    if (EntityManager.GetComponentData<C3Owner>(entity).PlayerIndex != clickedOwner ||
                        !includeSquads && EntityManager.HasComponent<C3SquadRuntime>(entity) &&
                        EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId != 0)
                        picked.RemoveAt(index);
                }
            }

            lastClickEntity = hit;
            lastClickScreenPosition = pressScreenPosition;
            lastClickTime = currentTime;
            ApplySelection(picked.AsArray(), appendGesture);
        }

        private bool SameTypeAndOwner(Entity first, Entity second)
        {
            C3Selectable a = EntityManager.GetComponentData<C3Selectable>(first);
            C3Selectable b = EntityManager.GetComponentData<C3Selectable>(second);
            return a.CountryId == b.CountryId && a.TypeId == b.TypeId &&
                EntityManager.GetComponentData<C3Owner>(first).PlayerIndex ==
                    EntityManager.GetComponentData<C3Owner>(second).PlayerIndex;
        }

        // The selection rank as of now: the slots whose economy this client
        // sees are allies.
        private SelectionGrades Grades(C3BoxSelection? boxSelectionOverride = null)
        {
            uint inspectionMask = 0;
            for (uint slot = 1; slot <= C3ControlSet.MaximumSlot; slot++)
                if (C3ClientReplicationReceiveSystem.EconomyOf(EntityManager, slot) != null)
                    inspectionMask |= C3ControlSet.Bit(slot);
            return SelectionGrades.Create(this, SelectsAllOwners, C3ControlSet.FromMask(inspectionMask),
                boxSelectionOverride ?? Process.Settings.Current.BoxSelection);
        }

        // The original's enemy info: name, nation and currently visible HP.
        private void ShowEnemyInfo(Entity entity)
        {
            C3Health health = EntityManager.GetComponentData<C3Health>(entity);
            if (health.MaximumHitPoints <= 0) return;
            C3Selectable selected = EntityManager.GetComponentData<C3Selectable>(entity);
            C3NationUnitId id = C3WorldCatalogAccess.IdOf(EntityManager, entity);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            bool wall = catalogs.NationUnits.TryGet(id, out var definition) && definition.Definition.Wall;
            // The original returns the country's canonical member SID, not
            // a wall's visual-piece basename.
            string sid = wall ? id.ObjectSid.ToString() : EntityManager.GetComponentData<C3MapObject>(entity).BaseName.ToString();
            string name = UnitControl.Text.UnitName(sid);
            string nation = UnitControl.Text.UnitName(selected.CountryId.ToString());
            string text = name + " (" + nation + ") (" + health.CurrentHitPoints + "/" + health.MaximumHitPoints + ")";
            UnitControl.Notify(text, C3NotificationKind.Notice, C3LogMessage.UnitInfo,
                EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value);
        }

        // Type-selecting a free officer or drummer of a country with
        // formations leaves formed squads out.
        private bool IsFreeLeaderType(C3FormationCatalog formations, C3Selectable selectable)
        {
            var key = (selectable.CountryId, selectable.TypeId);
            if (freeLeaderTypes.TryGetValue(key, out bool leader)) return leader;
            string country = selectable.CountryId.ToString(), type = selectable.TypeId.ToString();
            foreach (var recruitment in formations.Recruitments)
                if (formations.TryGet(recruitment.FormationMasks[0][0], out var leaderMask) &&
                    leaderMask.OfficerCount != 0 && recruitment.NationSid == country &&
                    (recruitment.OfficerSid == type || recruitment.DrummerSid == type))
                {
                    leader = true;
                    break;
                }

            freeLeaderTypes.Add(key, leader);
            return leader;
        }

        internal void ApplySelection(NativeArray<Entity> additions, bool append, bool prioritizeGroup = true,
            bool filterGuards = true, C3BoxSelection? boxSelectionOverride = null)
        {
            using var marker = ApplySelectionMarker.Auto();
            // Escape and the end of play select from outside any update,
            // while a job another system scheduled may still read the
            // selection, as the HUD's collection does across frames.
            EntityManager.CompleteDependencyBeforeRW<C3Selected>();
            EnsureSquadSnapshot();
            using NativeArray<Entity> current = selectedRoots.ToEntityArray(Allocator.TempJob);
            new ApplySelectionJob
            {
                Additions = additions.IsCreated ? additions : current.GetSubArray(0, 0),
                Current = current,
                Append = append,
                PrioritizeGroup = prioritizeGroup,
                FilterGuards = filterGuards,
                AllowForeign = ModernInspection,
                Grades = Grades(boxSelectionOverride),
                Owners = GetComponentLookup<C3Owner>(true),
                Storage = GetEntityStorageInfoLookup(),
                Lives = GetComponentLookup<C3LifeState>(true),
                SquadRuntimes = GetComponentLookup<C3SquadRuntime>(true),
                Selectables = GetComponentLookup<C3Selectable>(true),
                Interiors = GetComponentLookup<C3Interior>(true),
                Selected = GetComponentLookup<C3Selected>(),
                Squads = squads,
                Desired = desiredSelection,
                ExpandedSquads = expandedSquads,
                DesiredOrder = desiredOrder,
                Changed = changedSelection,
                PickedSomething = pickedSomething
            }.Run();
            gesturePickedSomething = pickedSomething.Value;
            // A prioritized selection never mixes ours with foreign objects,
            // so its first member tells which it is.
            selectionOwned = desiredOrder.Length > 0 && EntityManager.HasComponent<C3Owner>(desiredOrder[0]) &&
                EntityManager.GetComponentData<C3Owner>(desiredOrder[0]).PlayerIndex == InterfacePlayerIndex;
            if (changedSelection.Length == 0)
            {
                return;
            }

            ChangeView(selection: true);
            Highlights.Refresh(this, changedSelection.AsArray(), InterfacePlayerIndex);
        }

        // The requested selection: additions (with their whole squads) on top
        // of the current one when appending, then only the highest-priority
        // group. A unit inside a ferry or a mine is never selected, whichever
        // pick or squad names it. Writes only the C3Selected bits that change.
        [BurstCompile]
        internal struct ApplySelectionJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Additions;
            [ReadOnly] public NativeArray<Entity> Current;
            public bool Append;
            public bool PrioritizeGroup;
            public bool FilterGuards;
            public bool AllowForeign;
            public SelectionGrades Grades;
            [ReadOnly] public ComponentLookup<C3Owner> Owners;
            [ReadOnly] public EntityStorageInfoLookup Storage;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public ComponentLookup<C3SquadRuntime> SquadRuntimes;
            [ReadOnly] public ComponentLookup<C3Selectable> Selectables;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            public ComponentLookup<C3Selected> Selected;
            [ReadOnly] public NativeParallelMultiHashMap<ulong, Entity> Squads;
            public NativeParallelHashSet<Entity> Desired;
            public NativeParallelHashSet<ulong> ExpandedSquads;
            public NativeList<Entity> DesiredOrder;
            public NativeList<Entity> Changed;
            public NativeReference<bool> PickedSomething;

            public void Execute()
            {
                Desired.Clear();
                ExpandedSquads.Clear();
                DesiredOrder.Clear();
                Changed.Clear();
                if (Append)
                    foreach (Entity entity in Current) Add(entity);
                bool picked = false;
                foreach (Entity entity in Additions)
                {
                    if (!Storage.Exists(entity) || Lives.HasComponent(entity) && !Lives[entity].IsAlive) continue;
                    ulong squadId = SquadRuntimes.HasComponent(entity) ? SquadRuntimes[entity].SquadId : 0;
                    if (squadId != 0 && Squads.TryGetFirstValue(squadId, out Entity member, out var iterator))
                    {
                        if (ExpandedSquads.Add(squadId))
                        {
                            do Add(member);
                            while (Squads.TryGetNextValue(out member, ref iterator));
                        }
                    }
                    else Add(entity);
                    picked = true;
                }

                PickedSomething.Value = picked;
                if (PrioritizeGroup && DesiredOrder.Length > 0)
                {
                    int selectedPriority = int.MaxValue;
                    foreach (Entity entity in DesiredOrder)
                        selectedPriority = math.min(selectedPriority, Grades.Of(entity));
                    for (int index = DesiredOrder.Length - 1; index >= 0; index--)
                    {
                        Entity entity = DesiredOrder[index];
                        if (Grades.Of(entity) == selectedPriority) continue;
                        Desired.Remove(entity);
                        DesiredOrder.RemoveAt(index);
                    }
                }
                else if (FilterGuards && DesiredOrder.Length > 0)
                {
                    // Guarding land units yield whenever any non-guarding land
                    // unit is also picked, including under select-all hotkeys.
                    bool hasNonGuardLandUnit = false;
                    foreach (Entity entity in DesiredOrder)
                    {
                        if (Selectables[entity].Group == C3SelectionGroup.LandUnit && !Grades.IsGuarding(entity))
                        {
                            hasNonGuardLandUnit = true;
                            break;
                        }
                    }
                    if (hasNonGuardLandUnit)
                    {
                        for (int index = DesiredOrder.Length - 1; index >= 0; index--)
                        {
                            Entity entity = DesiredOrder[index];
                            if (Selectables[entity].Group != C3SelectionGroup.LandUnit || !Grades.IsGuarding(entity))
                                continue;
                            Desired.Remove(entity);
                            DesiredOrder.RemoveAt(index);
                        }
                    }
                }

                foreach (Entity entity in Current)
                {
                    if (Desired.Contains(entity)) continue;
                    Selected.SetComponentEnabled(entity, false);
                    Changed.Add(entity);
                }

                foreach (Entity entity in DesiredOrder)
                {
                    if (Selected.IsComponentEnabled(entity)) continue;
                    Selected.SetComponentEnabled(entity, true);
                    Changed.Add(entity);
                }
            }

            private void Add(Entity entity)
            {
                if (!AllowForeign && (!Owners.HasComponent(entity) || Owners[entity].PlayerIndex != InterfacePlayerIndex)) return;
                if (Interiors.HasComponent(entity)) return;
                if (Selectables.HasComponent(entity) && Selected.HasComponent(entity) && Desired.Add(entity))
                    DesiredOrder.Add(entity);
            }
        }

        private string SelectionKey(Entity entity)
        {
            if (EntityManager.HasComponent<C3SquadRuntime>(entity))
            {
                ulong id = EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId;
                if (id != 0) return "squad:" + id;
            }
            C3Selectable selectable = EntityManager.GetComponentData<C3Selectable>(entity);
            uint owner = EntityManager.HasComponent<WorldEntityOwner>(entity)
                ? EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value : 0;
            return owner + "/" + selectable.CountryId + "/" + selectable.TypeId;
        }

        internal void RefreshSquadSelection()
        {
            // A battle selection is thousands of units; their squads are
            // collected in Burst every frame and only the ids come back.
            selectedRoots.CompleteDependency();
            selectedSquadIdsScratch.Clear();
            new CollectSelectedSquadsJob
            {
                Squads = GetComponentTypeHandle<C3SquadRuntime>(true),
                Ids = selectedSquadIdsScratch
            }.Run(selectedRoots);
            currentSquadIds.Clear();
            foreach (ulong id in selectedSquadIdsScratch) currentSquadIds.Add(id);
            bool changed = false;
            foreach (ulong id in currentSquadIds) changed |= !selectedSquadIds.Contains(id);
            if (!squadMembershipEvents.IsEmptyIgnoreFilter)
            {
                var changes = EntityManager.GetBuffer<C3ReplicaSquadMembershipChange>(squadMembershipEvents.GetSingletonEntity());
                foreach (var change in changes)
                    if (EntityManager.Exists(change.Member) && EntityManager.HasComponent<C3SquadRuntime>(change.Member) &&
                        currentSquadIds.Contains(EntityManager.GetComponentData<C3SquadRuntime>(change.Member).SquadId))
                        changed = true;
                changes.Clear();
            }
            if (changed)
            {
                squadsStale = true;
                using NativeArray<Entity> current = selectedRoots.ToEntityArray(Allocator.TempJob);
                ApplySelection(current, append: false);
            }
            selectedSquadIds.Clear();
            foreach (ulong id in currentSquadIds) selectedSquadIds.Add(id);
        }

        [BurstCompile]
        private struct CollectSelectedSquadsJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<C3SquadRuntime> Squads;
            public NativeParallelHashSet<ulong> Ids;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (!chunk.Has(ref Squads)) return;
                NativeArray<C3SquadRuntime> squads = chunk.GetNativeArray(ref Squads);
                ChunkEntityEnumerator entities = new(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (entities.NextEntityIndex(out int index))
                {
                    if (squads[index].SquadId != 0) Ids.Add(squads[index].SquadId);
                }
            }
        }

        // The centre of a squad's alive members, from the roster snapshot,
        // which rebuilds only after membership or a life changed.
        internal bool TryGetSquadCentre(ulong squad, out float2 centre)
        {
            EnsureSquadSnapshot();
            centre = float2.zero;
            int count = 0;
            if (squads.TryGetFirstValue(squad, out Entity member, out var iterator))
            {
                do
                {
                    centre += EntityManager.GetComponentData<LocalTransform>(member).Position.xz;
                    count++;
                } while (squads.TryGetNextValue(out member, ref iterator));
            }
            if (count == 0) return false;
            centre /= count;
            return true;
        }

        private void EnsureSquadSnapshot()
        {
            if (!squadsStale) return;
            squads.Clear();
            new CollectSquadsJob
            {
                Entities = GetEntityTypeHandle(),
                SquadRuntimes = GetComponentTypeHandle<C3SquadRuntime>(true),
                Lives = GetComponentTypeHandle<C3LifeState>(true),
                Squads = squads
            }.Run(squadMembers);
            squadsStale = false;
        }

        // The newest write to squad membership or life among squad members.
        [BurstCompile]
        private struct SquadChangeVersionJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<C3SquadRuntime> SquadRuntimes;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            public NativeReference<uint> Latest;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask) =>
                Latest.Value = math.max(Latest.Value, math.max(
                    chunk.GetChangeVersion(ref SquadRuntimes), chunk.GetChangeVersion(ref Lives)));
        }

        [BurstCompile]
        private struct CollectSquadsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3SquadRuntime> SquadRuntimes;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            public NativeParallelMultiHashMap<ulong, Entity> Squads;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3SquadRuntime> runtimes = chunk.GetNativeArray(ref SquadRuntimes);
                NativeArray<C3LifeState> lives = chunk.GetNativeArray(ref Lives);
                for (int index = 0; index < entities.Length; index++)
                {
                    if (runtimes[index].SquadId == 0 || !lives[index].IsAlive) continue;
                    Squads.Add(runtimes[index].SquadId, entities[index]);
                }
            }
        }

        // The selection rank, lower first: own, ally, foreign, each as free
        // land units, guarding land units, ships (in the Box selection
        // setting's order, or free land units and ships alike for Everything),
        // buildings. A box and a prioritized selection keep one grade; modern
        // clicks break depth ties by it.
        internal struct SelectionGrades
        {
            public bool AllOwnersEqual;
            public C3ControlSet InspectionSlots;
            public C3BoxSelection BoxSelection;
            [ReadOnly] public ComponentLookup<C3Owner> Owners;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> SlotOwners;
            [ReadOnly] public ComponentLookup<C3Selectable> Selectables;
            [ReadOnly] public ComponentLookup<C3ReplicaCombat> Combats;

            public static SelectionGrades Create(SystemBase system, bool allOwnersEqual,
                C3ControlSet inspectionSlots, C3BoxSelection boxSelection = C3BoxSelection.LandUnitsFirst) => new()
            {
                AllOwnersEqual = allOwnersEqual,
                InspectionSlots = inspectionSlots,
                BoxSelection = boxSelection,
                Owners = system.GetComponentLookup<C3Owner>(true),
                SlotOwners = system.GetComponentLookup<WorldEntityOwner>(true),
                Selectables = system.GetComponentLookup<C3Selectable>(true),
                Combats = system.GetComponentLookup<C3ReplicaCombat>(true)
            };

            public bool IsGuarding(Entity entity) =>
                Combats.HasComponent(entity) && Combats[entity].Guarding;

            public int Of(Entity entity) => Of(Selectables[entity].Group,
                AllOwnersEqual || Owners.HasComponent(entity) && Owners[entity].PlayerIndex == InterfacePlayerIndex,
                SlotOwners.HasComponent(entity) && InspectionSlots.Contains(SlotOwners[entity].SlotId),
                BoxSelection,
                IsGuarding(entity));

            // Own includes every owner when all owners select alike.
            public static int Of(C3SelectionGroup group, bool own, bool inspected,
                C3BoxSelection boxSelection = C3BoxSelection.LandUnitsFirst, bool guarding = false)
            {
                int relation = own ? 0 : inspected ? 1 : 2;
                int groupRank = group switch
                {
                    C3SelectionGroup.LandUnit => boxSelection == C3BoxSelection.ShipsFirst
                        ? (guarding ? 2 : 1)
                        : (guarding ? 1 : 0),
                    C3SelectionGroup.Ship => boxSelection == C3BoxSelection.LandUnitsFirst ? 2 : 0,
                    C3SelectionGroup.Building => 3,
                    _ => 4
                };
                return relation * 5 + groupRank;
            }
        }

        // Escape with no order mode or placement to cancel (C3Layers' match chain).
        internal void ClearOnEscape()
        {
            CancelGesture();
            ApplySelection(default, append: false);
        }

        private void CancelGesture()
        {
            ResetClickSequence();
            if (pointerOwner != PointerOwner.None)
            {
                ResetGesture();
            }
        }

        private void ResetGesture()
        {
            legacyForeignHit = Entity.Null;
            rectangleOverlay?.Hide();
            pointerOwner = PointerOwner.None;
            dragging = false;
            hasPressWorldPosition = false;
            appendGesture = false;
            doubleClickGesture = false;
            forceClicked = false;
            gesturePickedSomething = false;
        }

        internal void Click(Camera camera, Vector2 screenPosition, bool append)
        {
            pressScreenPosition = screenPosition;
            appendGesture = append;
            ApplyClick(camera);
        }

        internal void ResetClickSequence()
        {
            lastClickEntity = Entity.Null;
            lastClickTime = double.NegativeInfinity;
        }

        private enum PointerOwner : byte
        {
            None,
            Ui,
            World
        }

    }
}
