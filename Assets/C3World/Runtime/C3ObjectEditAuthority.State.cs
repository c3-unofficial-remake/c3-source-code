// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // The Inspector's state edits, in place: the objects keep their ids. An
    // edit's undo is the values it replaced, which setting again undoes in
    // turn. While the match is paused only replication runs
    // (C3ServerPausedLoadingSystem), so each setter leaves the state its
    // systems would and marks what the replicas show.
    // A state the Inspector or the research window sets in place: hit points,
    // building progress (0 to 1), a building's own research level (a mine's,
    // a tower's, a ship's), a resource's amount, a field's growth stage and
    // regrowths used. The pose fields are not set in place: the Inspector
    // moves objects through Move edits.
    public enum C3ObjectStateField : byte { HitPoints, Progress, HostLevel, Amount, X, Z, Yaw, Stage, Regrowths }

    internal sealed partial class C3ObjectEditAuthority
    {
        // Sets the objects' field to the value, one undo entry; a joins edit
        // over a slider's drag continues the last one, which its first values
        // undo. Without record (Play's edits) it leaves no entry.
        public C3ObjectEditReply SetStates(EntityManager entities, WorldBootstrap bootstrap, ulong[] ids,
            C3ObjectStateField field, float value, bool joins, bool record = true)
        {
            entities.CompleteAllTrackedJobs();
            var states = new (ulong, C3ObjectStateField, float)[ids.Length];
            for (int index = 0; index < states.Length; index++) states[index] = (ids[index], field, value);
            var replaced = SetStates(entities, bootstrap, states);
            if (!record) return Reply(replaced.Length != 0, ids, history);
            joins = joins && joinable is { States: { Length: > 0 } } && history.Undo.Count != 0 && history.Undo[^1] == joinable;
            if (!joins) joinable = null;
            if (replaced.Length == 0) return Reply(false, Array.Empty<ulong>(), history);
            // The ids stay; the reply's selection is the edited objects.
            if (joins)
                history.Undo[^1] = joinable = new Entry(Nothing, Array.Empty<ulong>(), joinable!.SelectedBefore, ids, states:
                    joinable.States.Concat(replaced.Where(state =>
                        !joinable.States.Any(kept => kept.Id == state.Id && kept.Field == state.Field))).ToArray());
            else
            {
                joinable = new Entry(Nothing, Array.Empty<ulong>(), ids, ids, states: replaced);
                Push(joinable);
            }
            return Reply(true, ids, history);
        }

        // Sets each object's field to its value; returns the values those it
        // changed had.
        private (ulong Id, C3ObjectStateField Field, float Value)[] SetStates(EntityManager entities, WorldBootstrap bootstrap,
            IReadOnlyList<(ulong Id, C3ObjectStateField Field, float Value)> states)
        {
            var wanted = new HashSet<ulong>();
            foreach ((ulong id, _, _) in states) wanted.Add(id);
            var found = new Dictionary<ulong, Entity>();
            using (EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>()))
            using (NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp))
                foreach (Entity entity in all)
                    if (wanted.Contains(entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value))
                        found[entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value] = entity;
            using EntityQuery clock = entities.CreateEntityQuery(typeof(C3SimulationClock));
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick;
            var before = new List<(ulong, C3ObjectStateField, float)>();
            foreach ((ulong id, C3ObjectStateField field, float value) in states)
            {
                if (!found.TryGetValue(id, out Entity entity) ||
                    entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive ||
                    Read(entities, bootstrap, entity, field) is not { } old || old == value) continue;
                Write(entities, bootstrap, entity, field, value, tick);
                if (Read(entities, bootstrap, entity, field) != old) before.Add((id, field, old));
            }
            return before.ToArray();
        }

        // The field's value, or null where the object has none.
        internal static float? Read(EntityManager entities, WorldBootstrap bootstrap, Entity entity, C3ObjectStateField field)
        {
            switch (field)
            {
                case C3ObjectStateField.HitPoints when entities.HasComponent<C3Health>(entity):
                    return Health(entities, entity, keep: true).CurrentHitPoints;
                case C3ObjectStateField.Progress when Site(entities, entity):
                    C3ConstructionSite site = entities.GetComponentData<C3ConstructionSite>(entity);
                    return site.Status == C3ConstructionStatus.Complete ? 1f : site.Progress;
                case C3ObjectStateField.HostLevel when C3EconomyRules.HostLevels(bootstrap.Catalogs.Research,
                        C3WorldCatalogAccess.IdOf(entities, entity)).Count != 0:
                    return entities.HasComponent<C3ResearchHostState>(entity)
                        ? entities.GetComponentData<C3ResearchHostState>(entity).IndividualLevel : 0;
                case C3ObjectStateField.Amount when entities.HasComponent<C3SurfaceResource>(entity):
                    return entities.GetComponentData<C3SurfaceResource>(entity).HitPoints;
                case C3ObjectStateField.Stage when entities.HasComponent<C3FieldGrowth>(entity):
                    return (float)entities.GetComponentData<C3FieldGrowth>(entity).VisualStage;
                case C3ObjectStateField.Regrowths when entities.HasComponent<C3FieldGrowth>(entity):
                    return entities.GetComponentData<C3FieldGrowth>(entity).RegrowthsUsed;
                default:
                    return null;
            }
        }

        private void Write(EntityManager entities, WorldBootstrap bootstrap, Entity entity, C3ObjectStateField field,
            float value, ulong tick)
        {
            switch (field)
            {
                case C3ObjectStateField.HitPoints:
                    // Zero hit points would leave it alive but unselectable: Delete kills.
                    C3Health health = Health(entities, entity);
                    health.CurrentHitPoints = math.clamp((int)math.round(value), 1, health.MaximumHitPoints);
                    entities.SetComponentData(entity, health);
                    Mark<C3CombatReplication>(entities, entity);
                    Mark<C3ConstructionReplication>(entities, entity);
                    break;
                case C3ObjectStateField.Progress:
                    SetProgress(entities, entity, math.saturate(value), tick);
                    break;
                case C3ObjectStateField.HostLevel:
                    SetHostLevel(entities, bootstrap, entity, (int)math.round(value), tick);
                    break;
                case C3ObjectStateField.Amount:
                    // A felled tree is a stump, which a standing one is not.
                    C3SurfaceResource resource = entities.GetComponentData<C3SurfaceResource>(entity);
                    resource.HitPoints = math.max(0, (int)math.round(value));
                    if (resource.Kind == C3ResourceKind.Wood)
                        resource.StumpVariant = resource.HitPoints == 0
                            ? (byte)(resource.StumpVariant == 0 ? 1 : resource.StumpVariant) : (byte)0;
                    entities.SetComponentData(entity, resource);
                    Mark<C3SurfaceResourceReplication>(entities, entity);
                    break;
                case C3ObjectStateField.Stage:
                    SetStage(entities, entity, (C3FieldVisualStage)math.clamp((int)math.round(value), 0,
                        (int)C3FieldVisualStage.Mature), tick);
                    break;
                case C3ObjectStateField.Regrowths:
                    C3FieldGrowth growth = entities.GetComponentData<C3FieldGrowth>(entity);
                    growth.RegrowthsUsed = (byte)math.clamp((int)math.round(value), 0, 1);
                    entities.SetComponentData(entity, growth);
                    Mark<C3FieldGrowthReplication>(entities, entity);
                    break;
            }
        }

        // A field at this stage, as growing would leave it (the gathering
        // systems' GrowFields): ripe, it holds a full crop; before, none,
        // and its next stage comes a stage's time from now.
        private static void SetStage(EntityManager entities, Entity entity, C3FieldVisualStage stage, ulong tick)
        {
            using EntityQuery clock = entities.CreateEntityQuery(typeof(C3SimulationClock));
            C3FieldGrowth growth = entities.GetComponentData<C3FieldGrowth>(entity);
            C3SurfaceResource resource = entities.GetComponentData<C3SurfaceResource>(entity);
            bool mature = stage == C3FieldVisualStage.Mature;
            growth.VisualStage = stage;
            growth.NextStageTick = mature ? 0 : tick + C3FieldGrowthTiming.StageDurationTicks(
                C3WorldCatalogAccess.Get(entities).Rules.Sowing.StageSeconds, clock.GetSingleton<C3SimulationClock>().TicksPerSecond);
            growth.LastReplenishmentTick = tick;
            resource.HitPoints = mature ? C3WorldCatalogAccess.Get(entities).Rules.FieldHitPoints : 0;
            resource.Available = mature ? (byte)1 : (byte)0;
            entities.SetComponentData(entity, growth);
            entities.SetComponentData(entity, resource);
            Mark<C3FieldGrowthReplication>(entities, entity);
            Mark<C3SurfaceResourceReplication>(entities, entity);
        }

        // A site at this progress, its hit points where building them would
        // be; at 1 complete, as the construction system completes one. A
        // finished building taken back to a site stops its research and
        // production and no longer counts as built; not a mine with workers in it.
        private static void SetProgress(EntityManager entities, Entity entity, float progress, ulong tick)
        {
            C3ConstructionSite site = entities.GetComponentData<C3ConstructionSite>(entity);
            bool complete = site.Status == C3ConstructionStatus.Complete;
            if (complete && progress < 1f && entities.HasBuffer<C3MineOccupant>(entity) &&
                entities.GetBuffer<C3MineOccupant>(entity).Length != 0) return;
            C3Health health = Health(entities, entity);
            if (progress >= 1f)
            {
                site.Status = C3ConstructionStatus.Complete;
                site.Progress = 1f;
                site.VisualStage = 3;
                health.CurrentHitPoints = health.MaximumHitPoints;
                if (!complete)
                {
                    C3MillSeedRequest.Enqueue(entities, entity);
                    C3EconomyAuthority.CompletedBuilding(entities, entity, tick);
                }
                site.RepairProgress = 0f;
                site.ActiveBuilderCount = 0;
                entities.SetComponentData(entity, site);
                entities.SetComponentData(entity, health);
            }
            else
            {
                if (complete)
                {
                    C3EconomyAuthority.UncompletedBuilding(entities, entity, tick);
                    entities.World.GetExistingSystemManaged<C3ResearchSystem>()?.CancelHost(entity, tick);
                    entities.World.GetExistingSystemManaged<C3ProductionSystem>()?.CancelHost(entity, tick);
                }
                entities.SetComponentData(entity, health);
                C3ConstructionSites.Unfinish(entities, entity, progress);
            }
            Mark<C3CombatReplication>(entities, entity);
            Mark<C3ConstructionReplication>(entities, entity);
            entities.World.GetExistingSystemManaged<C3Replication.C3ServerReplicationSystem>()?.PublishConstructionNow();
        }

        // A building's own research level: its first steps applied, each
        // adding what its research adds. Not while it researches, nor a mine
        // below the workers already in it.
        private static void SetHostLevel(EntityManager entities, WorldBootstrap bootstrap, Entity entity, int level, ulong tick)
        {
            if (entities.HasComponent<C3ResearchWorking>(entity) && entities.IsComponentEnabled<C3ResearchWorking>(entity))
                return;
            if (!C3ResearchHosts.SetLevel(entities, entity, bootstrap.Catalogs.Research, level)) return;
            Mark<C3ConstructionReplication>(entities, entity);
            // The owner's economy carries the host's level to the replicas.
            if (entities.HasComponent<WorldEntityOwner>(entity) && C3EconomyAuthority.TryGetPlayer(entities,
                    entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value, out Entity player, out _))
            {
                C3EconomyAuthority.MarkDirty(entities, player, tick);
                // Paused, the economy's replication waits for a tick: send it now.
                entities.World.GetExistingSystemManaged<C3Replication.C3ServerEconomyReplicationSystem>()?.Update();
            }
            entities.World.GetExistingSystemManaged<C3Replication.C3ServerReplicationSystem>()?.PublishConstructionNow();
        }

        private static bool Site(EntityManager entities, Entity entity) =>
            entities.HasComponent<C3ConstructionSite>(entity) && !entities.HasComponent<C3WallPiece>(entity);

        // Its health with the requests still queued on it applied; without
        // keep, those requests are taken, as the health system takes them.
        private static C3Health Health(EntityManager entities, Entity entity, bool keep = false)
        {
            C3Health health = entities.GetComponentData<C3Health>(entity);
            if (!entities.HasBuffer<C3HealthRequest>(entity)) return health;
            DynamicBuffer<C3HealthRequest> requests = entities.GetBuffer<C3HealthRequest>(entity);
            health = health.ApplyRequests(requests);
            if (!keep) requests.Clear();
            return health;
        }

        private static void Mark<T>(EntityManager entities, Entity entity) where T : unmanaged, IComponentData, IEnableableComponent
        {
            if (entities.HasComponent<T>(entity)) entities.SetComponentEnabled<T>(entity, true);
        }
    }
}
