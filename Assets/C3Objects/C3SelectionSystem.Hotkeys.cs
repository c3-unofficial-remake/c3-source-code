// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Runtime;
using C3UI;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Objects
{
    public partial class C3SelectionSystem
    {
        private string lastIdleShortcut = string.Empty;
        private double lastIdleTap = double.NegativeInfinity;

        internal void ProcessSelectionHotkeys(Camera camera)
        {
            // Space centres on the selection as it goes down.
            if (Process.Hotkeys.Pressed("camera:selection"))
            {
                CenterSelection(camera);
                return;
            }
            foreach (C3HotkeyDefinition definition in C3Hotkeys.Definitions)
            {
                if (definition.Category != "selection" || !Process.Hotkeys.Pressed(definition.Id)) continue;
                UnitControl.SetSelectedCommand(string.Empty);
                if (definition.Id is "select:idlepeasants" or "select:idlemines")
                {
                    double now = UnityEngine.Time.timeAsDouble;
                    if (lastIdleShortcut == definition.Id && now - lastIdleTap <= DoubleClickSeconds)
                        CenterSelection(camera);
                    else World.GetExistingSystemManaged<C3SelectionUiSystem>()
                        ?.SelectIdleEconomy(definition.Id == "select:idlemines");
                    lastIdleShortcut = definition.Id;
                    lastIdleTap = now;
                }
                else SelectHotkey(definition.Id, camera);
                return;
            }
        }

        internal void CenterSelection(Camera camera)
        {
            if (camera == null) return;
            using NativeArray<Entity> selected = selectedRoots.ToEntityArray(Allocator.Temp);
            if (selected.Length == 0) return;
            Vector3 center = Vector3.zero;
            foreach (Entity entity in selected)
                center += (Vector3)EntityManager.GetComponentData<LocalTransform>(entity).Position;
            center /= selected.Length;
            center.y = GroundProjection.Height(center.x, center.z);
            camera.GetComponent<C3Terrain.C3TerrainCameraController>()?.CenterOnWorldPoint(
                center, GroundProjection.Heightmap.Width, GroundProjection.Heightmap.Height);
        }

        internal void SelectHotkey(string action, Camera camera)
        {
            picked.Clear();
            bool sameType = action is "select:sametype" or "select:addsametype" or
                "select:allsametype" or "select:addallsametype";
            bool append = action is "select:addsametype" or "select:addallsametype";
            if (sameType)
            {
                using NativeArray<Entity> selected = selectedRoots.ToEntityArray(Allocator.Temp);
                if (selected.Length == 0) return;
                EnsureSquadSnapshot();
                using NativeList<Entity> matching = new(Allocator.Temp);
                var seenTypes = new System.Collections.Generic.HashSet<(FixedString64Bytes, FixedString128Bytes)>();
                bool allTypes = Process.Settings.Current.ZSelectsAllTypes;
                bool squadSel = false;
                if (allTypes)
                    foreach (Entity entity in selected)
                        if (EntityManager.HasComponent<C3SquadRuntime>(entity) &&
                            EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId != 0)
                        {
                            squadSel = true;
                            break;
                        }
                (FixedString64Bytes, FixedString128Bytes) previousType = default;
                C3FormationCatalog formations = C3WorldCatalogAccess.Get(EntityManager).Formations;
                int typeCount = allTypes ? selected.Length : 1;
                // The query lists the selection in chunk order, which shifts as
                // components come and go; the default shortcut takes the type
                // the unit control shows first instead, so the same selection
                // always expands the same type.
                if (!allTypes) FirstShown(selected);
                for (int selectedIndex = 0; selectedIndex < typeCount; selectedIndex++)
                {
                    Entity representative = selected[selectedIndex];
                    C3SquadRuntime squad = EntityManager.HasComponent<C3SquadRuntime>(representative)
                        ? EntityManager.GetComponentData<C3SquadRuntime>(representative) : default;
                    // The default shortcut expands only the first squad's troop type.
                    if (!allTypes && squad.SquadId != 0 && formations.TryGet(squad.FormationDefinitionId, out var formation) &&
                        squads.TryGetFirstValue(squad.SquadId, out Entity member, out var iterator))
                    {
                        int firstSlot = int.MaxValue;
                        do
                        {
                            int slot = EntityManager.GetComponentData<C3SquadRuntime>(member).SlotIndex;
                            if (slot < formation.UnitCount && slot < firstSlot)
                            {
                                representative = member;
                                firstSlot = slot;
                            }
                        } while (squads.TryGetNextValue(out member, ref iterator));
                    }
                    var type = EntityManager.GetComponentData<C3Selectable>(representative);
                    var typeKey = (type.CountryId, type.TypeId);
                    if (selectedIndex != 0 && typeKey == previousType) continue;
                    previousType = typeKey;
                    if (!seenTypes.Add(typeKey)) continue;
                    matching.Clear();
                    bool onMap = action is "select:allsametype" or "select:addallsametype";
                    if (onMap) Picker.PickSameTypeOnMap(EntityManager, allSelectable, type, PickTargets, matching);
                    else if (camera != null) Picker.PickSameTypeOnScreen(EntityManager, allSelectable, camera, type, PickTargets, matching);
                    // The original applies one squadSel flag to every collected type.
                    if (allTypes ? !squadSel : squad.SquadId == 0 && IsFreeLeaderType(formations, type))
                        for (int index = matching.Length - 1; index >= 0; index--)
                            if (EntityManager.HasComponent<C3SquadRuntime>(matching[index]) &&
                                EntityManager.GetComponentData<C3SquadRuntime>(matching[index]).SquadId != 0)
                                matching.RemoveAt(index);
                    picked.AddRange(matching.AsArray());
                }
            }
            else
            {
                using EntityQuery definitions = EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<C3NationUnitCatalogReference>());
                Picker.PickHotkey(EntityManager, allSelectable, action,
                    definitions.GetSingleton<C3NationUnitCatalogReference>().Blob, picked);
            }
            // Select-all hotkeys follow the original's selection priority
            // (free land units, then guarding land units, then ships).
            C3BoxSelection? boxOverride = action is "select:allunits" or "select:militaryunits"
                ? C3BoxSelection.LandUnitsFirst : null;
            ApplySelection(picked.AsArray(), append, prioritizeGroup: true, boxSelectionOverride: boxOverride);
        }

        // Moves to the front the entity whose type the unit control shows
        // first: squads by their number, then loose types by country and
        // roster place (C3SelectionUiSystem.RosterOrder).
        private void FirstShown(NativeArray<Entity> selected)
        {
            var countries = C3WorldCatalogAccess.Get(EntityManager).Nations.All;
            (int, int, int) Order(Entity entity)
            {
                if (EntityManager.HasComponent<C3SquadRuntime>(entity) &&
                    EntityManager.GetComponentData<C3SquadRuntime>(entity) is { SquadId: not 0 } squad)
                    return (0, squad.RosterIndex, 0);
                C3NationUnit unit = C3WorldCatalogAccess.CountryUnitOf(EntityManager, entity);
                int country = 0;
                while (country < countries.Count &&
                       !countries[country].Sid.Equals(unit.Id.NationSid.ToString(), System.StringComparison.OrdinalIgnoreCase))
                    country++;
                return (1, country, unit.Priority);
            }
            int first = 0;
            (int, int, int) best = Order(selected[0]);
            for (int index = 1; index < selected.Length; index++)
            {
                (int, int, int) order = Order(selected[index]);
                if (order.CompareTo(best) >= 0) continue;
                best = order;
                first = index;
            }
            (selected[0], selected[first]) = (selected[first], selected[0]);
        }
    }
}
