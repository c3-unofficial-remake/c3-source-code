// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3UI.Screens.CustomGame;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using C3Replication;

namespace C3Presentation
{
    internal sealed partial class C3FormationCommandController
    {
        private readonly Func<Entity, float> cursorPriority;
        private readonly C3CursorPickCache cursorPick = new();
        // The object the cursor picked this frame, for the player-view track.
        private Entity cursorEntity;
        private readonly HashSet<Entity> cursorProtectors = new();
        private readonly HashSet<int2> cursorOwnerCells = new();
        private bool cursorPeasantSelected;
        private bool cursorSelectionCached;
        private CursorSelectionSummary cursorSelectionSummary;
        private readonly Dictionary<int, CursorSelection> cursorMaterialFlags = new();
        private float2 landingPoint;
        private int landingSelection = -1;
        private List<Entity>? landingFerries;
        private int landingFog = -1;
        private bool landingShown;

        private void UpdateCursor()
        {
            cursorEntity = Entity.Null;
            if (client.World == null || !client.World.IsCreated)
            {
                cursors.Set(C3GameCursorKind.Default);
                return;
            }
            // The original progress bar sets crWait, even over GUI.
            if (unitControl.Session?.Ui.IsLoadingScreenActive == true)
            {
                cursors.Set(C3GameCursorKind.Wait);
                return;
            }
            Mouse mouse = Mouse.current;
            Camera camera = CommandCamera;
            if (mouse == null || camera == null || unitControl.IsWorldInputBlocked(mouse.position.ReadValue()))
            {
                // Set every frame, so leaving a grip brings the game's back.
                cursors.Set((mouse == null ? null : unitControl.Session?.Ui.Pointer.CursorAt(mouse.position.ReadValue())) switch
                {
                    "move" => C3GameCursorKind.Move,
                    "resize-nwse" => C3GameCursorKind.ResizeNwse,
                    "resize-nesw" => C3GameCursorKind.ResizeNesw,
                    _ => C3GameCursorKind.Default
                });
                return;
            }
            if (client.ControlledSlots.IsEmpty)
            {
                cursors.Set(C3GameCursorKind.Default);
                return;
            }
            if (interaction is C3CommandInteraction.Construction or C3CommandInteraction.Wall)
            {
                cursors.Set(C3GameCursorKind.Construct);
                return;
            }
            if (interaction == C3CommandInteraction.AttackMove)
            {
                cursors.Set((SelectedCursorFlags() & CursorSelection.Move) != 0
                    ? C3GameCursorKind.Attack : C3GameCursorKind.Default);
                return;
            }
            if (interaction == C3CommandInteraction.SetRally)
            {
                cursors.Set(C3GameCursorKind.SetRally);
                return;
            }
            if (interaction == C3CommandInteraction.GroundAttack)
            {
                cursors.Set(C3GameCursorKind.Artillery);
                return;
            }
            if (interaction == C3CommandInteraction.Patrol)
            {
                cursors.Set(C3GameCursorKind.Patrol);
                return;
            }

            EntityManager entities = client.World.EntityManager;
            cursorPeasantSelected = (SelectedCursorFlags() & CursorSelection.Peasant) != 0;
            Entity target = CursorTarget(camera, mouse.position.ReadValue());
            cursorEntity = target;
            if (interaction == C3CommandInteraction.Guard)
            {
                cursors.Set(target != Entity.Null && entities.HasComponent<C3LifeState>(target) &&
                    entities.GetComponentData<C3LifeState>(target).IsAlive &&
                    entities.HasComponent<WorldEntityOwner>(target) &&
                    !C3Diplomacy.IsHostile(entities,
                        entities.GetComponentData<WorldEntityOwner>(target).SlotId.Value, client.PrimarySlot.Value)
                    ? C3GameCursorKind.Guard : C3GameCursorKind.NotGuard);
                return;
            }
            cursors.Set(ContextCursor(target, camera, mouse.position.ReadValue()));
        }

        private Entity CursorTarget(Camera camera, Vector2 pointer)
        {
            return cursorPick.Pick(picker, client.World.EntityManager, cursorObjects, camera, pointer,
                C3PickTargets.Cursor, cursorPriority, DiplomacyStamp());
        }

        // Diplomacy decides who the cursor may attack.
        private int DiplomacyStamp()
        {
            if (cursorDiplomacy.IsEmpty) return 0;
            int stamp = 17;
            foreach (C3DiplomacyMask mask in client.World.EntityManager.GetBuffer<C3DiplomacyMask>(
                         cursorDiplomacy.GetSingletonEntity(), true))
                stamp = stamp * 31 + mask.PlayerSlot.GetHashCode() * 7 + mask.EnemyMask.GetHashCode();
            return stamp;
        }

        // The original assigns these divisors, then minimizes
        // (1 + horizontal distance) / priority.
        private float CursorPriority(Entity target)
        {
            EntityManager entities = client.World.EntityManager;
            if (entities.HasComponent<C3SurfaceResource>(target))
            {
                var map = cursorNavigationMaps.GetSingleton<C3NavigationMap>();
                if (!C3NavigationMapQueries.TryWorldToCell(ref map.Blob.Value,
                        entities.GetComponentData<LocalTransform>(target).Position, out C3NavigationCell cell) ||
                    C3NavigationMapQueries.GetTag(ref map.Blob.Value, cell) != 0) return 0;
                return entities.GetComponentData<C3SurfaceResource>(target).Kind switch
                {
                    C3ResourceKind.Wood => 2,
                    C3ResourceKind.Food => 3,
                    C3ResourceKind.Stone => 4,
                    _ => 0
                };
            }
            if (entities.HasComponent<C3MissionUnplayable>(target)) return 0;
            uint owner = entities.GetComponentData<WorldEntityOwner>(target).SlotId.Value;
            float priority = C3Diplomacy.MayAttack(entities, client.PrimarySlot.Value, owner)
                ? (SelectedCursorFlags(target) & CursorSelection.Attack) != 0 ? 7 : 0.5f
                : 1;
            if (entities.HasComponent<C3ConstructionSite>(target))
            {
                var site = entities.GetComponentData<C3ConstructionSite>(target);
                if (site.Status != C3ConstructionStatus.Complete && cursorPeasantSelected) return 6;
                if (site.Status == C3ConstructionStatus.Complete &&
                    entities.HasComponent<C3MineAvailability>(target) && cursorPeasantSelected) return 5;
            }
            return priority;
        }

        private C3GameCursorKind ContextCursor(Entity target, Camera camera, Vector2 pointer)
        {
            if (target == Entity.Null)
                return FerryWillLand(camera, pointer) ? C3GameCursorKind.Boarding : C3GameCursorKind.Default;
            EntityManager entities = client.World.EntityManager;
            if (entities.HasComponent<C3SurfaceResource>(target))
            {
                if (!cursorPeasantSelected) return C3GameCursorKind.Default;
                return entities.GetComponentData<C3SurfaceResource>(target).Kind switch
                {
                    C3ResourceKind.Wood => C3GameCursorKind.GatherWood,
                    C3ResourceKind.Food => C3GameCursorKind.GatherFood,
                    C3ResourceKind.Stone => C3GameCursorKind.GatherStone,
                    _ => C3GameCursorKind.Default
                };
            }
            if (entities.HasComponent<C3MissionUnplayable>(target)) return C3GameCursorKind.Default;
            uint owner = entities.GetComponentData<WorldEntityOwner>(target).SlotId.Value;
            // The cursor shows what the click does: each action reads the
            // side of the masks the authority reads for it, where the
            // original's cursor reads the target's owner's for both.
            bool mayAttack = C3Diplomacy.MayAttack(entities, client.PrimarySlot.Value, owner);
            bool mayCapture = C3Diplomacy.MayCapture(entities, client.PrimarySlot.Value, owner);
            if (mayAttack || mayCapture)
            {
                CursorSelection selected = SelectedCursorFlags(target);
                bool attack = mayAttack && (selected & CursorSelection.Attack) != 0;
                var index = entities.GetComponentData<C3NationUnitIndex>(target);
                var catalog = definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>();
                ref C3GameplayDefinitionBlob definition = ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex);
                // The original's cursor asks only whether the units can capture,
                // not the authority's stricter proximity/capture-policy decision.
                bool capture = mayCapture && definition.Capture != 0 && (selected & CursorSelection.Capture) != 0 &&
                    CaptureUnprotected(target, ref definition);
                if (capture) return attack ? C3GameCursorKind.CaptureAttack : C3GameCursorKind.Capture;
                return attack ? C3GameCursorKind.Attack : C3GameCursorKind.Default;
            }
            if (owner != client.PrimarySlot.Value) return C3GameCursorKind.Default;
            if (cursorPeasantSelected && entities.HasComponent<C3ConstructionSite>(target))
            {
                var site = entities.GetComponentData<C3ConstructionSite>(target);
                C3Health siteHealth = entities.GetComponentData<C3Health>(target);
                bool damaged = siteHealth.CurrentHitPoints < siteHealth.MaximumHitPoints;
                if (site.Status != C3ConstructionStatus.Complete || damaged) return C3GameCursorKind.Construct;
                if (entities.HasComponent<C3MineAvailability>(target) &&
                    entities.GetComponentData<C3MineAvailability>(target).HasSpace) return C3GameCursorKind.GoInside;
            }
            return CanBoardFerry(entities, target) ? C3GameCursorKind.GoInside : C3GameCursorKind.Default;
        }

        private bool CaptureUnprotected(Entity target, ref C3GameplayDefinitionBlob definition)
        {
            EntityManager entities = client.World.EntityManager;
            var health = entities.GetComponentData<C3Health>(target);
            // The original's capture test exempts walls below a third of their
            // health.
            if ((definition.Capabilities & C3GameplayCapabilityFlags.Wall) != 0 &&
                health.CurrentHitPoints * 3 < health.MaximumHitPoints) return true;
            float2 position = entities.GetComponentData<LocalTransform>(target).Position.xz;
            uint owner = entities.GetComponentData<WorldEntityOwner>(target).SlotId.Value;
            entities.World.GetOrCreateSystemManaged<C3SelectionSpatialIndexSystem>().CollectRadius(position,
                4 * C3CombatTerritory.CellSize, cursorProtectors);
            cursorOwnerCells.Clear();
            var catalog = definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>();
            foreach (Entity candidate in cursorProtectors)
            {
                // The cursor weighs only what fog shows: a unit it hides must
                // not turn Capture into Attack and so give itself away.
                if (!entities.HasComponent<WorldEntityOwner>(candidate) ||
                    !entities.HasComponent<C3LifeState>(candidate) ||
                    !entities.GetComponentData<C3LifeState>(candidate).IsAlive ||
                    !picker.IsShown(entities, candidate)) continue;
                float2 point = entities.GetComponentData<LocalTransform>(candidate).Position.xz;
                if (entities.GetComponentData<WorldEntityOwner>(candidate).SlotId.Value == owner)
                    cursorOwnerCells.Add(ScanCell(point));
            }
            foreach (Entity candidate in cursorProtectors)
            {
                if (!entities.HasComponent<WorldEntityOwner>(candidate) ||
                    !entities.HasComponent<C3NationUnitIndex>(candidate) ||
                    !entities.GetComponentData<C3LifeState>(candidate).IsAlive ||
                    entities.HasComponent<C3Interior>(candidate) ||
                    !picker.IsShown(entities, candidate)) continue;
                float2 point = entities.GetComponentData<LocalTransform>(candidate).Position.xz;
                if (!cursorOwnerCells.Contains(ScanCell(point)) ||
                    math.any(math.abs(ScanCell(point) - ScanCell(position)) > 3) ||
                    C3Diplomacy.IsHostile(entities, owner, entities.GetComponentData<WorldEntityOwner>(candidate).SlotId.Value)) continue;
                var index = entities.GetComponentData<C3NationUnitIndex>(candidate);
                ref C3GameplayDefinitionBlob protector = ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex);
                if (protector.Protector != 0 &&
                    (protector.Capabilities & C3GameplayCapabilityFlags.Building) == 0) return false;
            }
            return true;
        }

        private int2 ScanCell(float2 position) => (int2)math.floor(new float2(
            position.x + projection.Heightmap.Width / 2,
            projection.Heightmap.Height / 2 - position.y) / C3CombatTerritory.CellSize);

        [Flags]
        private enum CursorSelection : byte { None = 0, Peasant = 1, Move = 2, Capture = 4, Attack = 8 }

        private struct CursorSelectionSummary
        {
            public CursorSelection Flags;
            public int AttackMask;
        }

        private CursorSelection SelectedCursorFlags(Entity target = default)
        {
            EntityManager entities = client.World.EntityManager;
            var catalog = definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>();
            if (!cursorSelectionCached)
            {
                cursorSelection.CompleteDependency();
                using NativeReference<CursorSelectionSummary> found = new(Allocator.TempJob);
                new CursorSelectionJob
                {
                    Owners = entities.GetComponentTypeHandle<C3Owner>(true),
                    Lives = entities.GetComponentTypeHandle<C3LifeState>(true),
                    Definitions = entities.GetComponentTypeHandle<C3NationUnitIndex>(true),
                    Catalog = catalog.Blob, Found = found
                }.Run(cursorSelection);
                cursorSelectionSummary = found.Value;
                cursorSelectionCached = true;
                cursorPeasantSelected = (cursorSelectionSummary.Flags & CursorSelection.Peasant) != 0;
            }
            if (target == Entity.Null) return cursorSelectionSummary.Flags;
            int material = catalog.Blob.Value.DefinitionAt(
                entities.GetComponentData<C3NationUnitIndex>(target).BlobArrayIndex).MaterialMask;
            if (!cursorMaterialFlags.TryGetValue(material, out CursorSelection flags))
            {
                flags = cursorSelectionSummary.Flags;
                if ((cursorSelectionSummary.AttackMask & material) != 0) flags |= CursorSelection.Attack;
                cursorMaterialFlags.Add(material, flags);
            }
            return flags;
        }

        // A 50k selection is visited in Burst, without per-entity managed calls.
        [BurstCompile]
        private struct CursorSelectionJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<C3Owner> Owners;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            public NativeReference<CursorSelectionSummary> Found;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<C3Owner> owners = chunk.GetNativeArray(ref Owners);
                NativeArray<C3LifeState> lives = chunk.GetNativeArray(ref Lives);
                NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definitions);
                ChunkEntityEnumerator entities = new(useEnabledMask, chunkEnabledMask, chunk.Count);
                CursorSelectionSummary summary = Found.Value;
                while (entities.NextEntityIndex(out int index))
                {
                    if (owners[index].PlayerIndex != 0 || !lives[index].IsAlive || !definitions[index].IsResolved) continue;
                    ref C3GameplayDefinitionBlob definition = ref Catalog.Value.DefinitionAt(definitions[index].BlobArrayIndex);
                    if (definition.Usage == C3ObjectUsage.Peasant) summary.Flags |= CursorSelection.Peasant;
                    if ((definition.Capabilities & C3GameplayCapabilityFlags.Movement) != 0) summary.Flags |= CursorSelection.Move;
                    if (definition.Capture == 0 && (definition.Capabilities & C3GameplayCapabilityFlags.Building) == 0)
                        summary.Flags |= CursorSelection.Capture;
                    if (definition.IsHealer) continue;
                    // The original's kill test accepts either mask, not their intersection.
                    summary.AttackMask |= definition.KillMask;
                    for (byte weapon = 0; weapon < definition.WeaponCount; weapon++)
                        summary.AttackMask |= C3CombatDefinitions.WeaponAtPhysical(ref definition, weapon).AttackMask;
                }
                Found.Value = summary;
            }
        }

        // A lone selected ferry over a point where a move order lands it, by
        // the authority's own rule; with ferry landing spots on, any
        // selection of only own ferries, by the rule their spots follow
        // (C3FerryLandings.IsLanding). Never where fog hides the ground, so
        // the cursor traces no shore the player has not seen: asked every
        // frame, as it is one cell's test. Whether the selection is ferries is
        // asked again only for another selection, so a large selection is
        // not walked as fog changes; the landing for another point, selection
        // or fog view, as its ladder comes down by the exact point and needs
        // that ground in sight.
        private bool FerryWillLand(Camera camera, Vector2 pointer)
        {
            if (!projection.TryProject(camera, pointer, out Vector3 point) || !FogShows(point) ||
                cursorNavigationMaps.CalculateEntityCount() != 1)
                return false;
            bool spots = formationPreview.LandingSpotsOn;
            int selection = SelectionVersion() * 2 + (spots ? 1 : 0);
            if (selection != landingSelection)
            {
                landingSelection = selection;
                landingFog = -1;
                landingFerries = SelectedFerries(spots);
            }
            if (landingFerries == null) return false;
            int fog = client.World.GetExistingSystemManaged<C3ClientFogSystem>()?.Changes ?? 0;
            float2 target = new(point.x, point.z);
            if (target.Equals(landingPoint) && fog == landingFog) return landingShown;
            landingPoint = target;
            landingFog = fog;
            return landingShown = C3FerryLandings.IsLanding(client.World.EntityManager, landingFerries, target);
        }

        // The selection when it is a lone own ferry, or with ferry landing
        // spots on only own ferries; otherwise none.
        private List<Entity>? SelectedFerries(bool spots)
        {
            int count = selectedUnits.CalculateEntityCount();
            if (count == 0 || count > 1 && !spots) return null;
            List<Entity> own = CollectOwnSelected(selectedUnits);
            if (own.Count != count) return null;
            EntityManager entities = client.World.EntityManager;
            foreach (Entity ferry in own)
            {
                C3NationUnitIndex index = entities.GetComponentData<C3NationUnitIndex>(ferry);
                if (!index.IsResolved ||
                    C3WorldCatalogAccess.Get(entities).NationUnits.DefinitionAt(index.BlobArrayIndex - 1)
                        .Definition.Transport == null)
                    return null;
            }
            return new List<Entity>(own);
        }

        // Whether fog leaves the ground at a point in sight. The overlay is
        // black over a fogged cell's far side, so ground counts only in a
        // cell the player sees.
        private bool FogShows(Vector3 point) =>
            client.World.GetExistingSystemManaged<C3ClientFogSystem>()?.View.IsVisible(new float2(point.x, point.z)) ?? true;

        // Selected land units over an own moored ferry with room left show the
        // go-inside cursor, as over a mine.
        private bool CanBoardFerry(EntityManager entityManager, Entity ferry)
        {
            if (selectedUnits.IsEmpty ||
                client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>() is not { AnyLadderDown: true })
                return false;
            if (!entityManager.HasComponent<C3ReplicatedUnitActivityStep>(ferry) ||
                entityManager.GetComponentData<C3ReplicatedUnitActivityStep>(ferry).Moored == 0 ||
                entityManager.GetComponentData<C3Owner>(ferry).PlayerIndex != 0 ||
                !HasRoom(entityManager, ferry))
                return false;
            using NativeArray<Entity> units = selectedUnits.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in units)
            {
                if (entityManager.GetComponentData<C3Owner>(unit).PlayerIndex == 0 &&
                    entityManager.HasComponent<C3UnitNavigationTraversal>(unit) &&
                    entityManager.GetComponentData<C3UnitNavigationTraversal>(unit).Kind ==
                        C3NavigationTraversalKind.Land)
                    return true;
            }

            return false;
        }

        // Capacity plus its single_inside research against those aboard.
        private bool HasRoom(EntityManager entityManager, Entity ferry)
        {
            C3NationUnitIndex index = entityManager.GetComponentData<C3NationUnitIndex>(ferry);
            if (!index.IsResolved ||
                C3WorldCatalogAccess.Get(entityManager).NationUnits.DefinitionAt(index.BlobArrayIndex - 1)
                    .Definition.Transport is not C3TransportDefinition transport)
                return false;
            ulong ferryId = entityManager.GetComponentData<WorldEntityIdentity>(ferry).Id.Value;
            C3ResearchHostState host = default;
            C3ClientReplicationReceiveSystem.LocalEconomyOf(entityManager)?.Hosts.TryGetValue(ferryId, out host);
            int aboard = 0;
            using NativeArray<C3Interior> inside = interiorUnits.ToComponentDataArray<C3Interior>(Allocator.Temp);
            foreach (C3Interior interior in inside)
            {
                if (interior.HostEntityId == ferryId) aboard++;
            }

            return C3CommandRules.HasRoom(aboard, transport.Capacity + host.AddedTransport);
        }

    }
}
