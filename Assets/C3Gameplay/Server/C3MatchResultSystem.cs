// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using Unity.Collections;
using Unity.Entities;

namespace C3Gameplay
{
    // The only writer of C3PlayerMatchState: the original's existence check,
    // surrender and the last-team check. It reads the player counters, never
    // scans entities per tick: a player is checked every eight seconds, and
    // only a player that is out has its objects listed, once per pass.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3ServerSettleSystemGroup))]
    public partial class C3MatchResultSystem : SystemBase, IC3SnapshotSection
    {
        // A player is checked every 4x the rules' existence check interval
        // while it exists and 12x after, plus 1/8 s per player index.
        private const float AliveChecks = 4f;
        private const float OutChecks = 12f;
        private const float CheckSecondsPerIndex = 0.125f;
        // The original's farmused at or above this keeps a player in whatever
        // it is made of.
        private const int SafePopulation = 100;

        private readonly List<C3PlayerResultEntry> results = new();
        private EntityQuery players;
        private EntityQuery objects;
        private EntityQuery mines;
        private EntityQuery eliminationRules;
        private EntityQuery visionTeams;
        private bool decided;

        // Every player's result, in slot order.
        public IReadOnlyList<C3PlayerResultEntry> Results => results;
        public bool IsFinished => decided;

        // Raised in the update that changed a result.
        public event Action? ResultsChanged;

        protected override void OnCreate()
        {
            players = GetEntityQuery(ComponentType.ReadWrite<C3PlayerMatchState>(),
                ComponentType.ReadOnly<C3PlayerResourceLedger>());
            objects = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityOwner, C3LifeState, C3NationUnitIndex>()
                .WithNone<C3Interior>()
                .Build(this);
            mines = GetEntityQuery(ComponentType.ReadOnly<WorldEntityOwner>(), ComponentType.ReadOnly<C3MineOccupant>());
            eliminationRules = GetEntityQuery(ComponentType.ReadOnly<C3EliminationRule>());
            visionTeams = GetEntityQuery(ComponentType.ReadOnly<C3VisionTeam>());
            RequireForUpdate(players);
        }

        // The results list is republished from the restored players.
        public string SnapshotSection => "match-results";

        public void WriteSnapshot(C3SnapshotWriter writer) =>
            writer.Row("state", new SavedState { Decided = decided ? (byte)1 : (byte)0 });

        [C3SnapshotRow("match-results-state")]
        private struct SavedState
        {
            public byte Decided;
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            decided = reader.Row<SavedState>("state").Decided != 0;
            using NativeArray<Entity> entities = players.ToEntityArray(Allocator.Temp);
            Publish(entities);
        }

        // Every player in again and the match undecided, as before a match
        // was played on the world.
        public void ClearOutcome()
        {
            decided = false;
            using NativeArray<Entity> entities = players.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                EntityManager.SetComponentData(entity, new C3PlayerMatchState());
                if (EntityManager.HasComponent<C3SurrenderRequest>(entity))
                    EntityManager.SetComponentEnabled<C3SurrenderRequest>(entity, false);
            }
            if (entities.Length > 0)
                foreach (C3PlayerEconomyState economy in C3PlayerEconomies.Of(EntityManager).All)
                    economy.Statistics.ClearFinished();
            Publish(entities);
        }

        protected override void OnUpdate()
        {
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            bool elimination = !eliminationRules.IsEmpty;
            C3EliminationRule rule = elimination ? eliminationRules.GetSingleton<C3EliminationRule>() : default;
            bool anyUnitKeepsAlive = rule.AnyUnitKeepsAlive;
            bool changed = false;
            using NativeArray<Entity> entities = players.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                C3PlayerMatchState state = EntityManager.GetComponentData<C3PlayerMatchState>(entity);
                C3PlayerEconomyState economy = C3PlayerEconomies.Of(EntityManager).Get(EntityManager, entity);
                bool surrender = EntityManager.IsComponentEnabled<C3SurrenderRequest>(entity);
                if (surrender)
                {
                    EntityManager.SetComponentEnabled<C3SurrenderRequest>(entity, false);
                    if (state.Result == C3PlayerResult.Playing)
                    {
                        state.Result = C3PlayerResult.Surrendered;
                        state.Out = true;
                        state.OutTickPlusOne = clock.Tick + 1;
                        state.Left = true;
                        state.NextCheckTick = clock.Tick;
                        changed = true;
                    }
                }

                if (clock.Tick >= state.NextCheckTick)
                {
                    if (!state.Out && elimination && !decided && !Exists(economy, catalogs, anyUnitKeepsAlive))
                    {
                        state.Result = C3PlayerResult.Defeated;
                        state.Out = true;
                        state.OutTickPlusOne = clock.Tick + 1;
                        changed = true;
                    }

                    // C3LifeSystem has run this tick: the deaths are the next tick's.
                    if (state.Out && economy.TotalObjects > 0)
                    {
                        KillPass(economy.PlayerSlot, catalogs, clock.Tick + 1);
                    }

                    float seconds = (state.Out && !state.Left ? OutChecks : AliveChecks) * catalogs.Rules.PlayerCheckSeconds +
                        CheckSecondsPerIndex * (economy.PlayerSlot - 1);
                    state.NextCheckTick = clock.Tick + (ulong)Math.Ceiling(seconds * clock.TicksPerSecond);
                }

                EntityManager.SetComponentData(entity, state);
            }

            if (!decided && rule.TimeLimitEndTick > 0 && clock.Tick >= rule.TimeLimitEndTick)
            {
                DecideAtLimit(entities, rule.Victory, clock.Tick);
                changed = true;
            }

            // A fresh match's first update publishes every player playing, so
            // a client sees its country playing before any result decides it,
            // and a joiner's first results are never empty.
            bool unpublished = results.Count == 0 && entities.Length > 0;
            if (!changed && !unpublished)
            {
                return;
            }

            if (changed && !decided)
            {
                CheckEndGame(entities);
            }

            Publish(entities);
            ResultsChanged?.Invoke();
        }

        // A player with 1..99 non-building objects lives on only with a
        // peasant or a completed town centre; with none it is out.
        private static bool Exists(C3PlayerEconomyState economy, C3WorldCatalogs catalogs, bool anyUnitKeepsAlive)
        {
            if (anyUnitKeepsAlive)
            {
                foreach (C3NationUnitId id in economy.CountedDefinitions)
                    if (economy.Count(id).Completed > 0 &&
                        catalogs.NationUnits.TryGet(id, out C3NationUnit definition) && !definition.Definition.Building)
                        return true;
                return false;
            }
            int population = economy.Population;
            if (population >= SafePopulation) return true;
            if (population == 0) return false;
            foreach (C3NationUnitId id in economy.CountedDefinitions)
            {
                if (economy.Count(id).Completed == 0 ||
                    !catalogs.NationUnits.TryGet(id, out C3NationUnit definition)) continue;
                if (!definition.Definition.Building && definition.Definition.Usage == C3ObjectUsage.Peasant ||
                    definition.Definition.Building && definition.Definition.Usage == C3ObjectUsage.Center)
                    return true;
            }

            return false;
        }

        // Once the players still in (not out, not left) are all of one
        // team, they win, and so does every member of that team that was
        // already out. A player without a team is a team of its own: the
        // fog groups (C3VisionTeam) are exactly these teams.
        private void CheckEndGame(NativeArray<Entity> entities)
        {
            HashSet<int> teams = new();
            HashSet<int> remaining = new();
            foreach (Entity entity in entities)
            {
                C3PlayerMatchState state = EntityManager.GetComponentData<C3PlayerMatchState>(entity);
                int team = TeamOf(EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot);
                teams.Add(team);
                if (!state.Out) remaining.Add(team);
            }

            if (teams.Count < 2 || remaining.Count > 1)
            {
                return;
            }

            decided = true;
            foreach (int winner in remaining) Decide(entities, winner);
        }

        // At the time limit the team with the most territory or score wins if
        // it still has units, the first of equals; every other player still
        // playing loses. Territory counts each completed mine with 5 workers
        // inside as 1, with 10 as 2.
        private void DecideAtLimit(NativeArray<Entity> entities, C3VictoryRule victory, ulong tick)
        {
            Dictionary<uint, long> territory = new();
            using (NativeArray<Entity> all = mines.ToEntityArray(Allocator.Temp))
                foreach (Entity mine in all)
                {
                    uint owner = EntityManager.GetComponentData<WorldEntityOwner>(mine).SlotId.Value;
                    int inside = EntityManager.GetBuffer<C3MineOccupant>(mine, true).Length;
                    if (inside < 5 || !C3MineAuthority.IsCompletedBoundMine(EntityManager, mine, owner)) continue;
                    territory[owner] = territory.GetValueOrDefault(owner) + (inside >= 10 ? 2 : 1);
                }

            List<(uint Slot, Entity Entity)> bySlot = new();
            foreach (Entity entity in entities)
                bySlot.Add((EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot, entity));
            bySlot.Sort((left, right) => left.Slot.CompareTo(right.Slot));
            List<int> order = new();
            Dictionary<int, long> values = new();
            HashSet<int> armed = new();
            foreach ((uint slot, Entity entity) in bySlot)
            {
                int team = TeamOf(slot);
                if (!values.ContainsKey(team)) order.Add(team);
                C3PlayerEconomyState economy = C3PlayerEconomies.Of(EntityManager).Get(EntityManager, entity);
                values[team] = values.GetValueOrDefault(team) +
                    (victory == C3VictoryRule.Territory ? territory.GetValueOrDefault(slot) : economy.Score);
                if (!EntityManager.GetComponentData<C3PlayerMatchState>(entity).Out && economy.Population > 0)
                    armed.Add(team);
            }

            int? best = null;
            foreach (int team in order)
                if (armed.Contains(team) && (best == null || values[team] > values[best.Value]))
                    best = team;
            decided = true;
            if (best != null) Decide(entities, best.Value);
            foreach (Entity entity in entities)
            {
                C3PlayerMatchState state = EntityManager.GetComponentData<C3PlayerMatchState>(entity);
                if (state.Result != C3PlayerResult.Playing) continue;
                state.Result = C3PlayerResult.Defeated;
                state.OutTickPlusOne = tick + 1;
                EntityManager.SetComponentData(entity, state);
            }
        }

        // Ends the match for a scripted mission win or defeat.
        public void DeclareScriptedOutcome(PlayerSlotId subjectSlot, bool victory)
        {
            if (decided) return;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            using NativeArray<Entity> entities = players.ToEntityArray(Allocator.Temp);
            int subjectTeam = TeamOf(subjectSlot.Value);
            decided = true;
            foreach (Entity entity in entities)
            {
                uint slot = EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot;
                C3PlayerMatchState state = EntityManager.GetComponentData<C3PlayerMatchState>(entity);
                bool sameTeam = TeamOf(slot) == subjectTeam;
                bool won = victory ? sameTeam : !sameTeam;
                state.Result = won ? C3PlayerResult.Victorious : C3PlayerResult.Defeated;
                if (!won)
                {
                    state.Out = true;
                    if (state.OutTickPlusOne == 0) state.OutTickPlusOne = clock.Tick + 1;
                }
                EntityManager.SetComponentData(entity, state);
            }
            Publish(entities);
            ResultsChanged?.Invoke();
        }

        // Every member of the winning team wins, those already out too.
        private void Decide(NativeArray<Entity> entities, int winner)
        {
            foreach (Entity entity in entities)
            {
                uint slot = EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot;
                C3PlayerMatchState state = EntityManager.GetComponentData<C3PlayerMatchState>(entity);
                if (TeamOf(slot) != winner) continue;
                state.Result = C3PlayerResult.Victorious;
                EntityManager.SetComponentData(entity, state);
            }
        }

        private int TeamOf(uint slot)
        {
            foreach (C3VisionTeam group in EntityManager.GetBuffer<C3VisionTeam>(visionTeams.GetSingletonEntity(), true))
            {
                if (group.PlayerSlot == slot) return group.Team;
            }

            throw new InvalidOperationException($"Player {slot} has no team.");
        }

        private void Publish(NativeArray<Entity> entities)
        {
            results.Clear();
            foreach (Entity entity in entities)
            {
                results.Add(new C3PlayerResultEntry(
                    new PlayerSlotId(EntityManager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot),
                    EntityManager.GetComponentData<C3PlayerMatchState>(entity).Result));
            }

            results.Sort((left, right) => left.Slot.Value.CompareTo(right.Slot.Value));
        }

        // Each pass kills a batch of each kind, the last first; a completed
        // slow-death building only drops to its slow-death hit points.
        private void KillPass(uint slot, C3WorldCatalogs catalogs, ulong tick)
        {
            List<Entity> peasants = new(), warriors = new(), artillery = new(), mines = new(), buildings = new();
            using NativeArray<Entity> all = objects.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
            {
                if (!C3EntityDeletion.IsValidTarget(EntityManager, entity, slot)) continue;
                C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(entity);
                C3NationUnit definition = catalogs.NationUnits.DefinitionAt(index.BlobArrayIndex - 1);
                (definition.Definition.Building
                    ? definition.Definition.Usage == C3ObjectUsage.Mine ? mines : buildings
                    : definition.Definition.Usage == C3ObjectUsage.Peasant ? peasants
                    : definition.Definition.Artillery ? artillery : warriors).Add(entity);
            }

            Kill(peasants, Math.Max(100, peasants.Count / 6) + 1, slot, tick);
            Kill(warriors, Math.Max(100, warriors.Count / 6) + 1, slot, tick);
            Kill(artillery, Math.Max(100, artillery.Count / 6) + 1, slot, tick);
            Kill(mines, Math.Max(3, mines.Count / 4), slot, tick);
            Kill(buildings, Math.Max(7, buildings.Count / 5) + 1, slot, tick);
        }

        private void Kill(List<Entity> entities, int count, uint slot, ulong tick)
        {
            for (int index = entities.Count - 1; index >= 0 && entities.Count - index <= count; index--)
            {
                C3EntityDeletion.Apply(EntityManager, entities[index], slot, tick);
            }
        }
    }
}
