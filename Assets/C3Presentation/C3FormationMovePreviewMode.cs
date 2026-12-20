// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Presentation
{
    internal sealed class C3FormationMovePreviewMode
    {
        private static readonly ProfilerMarker PreviewMarker = new("C3.Formation.MoveDragPreview");
        // The original's script-local SLogicFrmRotate setup; radii are world
        // units, angle is degrees.
        private const float MoveReactionRadius = 1f / 10;
        private const float MoveBlockRadius = 1f / 2;
        private const float MoveSamplingRadius = 1f / 2;
        private const float MoveSamplingAngleDegrees = 3f;
        private const float FormationSpacingScale = 0.8f;
        private static readonly ProfilerMarker CompleteMovePreviewMarker =
            new("C3.Commands.CompleteFormation");
        private static readonly ProfilerMarker SubmitMoveBatchMarker =
            new("C3.Commands.SubmitMoveBatch");
        private static readonly ProfilerCounterValue<int> MoveCommandsQueued =
            new(
                ProfilerCategory.Scripts,
                "C3 Formation Move Commands Queued",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                    ProfilerCounterOptions.ResetToZeroOnFlush);

        private readonly C3ClientSession client;
        private readonly C3GroundProjection projection;
        private readonly C3MoveOrderFeedback feedback;
        private readonly C3FormationCatalog formations;
        private readonly List<WorldEntityId> entityIds = new();
        private readonly List<Entity> dragEntities = new();
        private C3ControlSet dragOwners;
        // The groups the server splits the move into: each squad whole, then
        // the loose units (C3AuthorityCommandSystems.Squads ExecuteFormationMove).
        private readonly List<PreviewGroup> groups = new();
        private C3MoveGroup[] layout = System.Array.Empty<C3MoveGroup>();
        private readonly HashSet<ulong> facingSquads = new();
        private bool keptFacing;
        private bool hasResult;
        private bool layoutCached;
        private bool water;
        private Vector3 start;
        private Vector3 center;
        private Vector3 alignment;
        private Vector2 facing;
        private Vector3 cursor;
        private Vector2 direction;
        // The player's selection group: where its last move left it and its
        // facing, none before any. A minimap move gives the facing to the
        // loose units; the brush tests the loose units' heading and sorts them
        // by this group, not by the units.
        public float2? LooseFacing { get; private set; }
        public float2 LoosePosition { get; private set; }

        public void RememberLoose(float2 position, float2 facing)
        {
            LoosePosition = position;
            LooseFacing = facing;
        }
        // The engine's sampling anchor starts at +X and outlives a drag;
        // only a sampled direction moves it.
        private Vector2 samplingDirection = Vector2.right;

        private sealed class PreviewGroup
        {
            public ulong SquadId;
            public bool Ship;
            public readonly List<Entity> Entities = new();
            public readonly List<C3FormationMemberSnapshot> Members = new();
            public readonly List<int> Cells = new();
            public int Columns;
            public int Rows;
            public float Spacing;
        }

        private readonly C3Settings settings;

        // Ctrl over a landing with only ferries selected: each ferry's own
        // place, shown while the cursor rests and sent by the move click
        // (C3FerryLandings). Worked out again only for another selection,
        // and while ferries are selected for another point or fog view, as
        // the cursor's landing is, so the two never disagree; otherwise for
        // another cell, so a large selection is not walked every frame.
        private Dictionary<ulong, (float2 Hull, float2 Spot, bool Moors)>? landings;
        private int2 landingCell = new(int.MinValue);
        private float2 landingPoint;
        private int landingSelection = -1;
        private int landingFog = -1;
        private bool landingShown;
        private readonly List<Entity> ferries = new();
        private readonly List<Vector2> landingSpots = new();
        private readonly int[] oneCell = { 0 };

        public C3FormationMovePreviewMode(
            C3Settings settings,
            C3ClientSession client,
            C3GroundProjection projection,
            C3MoveOrderFeedback feedback,
            C3FormationCatalog formations)
        {
            this.settings = settings;
            this.client = client;
            this.projection = projection;
            this.feedback = feedback;
            this.formations = formations;
        }

        public bool Begin(Vector3 pressedPosition)
        {
            Clear();
            EntityManager entityManager = client.World.EntityManager;
            using EntityQuery catalogs = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            if (catalogs.CalculateEntityCount() != 1)
            {
                return false;
            }

            C3NationUnitCatalogReference catalog = catalogs.GetSingleton<
                C3NationUnitCatalogReference>();
            if (!catalog.Blob.IsCreated)
            {
                return false;
            }

            using EntityQuery selected = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(),
                ComponentType.ReadOnly<C3Unit>(),
                ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<C3NationUnitIndex>());
            // Whole columns at once: a selection runs to thousands of units,
            // and one EntityManager call per unit and component held the click.
            using NativeArray<Entity> selectedEntities = selected.ToEntityArray(
                Allocator.Temp);
            using NativeArray<WorldEntityOwner> selectedOwners =
                selected.ToComponentDataArray<WorldEntityOwner>(Allocator.Temp);
            using NativeArray<WorldEntityIdentity> selectedIdentities =
                selected.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            using NativeArray<LocalTransform> selectedTransforms =
                selected.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using NativeArray<C3NationUnitIndex> selectedDefinitions =
                selected.ToComponentDataArray<C3NationUnitIndex>(Allocator.Temp);
            entityManager.CompleteDependencyBeforeRO<C3SquadRuntime>();
            // EntityManager hands out no lookups; any client system does.
            ComponentLookup<C3SquadRuntime> squads = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()
                .GetComponentLookup<C3SquadRuntime>(true);
            C3ControlSet controls = client.ControlledSlots;
            Vector3 selectedCenter = default;
            float2 selectedFacing = default;
            PreviewGroup loose = new();
            for (int index = 0; index < selectedEntities.Length; index++)
            {
                Entity entity = selectedEntities[index];
                WorldEntityOwner owner = selectedOwners[index];
                if (!controls.Contains(owner.SlotId))
                    continue;

                if (!TryRadius(catalog, selectedDefinitions[index], out float radius))
                {
                    Cancel();
                    return false;
                }

                WorldEntityId entityId = selectedIdentities[index].Id;
                LocalTransform transform = selectedTransforms[index];
                entityIds.Add(entityId);
                dragEntities.Add(entity);
                dragOwners = dragOwners.With(owner.SlotId);
                bool inSquad = squads.TryGetComponent(entity, out C3SquadRuntime memberSquad);
                ulong squadId = inSquad ? memberSquad.SquadId : 0;
                bool ship = catalog.Blob.Value.DefinitionAt(selectedDefinitions[index]
                    .BlobArrayIndex).Medium == C3ObjectMedium.Water;
                if (squadId == 0)
                {
                    PreviewGroup group = ship ? new PreviewGroup { Ship = true } : loose;
                    if (ship) groups.Add(group);
                    group.Entities.Add(entity);
                    group.Members.Add(new C3FormationMemberSnapshot(entityId.Value, transform.Position.xz, radius));
                }
                else if (!groups.Exists(group => group.SquadId == squadId))
                {
                    groups.Add(new PreviewGroup { SquadId = squadId });
                }

                selectedCenter += new Vector3(
                    transform.Position.x,
                    transform.Position.y,
                    transform.Position.z);
                if (squadId != 0 && facingSquads.Add(squadId))
                    selectedFacing += math.lengthsq(memberSquad.GroupFacing) > 0 ? memberSquad.GroupFacing : memberSquad.Facing;
            }

            if (dragEntities.Count == 0)
            {
                Cancel();
                return false;
            }

            if (groups.Count > 0)
            {
                using EntityQuery squadUnits = entityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<C3Unit>(),
                    ComponentType.ReadOnly<C3SquadRuntime>(),
                    ComponentType.ReadOnly<C3LifeState>(),
                    ComponentType.ReadOnly<WorldEntityIdentity>(),
                    ComponentType.ReadOnly<LocalTransform>(),
                    ComponentType.ReadOnly<C3NationUnitIndex>());
                using NativeArray<Entity> squadEntities = squadUnits.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in squadEntities)
                {
                    // A ship's one-ship group has no squad: loose units are not its members.
                    ulong squadId = entityManager.GetComponentData<C3SquadRuntime>(entity).SquadId;
                    PreviewGroup group = squadId == 0 ? null : groups.Find(item => item.SquadId == squadId);
                    if (group == null || !entityManager.GetComponentData<C3LifeState>(entity).IsAlive) continue;
                    if (!TryRadius(entityManager, catalog, entity, out float radius))
                    {
                        Cancel();
                        return false;
                    }

                    group.Entities.Add(entity);
                    group.Members.Add(new C3FormationMemberSnapshot(
                        entityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                        entityManager.GetComponentData<LocalTransform>(entity).Position.xz, radius));
                }
            }

            water = loose.Members.Count == 0 && groups.All(group => catalog.Blob.Value.DefinitionAt(
                entityManager.GetComponentData<C3NationUnitIndex>(group.Entities[0]).BlobArrayIndex).Medium == C3ObjectMedium.Water);
            selectedCenter /= dragEntities.Count;
            // 08bdce30 turns a click from the squads' centres when any squad
            // is selected.
            if (groups.Count > 0)
                selectedCenter = groups.Aggregate(Vector3.zero, (sum, squad) => sum + squad.Entities.Aggregate(Vector3.zero,
                    (inner, entity) => inner + (Vector3)entityManager.GetComponentData<LocalTransform>(entity).Position) /
                    squad.Entities.Count) / groups.Count;
            if (loose.Members.Count > 0) groups.Add(loose);
            layout = new C3MoveGroup[groups.Count];
            selectedFacing = math.normalizesafe(selectedFacing, new float2(0, 1));
            facing = new Vector2(selectedFacing.x, selectedFacing.y);
            start = pressedPosition;
            center = pressedPosition;
            alignment = selectedCenter;
            cursor = pressedPosition;
            Update(cursor);
            return true;
        }

        // keepFacing (SLogicFrmRotateSetStaticDir, SETUPPOINTFORMATION):
        // each squad keeps its own heading and the loose units take the
        // squads' average; with no squad selected it changes nothing.
        public void Update(Vector3 currentCursor, bool keepFacing = false)
        {
            using var previewScope = PreviewMarker.Auto();
            cursor = currentCursor;
            keptFacing = keepFacing;
            Vector2 dragDirection = new(cursor.x - start.x, cursor.z - start.z);
            if (dragDirection.sqrMagnitude >
                MoveReactionRadius * MoveReactionRadius)
            {
                direction = dragDirection.sqrMagnitude <
                    MoveSamplingRadius * MoveSamplingRadius
                    ? SampleDirection(dragDirection)
                    : dragDirection.normalized;
            }
            else
            {
                Vector2 alignmentDirection = new(
                    center.x - alignment.x,
                    center.z - alignment.z);
                if (alignmentDirection.sqrMagnitude <
                    MoveBlockRadius * MoveBlockRadius)
                {
                    hasResult = false;
                    feedback.HideFormation();
                    return;
                }

                direction = alignmentDirection.normalized;
            }

            if (keepFacing && facingSquads.Count > 0)
            {
                direction = facing;
            }

            if (!layoutCached && !TryCacheLayout())
            {
                hasResult = false;
                feedback.HideFormation();
                return;
            }

            hasResult = true;
            C3RuleCatalog moveRules = C3WorldCatalogAccess.Get(client.World.EntityManager).Rules;
            C3FormationPlanner.LayoutGroups(layout, new float2(center.x, center.z), new float2(direction.x, direction.y),
                water ? moveRules.WaterMoveBrush : moveRules.LandMoveBrush, keepFacing);
            for (int index = 0; index < groups.Count; index++)
            {
                PreviewGroup group = groups[index];
                Vector2 groupDirection = new(layout[index].Direction.x, layout[index].Direction.y);
                Vector3 target = new(layout[index].Target.x, center.y, layout[index].Target.y);
                feedback.ShowFormation(
                    target - (settings.Current.SquadCenterOnFirstRow
                        ? new Vector3(groupDirection.x, 0, groupDirection.y) * ((group.Rows - 1) * 0.5f * group.Spacing)
                        : Vector3.zero),
                    group.Columns,
                    group.Rows,
                    group.Cells,
                    groupDirection,
                    group.Spacing,
                    group.Spacing,
                    append: index > 0);
            }
        }

        public void Complete(bool append = false, bool attackMove = false)
        {
            using (CompleteMovePreviewMarker.Auto())
            {
                feedback.HideFormation();
                if (!hasResult)
                {
                    MoveCommandsQueued.Value = 0;
                    Clear();
                    return;
                }

                // Resolve captured entity handles once, without gateway lookups.
                // A despawn drops a member; a foreign member cancels the drag.
                EntityManager entities = client.World.EntityManager;
                C3ControlSet controls = client.ControlledSlots;
                entityIds.Clear();
                if ((dragOwners.Mask & ~controls.Mask) == 0)
                    foreach (Entity entity in dragEntities)
                    {
                        if (!entities.Exists(entity) || !entities.HasComponent<WorldEntityOwner>(entity)) continue;
                        if (!controls.Contains(entities.GetComponentData<WorldEntityOwner>(entity).SlotId))
                        {
                            entityIds.Clear();
                            break;
                        }
                        entityIds.Add(entities.GetComponentData<WorldEntityIdentity>(entity).Id);
                    }
                if (entityIds.Count == 0)
                {
                    MoveCommandsQueued.Value = 0;
                    Clear();
                    return;
                }

                bool commandQueued;
                using (SubmitMoveBatchMarker.Auto())
                {
                    commandQueued = (attackMove
                        ? client.Commands.AttackMoveFormation(entityIds, new float2(center.x, center.z),
                            new float2(direction.x, direction.y), append,
                            centerOnFirstRow: settings.Current.SquadCenterOnFirstRow, keepFacing: keptFacing,
                            loosePosition: LoosePosition, looseFacing: LooseFacing ?? default)
                        : client.Commands.MoveFormation(entityIds, new float2(center.x, center.z),
                            new float2(direction.x, direction.y), append,
                            centerOnFirstRow: settings.Current.SquadCenterOnFirstRow, keepFacing: keptFacing,
                            loosePosition: LoosePosition, looseFacing: LooseFacing ?? default)) ==
                        PlayerCommandSubmissionResult.Queued;
                }

                MoveCommandsQueued.Value += commandQueued ? 1 : 0;
                if (commandQueued)
                {
                    feedback.ShowDestination(center);
                    int loose = groups.FindIndex(group => group.SquadId == 0 && !group.Ship);
                    if (loose >= 0)
                        RememberLoose(layout[loose].Target + layout[loose].Direction * layout[loose].Front,
                            new float2(direction.x, direction.y));
                }

                Clear();
            }
        }

        // Ferry landing spots are a helper.
        public bool LandingSpotsOn => settings.Effective.FerryLandingSpots;

        // maps: the caller's query for the navigation map, kept across
        // frames, since this runs every frame Ctrl is held.
        public void Hover(Vector3? point, int selection, EntityQuery maps)
        {
            if (point is not { } at || !LandingSpotsOn)
            {
                EndHover();
                return;
            }
            EntityManager entityManager = client.World.EntityManager;
            if (maps.CalculateEntityCount() != 1 ||
                !C3Navigation.C3NavigationMapQueries.TryWorldToCell(ref maps.GetSingleton<C3Navigation.C3NavigationMap>().Blob.Value,
                    at, out C3Navigation.C3NavigationCell hovered))
            {
                EndHover();
                return;
            }
            int2 cell = new(hovered.Column, hovered.Row);
            int fog = client.World.GetExistingSystemManaged<C3ClientFogSystem>()?.Changes ?? 0;
            float2 hoveredPoint = new(at.x, at.z);
            if (selection == landingSelection &&
                (ferries.Count == 0 ? cell.Equals(landingCell) : hoveredPoint.Equals(landingPoint) && fog == landingFog)) return;
            landingCell = cell;
            landingPoint = hoveredPoint;
            landingSelection = selection;
            landingFog = fog;

            ferries.Clear();
            using (EntityQuery selected = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3Selected>(),
                       ComponentType.ReadOnly<C3Unit>(), ComponentType.ReadOnly<WorldEntityOwner>()))
            using (NativeArray<Entity> units = selected.ToEntityArray(Allocator.Temp))
                foreach (Entity unit in units)
                {
                    // Only own ferries, as the landing cursor reads the selection.
                    if (!client.ControlledSlots.Contains(entityManager.GetComponentData<WorldEntityOwner>(unit).SlotId) ||
                        C3WorldCatalogAccess.CountryUnitOf(entityManager, unit).Definition.Transport == null)
                    {
                        ferries.Clear();
                        break;
                    }
                    ferries.Add(unit);
                }
            landings = ferries.Count == 0 ? null : C3FerryLandings.AssignLandings(entityManager, ferries, new float2(at.x, at.z));
            if (landings == null)
            {
                HideHover();
                return;
            }

            // A one-ship group's cell, as Begin draws it, with one facing
            // arrow, on the ferry landing nearest the target; each landing
            // marked where its ladder comes down.
            C3GameplayDefinition definition = C3WorldCatalogAccess.CountryUnitOf(entityManager, ferries[0]).Definition;
            float size = definition.FormationRadiusTiles * 4f * FormationSpacingScale;
            float2 target = new(at.x, at.z);
            ulong lead = landings.Where(entry => entry.Value.Moors)
                .OrderBy(entry => math.distancesq(entry.Value.Hull, target)).Select(entry => entry.Key).FirstOrDefault();
            landingSpots.Clear();
            int index = 0;
            foreach (var (id, landing) in landings)
            {
                float2 facing = math.normalizesafe(landing.Spot - landing.Hull);
                feedback.ShowFormation(new Vector3(landing.Hull.x, at.y, landing.Hull.y), 1, 1, oneCell, (Vector2)facing, size, size,
                    append: index++ > 0, arrow: id == lead);
                if (landing.Moors) landingSpots.Add(landing.Hull + facing * definition.Transport!.Value.LandingDistance);
            }
            feedback.ShowLandingSpots(landingSpots);
            landingShown = true;
        }

        // The move click under the hover: each ferry its own landing order.
        public bool SendHover(bool append)
        {
            if (landings == null || !C3FerryLandings.Send(client.Commands, landings, append)) return false;
            EndHover();
            return true;
        }

        public void EndHover()
        {
            HideHover();
            landings = null;
            landingCell = new int2(int.MinValue);
            landingSelection = -1;
            landingFog = -1;
        }

        private void HideHover()
        {
            if (!landingShown) return;
            landingShown = false;
            feedback.HideFormation();
            feedback.ShowLandingSpots(System.Array.Empty<Vector2>());
        }

        public void Cancel()
        {
            feedback.HideFormation();
            Clear();
        }

        private void Clear()
        {
            dragEntities.Clear();
            dragOwners = default;
            hasResult = false;
            entityIds.Clear();
            groups.Clear();
            facingSquads.Clear();
            keptFacing = false;
            layoutCached = false;
        }

        private static bool TryRadius(EntityManager entityManager, C3NationUnitCatalogReference catalog,
            Entity entity, out float radius) =>
            TryRadius(catalog, entityManager.GetComponentData<C3NationUnitIndex>(entity), out radius);

        private static bool TryRadius(C3NationUnitCatalogReference catalog, C3NationUnitIndex definitionIndex,
            out float radius)
        {
            radius = 0f;
            if (!definitionIndex.IsResolved ||
                definitionIndex.BlobArrayIndex >= catalog.Blob.Value.NationUnits.Length)
                return false;
            ref C3GameplayDefinitionBlob definition = ref catalog.Blob.Value.DefinitionAt(definitionIndex.BlobArrayIndex);
            radius = definition.FormationRadiusTiles;
            return (definition.Capabilities & C3GameplayCapabilityFlags.Movement) != 0;
        }

        // Each group's grid as the server builds it: a squad keeps its
        // formation's cells, loose units take the planner's grid.
        private bool TryCacheLayout()
        {
            EntityManager entityManager = client.World.EntityManager;
            for (int index = 0; index < groups.Count; index++)
            {
                PreviewGroup group = groups[index];
                ref C3MoveGroup move = ref layout[index];
                float2 position = default;
                float2 meanFacing = default;
                foreach (Entity entity in group.Entities)
                {
                    LocalTransform transform = entityManager.GetComponentData<LocalTransform>(entity);
                    position += transform.Position.xz;
                    meanFacing += math.mul(transform.Rotation, new float3(0, 0, 1)).xz;
                }

                move.Position = position / group.Entities.Count;
                move.Facing = math.normalizesafe(meanFacing, new float2(0, 1));
                if (group.SquadId == 0 && !group.Ship)
                {
                    move.Position = LoosePosition;
                    move.Facing = LooseFacing ?? new float2(1, 0);
                }
                group.Cells.Clear();
                if (group.SquadId == 0)
                {
                    if (!C3FormationPlanner.TryBuild(group.Members, new float2(center.x, center.z),
                            new float2(direction.x, direction.y), out C3FormationPlan plan))
                        return false;
                    // A one-ship group spaces its cell at 0.8 of the planner's.
                    move.Squad = group.Ship;
                    group.Spacing = group.Ship ? plan.Spacing * 0.8f : plan.Spacing;
                    group.Columns = plan.Columns;
                    group.Rows = plan.Rows;
                    group.Cells.AddRange(plan.OccupiedCells);
                }
                else
                {
                    C3SquadRuntime squad = entityManager.GetComponentData<C3SquadRuntime>(group.Entities[0]);
                    move.Squad = true;
                    // The group its last move order left, as the server reads it.
                    if (math.lengthsq(squad.GroupFacing) == 0)
                        move.Facing = math.normalizesafe(squad.Facing, move.Facing);
                    else
                    {
                        move.Facing = squad.GroupFacing;
                        move.Position = squad.GroupCenter + (settings.Current.SquadCenterOnFirstRow
                            ? squad.GroupFacing * squad.GroupFrontRow : float2.zero);
                    }
                    group.Spacing = group.Members.Max(member => member.RadiusTiles) * 4f * FormationSpacingScale;
                    if (squad.FormationDefinitionId == -1)
                    {
                        group.Columns = squad.GridWidth;
                        group.Rows = squad.GridHeight;
                        foreach (Entity entity in group.Entities)
                        {
                            int slot = entityManager.GetComponentData<C3SquadRuntime>(entity).SlotIndex;
                            group.Cells.Add(slot / group.Columns * group.Columns + group.Columns - 1 - slot % group.Columns);
                        }
                    }
                    else
                    {
                        if (!formations.TryGet(squad.FormationDefinitionId, out C3Formation formation))
                            return false;
                        group.Columns = formation.Width;
                        group.Rows = formation.Height;
                        var slots = new HashSet<int>(group.Entities.Select(entity =>
                            entityManager.GetComponentData<C3SquadRuntime>(entity).SlotIndex));
                        int troopSlot = 0;
                        int leaderSlot = formation.UnitCount;
                        foreach (C3FormationSlot slot in formation.Slots)
                        {
                            int slotIndex = slot.IsOfficer ? leaderSlot++ : troopSlot++;
                            // ShowFormation uses left-increasing columns; the original's squad cells increase right.
                            if (slots.Contains(slotIndex))
                                group.Cells.Add(slot.Row * group.Columns + group.Columns - 1 - slot.Column);
                        }
                    }
                }

                move.Width = group.Columns * group.Spacing;
                move.Depth = group.Rows * group.Spacing;
                move.Front = settings.Current.SquadCenterOnFirstRow ? group.Spacing * 0.5f : move.Depth * 0.5f;
            }

            layoutCached = true;
            return true;
        }

        // A short drag turns in DeltaAngle steps from the anchor.
        private Vector2 SampleDirection(Vector2 desiredDirection)
        {
            float previousAngle = Mathf.Atan2(
                samplingDirection.y,
                samplingDirection.x);
            float desiredAngle = Mathf.Atan2(
                desiredDirection.y,
                desiredDirection.x);
            float deltaAngle = Mathf.DeltaAngle(
                previousAngle * Mathf.Rad2Deg,
                desiredAngle * Mathf.Rad2Deg);
            float sampledAngle = previousAngle + Mathf.Round(
                deltaAngle / MoveSamplingAngleDegrees) *
                MoveSamplingAngleDegrees * Mathf.Deg2Rad;
            samplingDirection = new Vector2(
                Mathf.Cos(sampledAngle),
                Mathf.Sin(sampledAngle));
            return samplingDirection;
        }
    }
}
