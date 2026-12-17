// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using System.Collections.Generic;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    internal struct C3ScheduledResearchCommand : IComponentData
    {
        public uint PlayerSlot;
        public C3ResearchCommandKind Kind;
        public ulong HostId;
        public C3ResearchIndex Research;
    }

    internal static class C3ResearchHosts
    {
        // A host's own research at level: its first steps applied, each
        // adding what its research adds: a mine's workers, a tower's fire
        // rate, a ferry's load. False, changing nothing, when the mine would
        // hold fewer than the workers already in it.
        internal static bool SetLevel(EntityManager entities, Entity host, C3ResearchCatalog catalog, int level)
        {
            IReadOnlyList<C3Research> steps = C3EconomyRules.HostLevels(catalog, C3WorldCatalogAccess.IdOf(entities, host));
            level = math.clamp(level, 0, steps.Count);
            int capacity = 0, attackRate = 0, transport = 0;
            for (int step = 0; step < level; step++)
                switch (steps[step].Effect)
                {
                    case C3ResearchEffect.MineCapacity mineCapacity: capacity += mineCapacity.Amount; break;
                    case C3ResearchEffect.AttackRate rate: attackRate += rate.Percent; break;
                    case C3ResearchEffect.Transport added: transport += added.Amount; break;
                }
            if (entities.HasComponent<C3MineRuntime>(host))
            {
                C3MineRuntime mine = entities.GetComponentData<C3MineRuntime>(host);
                int occupants = entities.HasBuffer<C3MineOccupant>(host) ? entities.GetBuffer<C3MineOccupant>(host).Length : 0;
                if (mine.BaseCapacity + capacity < occupants) return false;
                mine.AdditionalCapacity = capacity;
                entities.SetComponentData(host, mine);
            }
            if (!entities.HasComponent<C3ResearchHostState>(host))
            {
                entities.AddComponentData(host, new C3ResearchHostState());
                entities.AddComponent<C3ResearchWorking>(host);
                entities.SetComponentEnabled<C3ResearchWorking>(host, false);
            }
            C3ResearchHostState state = entities.GetComponentData<C3ResearchHostState>(host);
            state.IndividualLevel = level;
            state.AttackRatePercent = attackRate;
            state.AddedTransport = transport;
            entities.SetComponentData(host, state);
            return true;
        }
    }

    internal static class C3AuthorityResearchIngress
    {
        public static bool TryEnqueue(EntityManager entities, uint player,
            C3ResearchCommand command, ulong tick, ref C3AuthorityCommandSequence sequence, C3ReplyAddress reply = default)
        {
            if (command.Hosts.Length == 0 || !command.Research.IsValid ||
                command.Kind is not (C3ResearchCommandKind.Start or C3ResearchCommandKind.Cancel) ||
                sequence.Next > ulong.MaxValue - (ulong)command.Hosts.Length) return false;
            C3ResearchIndex research = C3WorldCatalogAccess.Get(entities).Match.ResearchIndexOrNone(command.Research);
            foreach (WorldEntityId host in command.Hosts)
            {
                C3ScheduledCommands.Enqueue(
                    entities,
                    tick,
                    ref sequence,
                    C3AuthorityCommandKind.Research,
                    new C3ScheduledResearchCommand
                    {
                        PlayerSlot = player, HostId = host.Value, Research = research, Kind = command.Kind
                    }, reply: reply);
            }
            return true;
        }
    }

    // A job-readable mirror of every player's C3DefinitionResearch, keyed by
    // owner slot and definition. The economy state is the source; C3ResearchSystem
    // alone writes the mirror, resyncing a player whenever the state's
    // DefinitionResearchRevision moves.
    public struct C3ResearchStatsTable : IComponentData
    {
        public NativeParallelHashMap<ulong, C3DefinitionResearch> Stats;

        public static C3DefinitionResearch Get(in NativeParallelHashMap<ulong, C3DefinitionResearch> stats,
            uint playerSlot, C3NationUnitIndex definition) =>
            stats.IsCreated && stats.TryGetValue(Key(playerSlot, definition), out C3DefinitionResearch value)
                ? value : C3DefinitionResearch.None;

        public static ulong Key(uint playerSlot, C3NationUnitIndex definition) =>
            (ulong)playerSlot << 32 | definition.Value;
    }

    // A research the player's start option gives it completed, which the
    // research system grants on its first update and then drops (Grant).
    // Saved: a save taken before that update keeps it.
    internal struct C3StartingResearchRequest : IBufferElementData
    {
        public C3ResearchIndex Research;
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(C3AuthorityCommandExecutionSystem))]
    [UpdateBefore(typeof(C3ProductionSystem))]
    public partial class C3ResearchSystem : SystemBase
    {
        private EntityQuery working;
        private EntityQuery healthTargets;
        private EntityQuery speedTargets;
        private EntityQuery players;
        private EntityQuery starting;
        private NativeParallelHashMap<ulong, C3DefinitionResearch> stats;
        private readonly Dictionary<uint, int> syncedRevisions = new();

        protected override void OnCreate()
        {
            players = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            starting = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>(),
                ComponentType.ReadOnly<C3StartingResearchRequest>());
            working = GetEntityQuery(ComponentType.ReadOnly<C3ResearchWorking>(),
                ComponentType.ReadWrite<C3ResearchHostState>(), ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<C3LifeState>(), ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>());
            healthTargets = GetEntityQuery(ComponentType.ReadOnly<C3Health>(),
                ComponentType.ReadWrite<C3HealthRequest>(),
                ComponentType.ReadOnly<C3NationUnitIndex>(),
                ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<C3LifeState>());
            speedTargets = GetEntityQuery(typeof(C3UnitLocomotion), typeof(C3NationUnitIndex),
                typeof(WorldEntityOwner), typeof(C3LifeState));
            RequireForUpdate<C3SimulationClock>();
            RequireForUpdate<C3GameplayEventQueue>();
            stats = new NativeParallelHashMap<ulong, C3DefinitionResearch>(64, Allocator.Persistent);
            EntityManager.CreateSingleton(new C3ResearchStatsTable { Stats = stats }, "C3 Research Stats");
        }

        protected override void OnDestroy()
        {
            stats.Dispose();
        }

        internal C3EconomyBlockReason Apply(C3ScheduledResearchCommand command, Entity host, ulong tick)
        {
            // A unit hosts its own individual upgrades (ferry.1).
            if (host == Entity.Null || !EntityManager.HasComponent<WorldEntityOwner>(host) ||
                EntityManager.GetComponentData<WorldEntityOwner>(host).SlotId.Value != command.PlayerSlot ||
                !EntityManager.HasComponent<C3Unit>(host) &&
                (!EntityManager.HasComponent<C3ConstructionSite>(host) ||
                 EntityManager.GetComponentData<C3ConstructionSite>(host).Status != C3ConstructionStatus.Complete) ||
                !EntityManager.GetComponentData<C3LifeState>(host).IsAlive)
                return C3EconomyBlockReason.Disabled;

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            if (!catalogs.Research.TryGet(catalogs.Match.ResearchOrNone(command.Research), out var research) ||
                !C3EconomyAuthority.TryGetPlayer(EntityManager, command.PlayerSlot,
                    out Entity playerEntity, out var player)) return C3EconomyBlockReason.Disabled;
            var hostDefinition = C3WorldCatalogAccess.IdOf(EntityManager, host);
            bool hosted = false;
            foreach (var id in catalogs.Research.Menu(hostDefinition))
                if (id.Equals(research.Id)) { hosted = true; break; }
            if (!hosted) return C3EconomyBlockReason.Disabled;

            C3ResearchHostState state = EntityManager.HasComponent<C3ResearchHostState>(host)
                ? EntityManager.GetComponentData<C3ResearchHostState>(host) : default;
            if (command.Kind == C3ResearchCommandKind.Cancel)
            {
                if (state.IsWorking && state.Research.Equals(command.Research)) Cancel(host, state, tick);
                return C3EconomyBlockReason.None;
            }
            C3EconomyBlockReason reason = C3EconomyRules.ResearchAccess(player, catalogs.Research, research, state);
            if (reason != C3EconomyBlockReason.None) return reason;
            if (research.Effect is C3ResearchEffect.MineCapacity && !EntityManager.HasComponent<C3MineRuntime>(host) ||
                research.Effect is C3ResearchEffect.AttackRate && !EntityManager.HasComponent<C3CombatRuntime>(host))
                return C3EconomyBlockReason.UnsupportedResearch;
            if (research.Effect is C3ResearchEffect.BuildGate &&
                !C3WallAuthority.TryFindGate(EntityManager, host, out _, out _, out _))
                return C3EconomyBlockReason.Disabled;
            var ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(playerEntity);
            if (!ledger.CanAfford(research.Costs)) return C3EconomyBlockReason.InsufficientResources;

            state.Research = catalogs.Match.ResearchIndexOrNone(research.Id);
            state.PaidByPlayerSlot = command.PlayerSlot;
            state.PaidCategory = EntityManager.HasComponent<C3MineRuntime>(host) ?
                C3ResourceStatistic.MineUpgrades : C3ResourceStatistic.Upgrades;
            state.StartedTick = tick;
            state.FinishTick = checked(tick + (ulong)Math.Max(1,
                Math.Ceiling(research.DurationSeconds * SystemAPI.GetSingleton<C3SimulationClock>().TicksPerSecond)));
            if (!EntityManager.HasComponent<C3ResearchHostState>(host))
            {
                EntityManager.AddComponent<C3ResearchHostState>(host);
                EntityManager.AddComponent<C3ResearchWorking>(host);
            }
            EntityManager.SetComponentData(host, state);
            EntityManager.SetComponentEnabled<C3ResearchWorking>(host, true);
            ledger.Debit(research.Costs);
            foreach (C3ResourceCost cost in research.Costs)
                player.Statistics.ChangeResource(state.PaidCategory, cost.Kind, cost.Amount);
            EntityManager.SetComponentData(playerEntity, ledger);
            C3EconomyAuthority.MarkResourcesDirty(EntityManager, playerEntity, tick);
            if (research.Scope == C3ResearchScope.PlayerCountry)
                player.SetResearch(research.Id, new C3PlayerResearchStatus(C3ResearchAvailability.Available, command.HostId));
            C3EconomyAuthority.MarkDirty(EntityManager, playerEntity, tick);
            return C3EconomyBlockReason.None;
        }

        protected override void OnUpdate()
        {
            if (!starting.IsEmpty) GrantStarting();
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            using NativeArray<Entity> hosts = working.ToEntityArray(Allocator.Temp);
            foreach (Entity host in hosts)
            {
                var state = EntityManager.GetComponentData<C3ResearchHostState>(host);
                if (!EntityManager.GetComponentData<C3LifeState>(host).IsAlive ||
                    EntityManager.GetComponentData<WorldEntityOwner>(host).SlotId.Value != state.PaidByPlayerSlot)
                    Cancel(host, state, tick);
                else if (tick >= state.FinishTick) Complete(host, state, tick);
            }
            SyncStats();
        }

        private void SyncStats()
        {
            using NativeArray<Entity> entities = players.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (!C3PlayerEconomies.Of(EntityManager).TryGet(EntityManager, entity, out C3PlayerEconomyState? player))
                    continue;
                if (syncedRevisions.GetValueOrDefault(player.PlayerSlot) == player.DefinitionResearchRevision)
                    continue;
                // Combat jobs read the table; none may run while it changes.
                EntityManager.CompleteAllTrackedJobs();
                C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
                // The editor rebuilds a player's research from scratch (SetCompleted).
                using (NativeArray<ulong> keys = stats.GetKeyArray(Allocator.Temp))
                    foreach (ulong key in keys)
                        if (key >> 32 == player.PlayerSlot) stats.Remove(key);
                foreach (var (target, research) in player.DefinitionResearchChanges)
                {
                    if (!catalogs.NationUnits.TryResolve(target, out C3NationUnitIndex index, out _))
                        throw new InvalidOperationException($"Research target {target} has no definition.");
                    stats[C3ResearchStatsTable.Key(player.PlayerSlot, index)] = research;
                }
                syncedRevisions[player.PlayerSlot] = player.DefinitionResearchRevision;
            }
        }

        internal void CancelHost(Entity host, ulong tick)
        {
            if (!EntityManager.HasComponent<C3ResearchHostState>(host)) return;
            var state = EntityManager.GetComponentData<C3ResearchHostState>(host);
            if (state.IsWorking) Cancel(host, state, tick);
        }

        private void Cancel(Entity host, C3ResearchHostState state, ulong tick)
        {
            if (!C3EconomyAuthority.TryGetPlayer(EntityManager, state.PaidByPlayerSlot,
                    out Entity playerEntity, out var player))
                throw new InvalidOperationException("Research payer disappeared.");
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            if (!catalogs.Research.TryGet(catalogs.Match.ResearchOrNone(state.Research), out var research))
                throw new InvalidOperationException("Active research disappeared from catalog.");
            var ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(playerEntity);
            foreach (C3ResourceCost cost in research.Costs)
            {
                ledger.Credit(cost.Kind, cost.Amount);
                player.Statistics.ChangeResource(state.PaidCategory, cost.Kind, -cost.Amount);
            }
            EntityManager.SetComponentData(playerEntity, ledger);
            C3EconomyAuthority.MarkResourcesDirty(EntityManager, playerEntity, tick);
            if (research.Scope == C3ResearchScope.PlayerCountry)
                player.SetResearch(research.Id, new C3PlayerResearchStatus(C3ResearchAvailability.Available));
            EndWork(host, state, playerEntity, tick);
        }

        private void Complete(Entity host, C3ResearchHostState state, ulong tick)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            if (!catalogs.Research.TryGet(catalogs.Match.ResearchOrNone(state.Research), out var research) ||
                !C3EconomyAuthority.TryGetPlayer(EntityManager, state.PaidByPlayerSlot,
                    out Entity playerEntity, out var player))
                throw new InvalidOperationException("Research completion has no definition or payer.");
            // A neighbour's gate took a piece this one needed: it refunds
            // rather than completing for nothing.
            if (research.Effect is C3ResearchEffect.BuildGate &&
                !C3WallAuthority.TryFindGate(EntityManager, host, out _, out _, out _))
            {
                Cancel(host, state, tick);
                return;
            }
            player.Statistics.RecordUpgrade(research.Id, C3WorldCatalogAccess.IdOf(EntityManager, host), tick,
                catalogs.Research.Centuries.Contains(research.Id));
            ulong hostId = EntityManager.GetComponentData<WorldEntityIdentity>(host).Id.Value;
            ulong subjectId = hostId;
            ulong replacedId = 0;
            if (C3EconomyRules.Grantable(research)) ApplyEffect(player, catalogs, research);
            ApplyPlayerEffects(state.PaidByPlayerSlot, player, research);
            switch (research.Effect)
            {
                case C3ResearchEffect.Access:
                case C3ResearchEffect.ResourceEfficiency:
                case C3ResearchEffect.FieldLife:
                case C3ResearchEffect.Geology:
                    break;
                case C3ResearchEffect.MineCapacity capacity:
                    var mine = EntityManager.GetComponentData<C3MineRuntime>(host);
                    mine.AdditionalCapacity = checked(mine.AdditionalCapacity + capacity.Amount);
                    EntityManager.SetComponentData(host, mine);
                    EntityManager.SetComponentEnabled<C3ConstructionReplication>(host, true);
                    break;
                case C3ResearchEffect.AttackRate rate:
                    state.AttackRatePercent = checked(state.AttackRatePercent + rate.Percent);
                    break;
                case C3ResearchEffect.Transport transport:
                    state.AddedTransport = checked(state.AddedTransport + transport.Amount);
                    break;
                case C3ResearchEffect.DefinitionStats:
                case C3ResearchEffect.LifePercent:
                case C3ResearchEffect.Shield:
                case C3ResearchEffect.Healing:
                    break;
                case C3ResearchEffect.BuildGate:
                    // The gate is a new object; the piece that paid is gone
                    // before replication, so the completion names the gate and
                    // the piece it replaced.
                    if (C3WallAuthority.TryConvertToGate(EntityManager, host, tick, out ulong gateId))
                    {
                        subjectId = gateId;
                        replacedId = hostId;
                    }
                    break;
                case C3ResearchEffect.Balloon:
                    // The academy launches a balloon.
                    C3BalloonLaunch.Launch(EntityManager, host, state.PaidByPlayerSlot, tick);
                    break;
                default:
                    throw new InvalidOperationException($"Accepted unsupported research {research.Id}.");
            }
            if (research.Scope == C3ResearchScope.PlayerCountry)
            {
                player.SetResearch(research.Id, new C3PlayerResearchStatus(C3ResearchAvailability.Completed));
            }
            else state.IndividualLevel++;
            Activate(player, catalogs.Research, research.Id);
            EntityManager.GetBuffer<C3GameplayEvent>(
                SystemAPI.GetSingletonEntity<C3GameplayEventQueue>()).Add(
                new C3GameplayEvent
                {
                    Tick = tick,
                    Kind = C3GameplayEventKind.ResearchCompleted,
                    EntityId = subjectId,
                    OtherEntityId = replacedId,
                    Position = EntityManager.GetComponentData<LocalTransform>(
                        host).Position,
                    OwnerSlot = state.PaidByPlayerSlot,
                    Research = C3WorldCatalogAccess.Get(EntityManager).Match.ResearchIndexOrNone(research.Id)
                });
            EndWork(host, state, playerEntity, tick);
        }

        private void ApplyPlayerEffects(uint slot, C3PlayerEconomyState player, C3Research research)
        {
            switch (research.Effect)
            {
                case C3ResearchEffect.DefinitionStats definitionStats:
                    if (definitionStats.Stat == C3DefinitionStat.Speed)
                    {
                        C3UnitSystem movement = World.GetExistingSystemManaged<C3UnitSystem>();
                        // The original applies each owned definition's current factor,
                        // including definitions changed by an earlier speed research.
                        // Existing units take it now, before production spawns new ones.
                        using var units = speedTargets.ToEntityArray(Allocator.Temp);
                        foreach (Entity unit in units)
                        {
                            if (!EntityManager.GetComponentData<C3LifeState>(unit).IsAlive ||
                                EntityManager.GetComponentData<WorldEntityOwner>(unit).SlotId.Value != player.PlayerSlot)
                                continue;
                            C3NationUnitId target = C3WorldCatalogAccess.IdOf(EntityManager, unit);
                            C3DefinitionResearch changes = player.DefinitionResearch(target);
                            if (changes.SpeedFactor > 0f && changes.SpeedFactor != 1f)
                                movement.ApplySpeedFactor(unit, changes.SpeedFactor);
                        }
                    }
                    break;
                case C3ResearchEffect.LifePercent lifePercent:
                    QueueLifePercent(slot, lifePercent);
                    break;
                case C3ResearchEffect.Shield shield:
                    QueueShield(slot, shield);
                    break;
                case C3ResearchEffect.Healing healing:
                    QueueHealing(slot, healing);
                    break;
                case C3ResearchEffect.Balloon:
                    RevealFog(slot);
                    break;
            }
        }

        // The research a completed one makes available.
        private static void Activate(C3PlayerEconomyState player, C3ResearchCatalog catalog, C3ResearchId completed)
        {
            foreach (var next in catalog.ActivatedBy(completed))
            {
                if (!catalog.TryGet(next, out var nextDefinition))
                    throw new InvalidOperationException($"Unresolved activation {next}.");
                // A rule lock still hides it, and a continued match may lift the lock.
                // A research linked to itself repeats, like the heals that repair
                // ships and artillery.
                var status = player.ResearchState(nextDefinition);
                if (status.Availability == C3ResearchAvailability.Locked || next.Equals(completed))
                    player.SetResearch(next, new C3PlayerResearchStatus(C3ResearchAvailability.Available));
            }
        }

        // The side's editable research completed (SetCompleted).
        internal C3ResearchId[] Completed(uint slot)
        {
            var completed = new List<C3ResearchId>();
            if (!C3PlayerEconomies.Of(EntityManager).TryGet(slot, out C3PlayerEconomyState? player)) return completed.ToArray();
            C3ResearchCatalog catalog = C3WorldCatalogAccess.Get(EntityManager).Research;
            foreach ((C3ResearchId id, C3PlayerResearchStatus status) in player.ResearchChanges)
                if (status.Availability == C3ResearchAvailability.Completed && catalog.TryGet(id, out C3Research? research) &&
                    C3EconomyRules.Grantable(research)) completed.Add(id);
            return completed.ToArray();
        }

        // What an editable research gives the economy; the living objects
        // follow from it apart (Complete, SetCompleted).
        private static void ApplyEffect(C3PlayerEconomyState player, C3WorldCatalogs catalogs, C3Research research)
        {
            switch (research.Effect)
            {
                case C3ResearchEffect.Access access:
                    foreach (var id in access.EnabledObjects) player.EnableObject(id);
                    break;
                case C3ResearchEffect.ResourceEfficiency efficiency:
                    player.AddResourceEfficiency(research.Id.NationSid.ToString(), efficiency.Kind,
                        checked((int)math.round(efficiency.Amount)), catalogs.Research.ResearchEfficiencyDefaultPercent);
                    break;
                case C3ResearchEffect.FieldLife fieldLife:
                    player.AddFieldLife(checked((int)math.round(fieldLife.Amount)));
                    break;
                case C3ResearchEffect.Geology:
                    player.EnableGeology();
                    break;
                case C3ResearchEffect.DefinitionStats definitionStats:
                    foreach (C3NationUnitId target in definitionStats.TargetDefinitions)
                    {
                        if (!catalogs.NationUnits.TryGet(target, out C3NationUnit definition))
                            throw new InvalidOperationException($"Research target {target} has no definition.");
                        C3DefinitionResearch stats = player.DefinitionResearch(target);
                        definitionStats.Apply(ref stats, definition);
                        player.SetDefinitionResearch(target, stats);
                    }
                    break;
                case C3ResearchEffect.LifePercent lifePercent:
                    foreach (C3NationUnitId target in lifePercent.TargetDefinitions)
                    {
                        if (!catalogs.NationUnits.TryGet(target, out C3NationUnit definition))
                            throw new InvalidOperationException($"Research target {target} has no definition.");
                        player.SetHealthModifier(target, player.HealthModifier(target).WithLife(definition, lifePercent.Amount));
                    }
                    break;
                case C3ResearchEffect.Shield shield:
                    foreach (C3NationUnitId target in shield.TargetDefinitions)
                        player.SetHealthModifier(target,
                            player.HealthModifier(target).WithShield(checked((int)math.round(shield.Amount))));
                    break;
            }
        }

        private void GrantStarting()
        {
            using NativeArray<Entity> entities = starting.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                DynamicBuffer<C3StartingResearchRequest> requests = EntityManager.GetBuffer<C3StartingResearchRequest>(entity);
                C3MatchCatalog match = C3WorldCatalogAccess.Get(EntityManager).Match;
                var research = new C3ResearchId[requests.Length];
                for (int index = 0; index < research.Length; index++) research[index] = match.ResearchOrNone(requests[index].Research);
                uint slot = EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot;
                EntityManager.RemoveComponent<C3StartingResearchRequest>(entity);
                Grant(slot, research);
            }
        }

        // Completes a country's research at once, as a host finishing it would,
        // and leaves the locks the match put on its production and research.
        // A host already working on it stops with a refund, so its effects
        // apply once. A host's own research takes no instant completion.
        public bool CompleteInstantly(uint slot, C3ResearchId id)
        {
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            if (!catalogs.Research.TryGet(id, out C3Research? research) || research.Scope != C3ResearchScope.PlayerCountry) return false;
            if (!C3EconomyAuthority.TryGetPlayer(EntityManager, slot, out Entity playerEntity, out var player)) return false;
            if (player.ResearchState(research).Availability == C3ResearchAvailability.Completed) return false;
            var index = catalogs.Match.ResearchIndexOrNone(research.Id);
            using (NativeArray<Entity> hosts = working.ToEntityArray(Allocator.Temp))
                foreach (Entity host in hosts)
                {
                    var state = EntityManager.GetComponentData<C3ResearchHostState>(host);
                    if (state.PaidByPlayerSlot == slot && state.Research.Equals(index)) Cancel(host, state, tick);
                }

            if (C3EconomyRules.Grantable(research)) ApplyEffect(player, catalogs, research);
            ApplyPlayerEffects(slot, player, research);

            player.SetResearch(research.Id, new C3PlayerResearchStatus(C3ResearchAvailability.Completed));
            Activate(player, catalogs.Research, research.Id);
            C3EconomyAuthority.MarkDirty(EntityManager, playerEntity, tick);
            return true;
        }

        // Completes research for the side on top of what it has completed,
        // as the editor's toggles do (SetCompleted).
        internal void Grant(uint slot, IReadOnlyCollection<C3ResearchId> research)
        {
            if (research.Count == 0) return;
            SetCompleted(slot, Completed(slot).Union(research).ToArray());
        }

        // The side's editable research completed is exactly completed (the
        // editor's research toggles): what research gave is rebuilt from that
        // set under the match's rules, prerequisites first, and the side's
        // living objects take the hit points, shields and speed it now gives.
        internal void SetCompleted(uint slot, IReadOnlyCollection<C3ResearchId> completed)
        {
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            EntityManager.CompleteAllTrackedJobs();
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3ResearchCatalog catalog = catalogs.Research;
            if (!C3EconomyAuthority.TryGetPlayer(EntityManager, slot, out Entity playerEntity, out var player)) return;
            player.ResetResearch(id => !catalog.TryGet(id, out C3Research? research) || !C3EconomyRules.Grantable(research) ||
                player.ResearchChanges[id].HostId != 0);
            C3EconomyRules.ApplyRules(player, catalogs, SystemAPI.GetSingleton<C3MatchRuleSet>().Rules);
            var pending = new List<C3Research>();
            foreach (C3ResearchId id in completed)
                if (catalog.TryGet(id, out C3Research? research) && C3EconomyRules.Grantable(research)) pending.Add(research);
            var done = new HashSet<C3ResearchId>();
            bool Ready(C3Research research) => research.Prerequisites.All(prerequisite =>
                prerequisite is not C3Prerequisite.CompletedResearch needed || done.Contains(needed.Research) ||
                !pending.Exists(other => other.Id.Equals(needed.Research)));
            while (pending.Count > 0)
            {
                // A cycle, which the catalog should not hold, applies in its order.
                int index = Math.Max(0, pending.FindIndex(Ready));
                C3Research research = pending[index];
                pending.RemoveAt(index);
                ApplyEffect(player, catalogs, research);
                player.SetResearch(research.Id, new C3PlayerResearchStatus(C3ResearchAvailability.Completed));
                Activate(player, catalog, research.Id);
                done.Add(research.Id);
            }
            using (NativeArray<Entity> entities = healthTargets.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    if (EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != slot ||
                        !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive)
                        continue;
                    C3NationUnit definition = catalogs.NationUnits.DefinitionAt(
                        EntityManager.GetComponentData<C3NationUnitIndex>(entity));
                    C3ResearchHealthModifier modifier = player.HealthModifier(definition.Id);
                    C3Health health = EntityManager.GetComponentData<C3Health>(entity);
                    int maximum = modifier.MaximumHitPoints(definition);
                    health.CurrentHitPoints = health.MaximumHitPoints > 0
                        ? math.max(1, checked((int)math.round(health.CurrentHitPoints / (float)health.MaximumHitPoints * maximum)))
                        : maximum;
                    health.MaximumHitPoints = maximum;
                    health.CurrentShield = modifier.ShieldOf(definition);
                    EntityManager.SetComponentData(entity, health);
                    // The replicas see it as an Inspector edit (C3ObjectEditAuthority.Fields).
                    using (NativeArray<ComponentType> types = EntityManager.GetComponentTypes(entity))
                        foreach (ComponentType type in types)
                            if (type.IsEnableable && TypeManager.GetType(type.TypeIndex)?.Name.EndsWith("Replication") == true)
                                EntityManager.SetComponentEnabled(entity, type, true);
                    if (definition.Definition.UnitMotion is not { } motion ||
                        !EntityManager.HasComponent<C3UnitLocomotion>(entity)) continue;
                    C3UnitLocomotion speed = motion.Resolve(player.DefinitionResearch(definition.Id).SpeedFactor);
                    C3UnitLocomotion locomotion = EntityManager.GetComponentData<C3UnitLocomotion>(entity);
                    locomotion.MoveSpeed = speed.MoveSpeed;
                    locomotion.TurnSpeedRadians = speed.TurnSpeedRadians;
                    EntityManager.SetComponentData(entity, locomotion);
                }
            }
            C3EconomyAuthority.MarkDirty(EntityManager, playerEntity, tick);
            SyncStats();
        }

        private void EndWork(Entity host, C3ResearchHostState state, Entity player, ulong tick)
        {
            state.Research = default;
            state.StartedTick = state.FinishTick = 0;
            state.PaidByPlayerSlot = 0;
            state.PaidCategory = C3ResourceStatistic.None;
            EntityManager.SetComponentData(host, state);
            EntityManager.SetComponentEnabled<C3ResearchWorking>(host, false);
            C3MillSeedRequest.Enqueue(EntityManager, host);
            C3EconomyAuthority.MarkDirty(EntityManager, player, tick);
            uint owner = EntityManager.GetComponentData<WorldEntityOwner>(host).SlotId.Value;
            if (owner != EntityManager.GetComponentData<C3PlayerResourceLedger>(player).PlayerSlot &&
                C3EconomyAuthority.TryGetPlayer(EntityManager, owner, out Entity newPlayer, out _))
                C3EconomyAuthority.MarkDirty(EntityManager, newPlayer, tick);
        }

        // The side's standing objects are raised as its maximum is
        // (C3ResearchHealthModifier.Raised), so one at the side's maximum
        // matches an object made after the research, and one a mission or
        // the editor raised past it keeps its lead.
        private void QueueLifePercent(uint playerSlot,
            C3ResearchEffect.LifePercent effect)
        {
            using NativeArray<Entity> entities = healthTargets.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (!IsTarget(entity, playerSlot, effect.TargetDefinitions)) continue;
                DynamicBuffer<C3HealthRequest> requests = EntityManager.GetBuffer<C3HealthRequest>(entity);
                C3Health health = EntityManager.GetComponentData<C3Health>(entity)
                    .ApplyRequests(requests);
                if (health.MaximumHitPoints <= 0) continue;
                int maximumHitPoints = math.max(1, C3ResearchHealthModifier.Raised(health.MaximumHitPoints, effect.Amount));
                requests.Add(new C3HealthRequest
                {
                    CurrentHitPoints = C3ResearchHealthModifier.Raised(health.CurrentHitPoints, effect.Amount),
                    DeltaMaximumHitPoints = checked(maximumHitPoints - health.MaximumHitPoints),
                    IsAbsolute = 1
                });
            }
        }

        // The original gives the researcher a balloon and lifts the fog for it
        // and for every viewer that is not its enemy: its fog group.
        private void RevealFog(uint playerSlot)
        {
            DynamicBuffer<C3VisionTeam> teams = SystemAPI.GetSingletonBuffer<C3VisionTeam>();
            for (int index = 0; index < teams.Length; index++)
            {
                if (teams[index].PlayerSlot != playerSlot) continue;
                C3VisionTeam team = teams[index];
                team.Revealed = true;
                teams[index] = team;
                return;
            }
            throw new InvalidOperationException($"Player {playerSlot} has no fog group.");
        }

        private void QueueShield(uint playerSlot, C3ResearchEffect.Shield effect)
        {
            int deltaShield = checked((int)math.round(effect.Amount));
            using NativeArray<Entity> entities = healthTargets.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (!IsTarget(entity, playerSlot, effect.TargetDefinitions)) continue;
                EntityManager.GetBuffer<C3HealthRequest>(entity).Add(new C3HealthRequest
                {
                    DeltaShield = deltaShield
                });
            }
        }

        private void QueueHealing(uint playerSlot, C3ResearchEffect.Healing effect)
        {
            using NativeArray<Entity> entities = healthTargets.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (!IsTarget(entity, playerSlot, effect.TargetDefinitions)) continue;
                DynamicBuffer<C3HealthRequest> requests = EntityManager.GetBuffer<C3HealthRequest>(entity);
                C3Health health = EntityManager.GetComponentData<C3Health>(entity)
                    .ApplyRequests(requests);
                if (health.CurrentHitPoints >= health.MaximumHitPoints) continue;
                requests.Add(new C3HealthRequest
                {
                    DeltaHitPoints = checked((int)math.round(
                        health.MaximumHitPoints * effect.Amount / 100f))
                });
            }
        }

        private bool IsTarget(Entity entity, uint playerSlot,
            IReadOnlyList<C3NationUnitId> targetDefinitions)
        {
            if (!EntityManager.GetComponentData<C3LifeState>(entity).IsAlive ||
                EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != playerSlot)
            {
                return false;
            }

            C3NationUnitId definition = C3WorldCatalogAccess.IdOf(EntityManager, entity);
            foreach (C3NationUnitId target in targetDefinitions)
                if (target.Equals(definition)) return true;
            return false;
        }
    }
}
