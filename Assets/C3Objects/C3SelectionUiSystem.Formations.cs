// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3UI.Controls.Hud;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using C3Replication;

namespace C3Objects
{
    // The HUD's formation panel (C3HudFormations): the local player's
    // formations, or the watched side's for a spectator, counted with the HUD's counts and whenever the selection
    // changes, and the minimap mark of the one under the pointer, which
    // follows it every frame through the selection's squad roster.
    public partial class C3SelectionUiSystem
    {
        private EntityQuery formationMembers;
        // Per formation definition, its troop slot count: members in later
        // slots are its officer and drummer.
        private NativeHashMap<int, int> formationTroopSlots;
        // Per gameplay definition (blob index - 1): a ship, whose one-ship
        // squad the original never counts as a squad.
        private NativeArray<bool> formationShips;
        private NativeHashMap<ulong, FormationFacts> formationFacts;
        private readonly List<(ulong Id, FormationFacts Facts)> formationOrder = new();
        private readonly List<C3HudFormation> shownFormations = new();
        private readonly Dictionary<C3NationUnitId, string> formationIcons = new();
        private bool formationPreviewShown;

        private void CreateFormationQueries()
        {
            formationMembers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<C3SquadRuntime>(), ComponentType.ReadOnly<WorldEntityOwner>(),
                    ComponentType.ReadOnly<C3LifeState>(), ComponentType.ReadOnly<C3NationUnitIndex>()
                },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            formationFacts = new NativeHashMap<ulong, FormationFacts>(16, Allocator.Persistent);
        }

        private void DisposeFormations()
        {
            if (formationTroopSlots.IsCreated) formationTroopSlots.Dispose();
            if (formationShips.IsCreated) formationShips.Dispose();
            formationFacts.Dispose();
        }

        private void UpdateFormations(bool refresh)
        {
            if (refresh) RefreshFormations();
            ulong hovered = UnitControl.HoveredFormation;
            if (hovered == 0 && !formationPreviewShown) return;
            Vector2? preview = null;
            if (hovered != 0 && World.GetExistingSystemManaged<C3SelectionSystem>() is { } selection &&
                selection.TryGetSquadCentre(hovered, out float2 centre))
                preview = centre;
            formationPreviewShown = preview != null;
            if (UnitControl.Minimap is { } minimap) minimap.Preview = preview;
        }

        // The panel now, without waiting for the HUD cadence.
        internal void RefreshFormations()
        {
            CollectFormations();
            ShowFormations();
        }

        // Selects the formation, or adds it to the selection.
        public void SelectFormation(ulong formation, bool append)
        {
            CollectFormations();
            if (!formationFacts.TryGetValue(formation, out FormationFacts facts) || facts.Troops == 0) return;
            var member = new NativeArray<Entity>(1, Allocator.TempJob);
            member[0] = facts.Troop;
            try
            {
                World.GetExistingSystemManaged<C3SelectionSystem>().ApplyViewerSelection(member, append);
            }
            finally
            {
                member.Dispose();
            }
        }

        private void CollectFormations()
        {
            CompleteHudCollection();
            formationMembers.CompleteDependency();
            ScheduleFormations(default).Complete();
        }

        // Collects into formationFacts; the HUD cadence completes it with the
        // HUD's counts.
        private JobHandle ScheduleFormations(JobHandle inputs)
        {
            formationFacts.Clear();
            C3ControlSet controls = FormationSide();
            if (controls.IsEmpty) return inputs;
            if (!formationTroopSlots.IsCreated)
            {
                C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
                formationTroopSlots = new NativeHashMap<int, int>(catalogs.Formations.Count, Allocator.Persistent);
                for (int index = 0; index < catalogs.Formations.Count; index++)
                {
                    C3Formation formation = catalogs.Formations.DefinitionAt(index);
                    formationTroopSlots[formation.Id] = formation.UnitCount;
                }
                formationShips = new NativeArray<bool>(catalogs.NationUnits.Count, Allocator.Persistent);
                for (int index = 0; index < formationShips.Length; index++)
                    formationShips[index] = catalogs.NationUnits.DefinitionAt(index).Definition.Medium == C3ObjectMedium.Water;
            }
            return new CollectFormationsJob
            {
                Controls = controls,
                Entities = GetEntityTypeHandle(),
                Squads = GetComponentTypeHandle<C3SquadRuntime>(true),
                Owners = GetComponentTypeHandle<WorldEntityOwner>(true),
                Lives = GetComponentTypeHandle<C3LifeState>(true),
                Definitions = GetComponentTypeHandle<C3NationUnitIndex>(true),
                Ships = formationShips,
                Selected = GetComponentTypeHandle<C3Selected>(true),
                Interiors = GetComponentTypeHandle<C3Interior>(true),
                TroopSlots = formationTroopSlots,
                Formations = formationFacts
            }.Schedule(formationMembers, inputs);
        }

        // A spectator's panel is the watched side's, and empty while watching
        // everyone. A click on it only selects, as for a player.
        private C3ControlSet FormationSide()
        {
            C3LocalPlayer player = LocalPlayer;
            if (!player.IsSpectator) return player.Controls;
            return player.PrimarySlot.IsValid ? C3ControlSet.Of(player.PrimarySlot) : default;
        }

        private void ShowFormations()
        {
            formationOrder.Clear();
            foreach (var pair in formationFacts)
                if (pair.Value.Troops > 0) formationOrder.Add((pair.Key, pair.Value));
            formationOrder.Sort((a, b) => a.Facts.RosterIndex != b.Facts.RosterIndex
                ? a.Facts.RosterIndex.CompareTo(b.Facts.RosterIndex) : a.Id.CompareTo(b.Id));
            shownFormations.Clear();
            foreach ((ulong id, FormationFacts facts) in formationOrder)
                shownFormations.Add(new C3HudFormation(id, FormationIcon(facts.Troop), facts.Troops,
                    facts.RosterIndex + 1, facts.Selected));
            if (!SameItems(shownFormations, UnitControl.Formations))
                UnitControl.ApplyFormations(shownFormations.ToArray());
        }

        private string FormationIcon(Entity troop)
        {
            C3NationUnitId id = C3WorldCatalogAccess.IdOf(EntityManager, troop);
            if (!formationIcons.TryGetValue(id, out string? icon))
                formationIcons.Add(id, icon = IconCatalog.ResolveObjectIcon(id.ObjectSid.ToString(), isBuilding: false));
            return icon;
        }

        private struct FormationFacts
        {
            public int RosterIndex;
            public int Troops;
            // The troop in the lowest slot: the formation's icon and the
            // member a click selects it through.
            public Entity Troop;
            public int TroopSlot;
            public bool Selected;
        }

        [BurstCompile]
        private struct CollectFormationsJob : IJobChunk
        {
            public C3ControlSet Controls;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3SquadRuntime> Squads;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            [ReadOnly] public NativeArray<bool> Ships;
            [ReadOnly] public ComponentTypeHandle<C3Selected> Selected;
            // Members inside a ferry or a mine: no selection picks them.
            [ReadOnly] public ComponentTypeHandle<C3Interior> Interiors;
            [ReadOnly] public NativeHashMap<int, int> TroopSlots;
            public NativeHashMap<ulong, FormationFacts> Formations;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (chunk.Has(ref Interiors)) return;
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3SquadRuntime> squads = chunk.GetNativeArray(ref Squads);
                NativeArray<WorldEntityOwner> owners = chunk.GetNativeArray(ref Owners);
                NativeArray<C3LifeState> lives = chunk.GetNativeArray(ref Lives);
                NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definitions);
                bool selectable = chunk.Has(ref Selected);
                for (int index = 0; index < chunk.Count; index++)
                {
                    C3SquadRuntime squad = squads[index];
                    if (squad.SquadId == 0 || !lives[index].IsAlive || !Controls.Contains(owners[index].SlotId) ||
                        !TroopSlots.TryGetValue(squad.FormationDefinitionId, out int troopSlots)) continue;
                    int definition = definitions[index].BlobArrayIndex - 1;
                    if (!definitions[index].IsResolved || definition < 0 || definition >= Ships.Length || Ships[definition])
                        continue;
                    if (!Formations.TryGetValue(squad.SquadId, out FormationFacts facts))
                        facts = new FormationFacts { RosterIndex = squad.RosterIndex, TroopSlot = int.MaxValue };
                    facts.Selected |= selectable && chunk.IsComponentEnabled(ref Selected, index);
                    if (squad.SlotIndex < troopSlots)
                    {
                        facts.Troops++;
                        if (squad.SlotIndex < facts.TroopSlot) (facts.TroopSlot, facts.Troop) = (squad.SlotIndex, entities[index]);
                    }
                    Formations[squad.SquadId] = facts;
                }
            }
        }
    }
}
