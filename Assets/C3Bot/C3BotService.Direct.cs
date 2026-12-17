// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using C3Perception;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Debug = UnityEngine.Debug;

namespace C3Bot
{
    // The bot API's server side: the brief a think reads and the drain
    // that admits what it sent, on the main thread between ticks. This is
    // the server's command path; it takes shaped commands with their
    // numbers and reports refusals as events, as a client's would.
    internal sealed partial class C3BotService
    {
        private readonly List<C3EconomyCommandResult> replies = new();
        private NativeList<C3PerceptionResource> found;
        private readonly EntityQuery production;
        private readonly EntityQuery navigation;
        private readonly EntityQuery terrains;
        private readonly List<(int Order, ulong Squad)> squadsMet = new();

        // A seat's brief for the turn's think.
        public C3BotBrief Brief(C3LuaBot bot, ulong turn, C3PerceptionIndex? index, C3BotBrief? last,
            C3BotDefinitions definitions)
        {
            EntityManager entities = world.EntityManager;
            C3SimulationClock clock = clocks.GetSingleton<C3SimulationClock>();
            C3BotBrief brief = new() { Tick = clock.Tick, Turn = turn, TicksPerSecond = clock.TicksPerSecond, Rules = Match() };
            bot.Access.Fill(brief);
            if (last != null)
                foreach ((uint slot, C3PlayerResult result) in brief.Results)
                    if (last.Results.TryGetValue(slot, out C3PlayerResult was) && was != result)
                        bot.PendingEvents.Add(new EventRow
                        {
                            Kind = C3BotEventKind.SlotResult, Tick = brief.Tick, Slot = (byte)slot, Other = (int)result
                        });
            foreach ((ulong ferry, (int shore, _)) in bot.Landings) brief.Bound[ferry] = shore;
            if (navigation.TryGetSingleton(out C3NavigationMap map)) brief.Navigation = map.Blob;
            if (terrains.TryGetSingleton(out C3CombatTerrain terrain)) brief.Terrain = terrain.Blob;

            C3PlayerEconomyState? economy = bot.Access.TryGetEconomy(out C3PlayerEconomyState? state) ? state : null;
            if (economy != null)
                foreach (KeyValuePair<C3NationUnitId, C3ObjectCounts> count in economy.ObjectCounts)
                    if (definitions.ByName.TryGetValue(C3BotNames.Of(count.Key), out int definition))
                        brief.Counts[definition] = new int3(count.Value.All, count.Value.Completed, 0);
            Queued(bot.Slot, brief);
            Squads(bot.Slot, brief);

            C3WorldCatalogs? catalogs = C3WorldCatalogAccess.TryGet(entities, out C3WorldCatalogs? loaded) ? loaded : null;
            if (index != null && index.TeamOfSlot[(int)bot.Slot] is var team and >= 0 && index.TryGetSection(team, out C3TeamSection section))
                foreach (C3OwnRun run in section.OwnRuns.Span)
                {
                    if (run.Slot != bot.Slot) continue;
                    for (int row = run.Start; row < run.Start + run.Count; row++)
                    {
                        OwnRow own = section.Own[row];
                        if (own.Progress >= 0) continue;
                        ulong host = (ulong)own.Id;
                        if (run.Class == (int)C3BotObjectClass.Peasant)
                        {
                            if (!brief.BuildMenus.ContainsKey(own.Definition))
                                brief.BuildMenus.Add(own.Definition, C3BotCatalogFacts.Options(bot.Access, entities, host, true, catalogs, economy));
                        }
                        else if (run.Class == (int)C3BotObjectClass.Building)
                        {
                            // Production alone can be shared by definition. A research menu also depends on this building.
                            if (!brief.Menus.TryGetValue(own.Definition, out HostOptions? menu) || menu.Research.Count != 0)
                            {
                                menu = C3BotCatalogFacts.Options(bot.Access, entities, host, false, catalogs, economy);
                                brief.Menus.TryAdd(own.Definition, menu);
                            }
                            if (menu.Options.Count != 0 || menu.Research.Count != 0) brief.HostMenus.Add(host, menu);
                        }
                    }
                }
            return brief;
        }

        // What the slot's hosts have queued, by product.
        private void Queued(uint slot, C3BotBrief brief)
        {
            EntityManager entities = world.EntityManager;
            entities.CompleteDependencyBeforeRO<C3ProductionOrder>();
            using NativeArray<Entity> hosts = production.ToEntityArray(Allocator.Temp);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entities);
            foreach (Entity host in hosts)
            {
                if (entities.GetComponentData<WorldEntityOwner>(host).SlotId.Value != slot) continue;
                DynamicBuffer<C3ProductionOrder> queue = entities.GetBuffer<C3ProductionOrder>(host, true);
                for (int index = 0; index < queue.Length; index++)
                {
                    C3ProductionOrder order = queue[index];
                    int definition = (int)order.Product.Value;
                    if (definition <= 0) continue;
                    int3 count = brief.Counts.TryGetValue(definition, out int3 had) ? had : default;
                    // A repeating order is one in the queue.
                    brief.Counts[definition] = count + new int3(0, 0, order.Amount > 0 ? order.Amount : 1);
                    brief.Queue.Add(new QueueRow
                    {
                        Host = entities.GetComponentData<WorldEntityIdentity>(host).Id.Value, Product = definition,
                        Amount = math.max(order.Amount, 0), Endless = order.Amount == -1,
                        Progress = index == 0 ? Progress(entities, catalogs, host, order) : -1
                    });
                }
            }
        }

        // The current item's progress as its host's panel shows it: a
        // field's none.
        private static float Progress(EntityManager entities, C3WorldCatalogs catalogs, Entity host, C3ProductionOrder order)
        {
            if (!catalogs.Production.TryGetMenu(C3WorldCatalogAccess.IdOf(entities, host), out IReadOnlyList<C3ProductionOption>? options))
                return 0;
            C3NationUnitId product = catalogs.NationUnits.DefinitionAt(order.Product).Id;
            foreach (C3ProductionOption option in options)
                if (option.Product.Equals(product))
                    return option.Kind == C3ProductionKind.Field ? 0 : math.saturate(order.ProgressSeconds / option.DurationSeconds);
            return 0;
        }

        // The slot's squads with their living members, in the order the
        // squads were first met.
        private void Squads(uint slot, C3BotBrief brief)
        {
            EntityManager entities = world.EntityManager;
            entities.CompleteDependencyBeforeRO<C3SquadRuntime>();
            C3FormationCatalog formations = C3WorldCatalogAccess.Get(entities).Formations;
            C3SquadSystem.SquadMembersIndex index = world.GetOrCreateSystemManaged<C3SquadSystem>().Members;
            squadsMet.Clear();
            for (int squad = 0; squad < index.Squads.Length; squad++)
            {
                if (index.Owners[squad] != slot) continue;
                ulong id = index.Squads[squad];
                NativeArray<Entity> members = index.Of(id);
                for (int member = 0; member < members.Length; member++)
                    if (Counts(members[member], id))
                    {
                        squadsMet.Add((index.OrderOf(id)[member], id));
                        break;
                    }
            }
            squadsMet.Sort();
            foreach ((int _, ulong id) in squadsMet)
            {
                SquadRow row = default;
                List<double> ids = new();
                foreach (Entity member in index.Of(id))
                {
                    if (!Counts(member, id)) continue;
                    if (ids.Count == 0)
                    {
                        C3SquadRuntime squad = entities.GetComponentData<C3SquadRuntime>(member);
                        row = new SquadRow
                        {
                            Id = squad.SquadId, Formation = squad.FormationDefinitionId, Standing = true,
                            Size = formations.TryGet(squad.FormationDefinitionId, out C3Formation formation) ? formation.UnitCount : 0,
                            Progress = squad.HoldProgress(Tick) / 255f
                        };
                    }
                    row.Members++;
                    row.Standing &= entities.HasComponent<C3CombatPolicy>(member) &&
                        (entities.GetComponentData<C3CombatPolicy>(member).Flags & C3CombatPolicyFlags.HoldGround) != 0;
                    ids.Add(entities.GetComponentData<WorldEntityIdentity>(member).Id.Value);
                }
                brief.Squads.Add(row);
                brief.SquadMembers.Add(ids);
            }

            // The index is the squad system's last update: a member may have
            // died or gone since.
            bool Counts(Entity member, ulong id) =>
                entities.Exists(member) && !entities.HasComponent<Disabled>(member) &&
                entities.GetComponentData<C3SquadRuntime>(member).SquadId == id &&
                entities.GetComponentData<WorldEntityOwner>(member).SlotId.Value == slot &&
                (!entities.HasComponent<C3LifeState>(member) || entities.GetComponentData<C3LifeState>(member).IsAlive);
        }

        // The economy replies to the seat's commands since the last call:
        // a refused one is an event of the next think.
        public void Replies(C3LuaBot bot)
        {
            replies.Clear();
            bot.Access.TakeReplies(replies);
            foreach (C3EconomyCommandResult reply in replies)
            {
                if (!bot.Requests.Remove(reply.RequestId, out double number) || reply.Reason == C3EconomyBlockReason.None) continue;
                bot.PendingEvents.Add(new EventRow
                {
                    Kind = C3BotEventKind.Refused, Tick = reply.Tick, Id = number, Slot = (byte)bot.Slot,
                    Reason = (byte)C3BotRefusal.Economy, Other = (int)reply.Reason, Extra = (int)reply.Placement
                });
            }

            // A request whose reply never came is not waited for forever.
            const int pending = 1024;
            if (bot.Requests.Count > pending) bot.Requests.Clear();
        }

        // Admits what a think sent, in its order, through the client's
        // admission path. A refusal is an event of the seat's next think;
        // every unit of the seat's a command named takes its number.
        public void Admit(C3LuaBot bot, C3BotOutbox outbox, C3TeamMemorySystem? memory,
            NativeHashMap<ulong, double2> lastCommands)
        {
            ulong tick = Tick;
            foreach (C3BotOrder order in outbox.Orders)
            {
                try
                {
                    if (order.Shore != 0)
                    {
                        Land(bot, order, lastCommands, tick);
                        continue;
                    }

                    if (order.Patch != 0)
                    {
                        if (!GatherAtPatch(bot, order, memory, lastCommands, tick)) Refuse(bot, order, tick, C3BotRefusal.UnknownPatch, 0);
                        continue;
                    }

                    if (Pointless(bot, order.Payload!) is { } why)
                    {
                        Refuse(bot, order, tick, why, 0);
                        continue;
                    }

                    Submit(bot, order, order.Payload!, lastCommands, tick);
                }
                catch (Exception error)
                {
                    Debug.LogException(error);
                    Refuse(bot, order, tick, C3BotRefusal.Internal, 0);
                }
            }
        }

        private void Submit(C3LuaBot bot, C3BotOrder order, object payload, NativeHashMap<ulong, double2> lastCommands, ulong tick)
        {
            if (!bot.Access.Submit(payload, out ulong requestId, out C3CommandRejectReason? rejection))
            {
                Refuse(bot, order, tick, C3BotRefusal.Admission, (int)(rejection ?? C3CommandRejectReason.Ineligible));
                return;
            }

            bot.Requests[requestId] = order.Number;
            foreach (ulong unit in order.Units)
                if (bot.Access.TryGetOwn(unit, out _)) lastCommands[unit] = new double2(order.Number, tick);
        }

        // Why an order at an object would do nothing, by what the team saw
        // at the turn's start; null when it may act. The server drops such
        // an order without a reply, so the seat is told here, and a target
        // the team did not see reads the same whether it exists or not.
        private static C3BotRefusal? Pointless(C3LuaBot bot, object payload)
        {
            (WorldEntityId[]? units, WorldEntityId target, C3CombatEntityCommandKind kind) = payload switch
            {
                C3AttackEntitiesCommand attack => (attack.EntityIds, attack.TargetEntityId, C3CombatEntityCommandKind.Attack),
                C3CombatEntitiesCommand combat when combat.TargetEntityId.IsValid => (combat.EntityIds, combat.TargetEntityId, combat.Kind),
                _ => (null, default, default)
            };
            C3PerceptionIndex? index = bot.Pinned;
            if (units == null || index == null || index.TeamOfSlot[(int)bot.Slot] is not (var team and >= 0) ||
                !index.TryGetSection(team, out C3TeamSection section))
                return null;
            return RefusalForTarget(section, units, target, kind, bot.Direct.Definitions);
        }

        internal static C3BotRefusal? RefusalForTarget(in C3TeamSection section, ReadOnlySpan<WorldEntityId> units,
            WorldEntityId target, C3CombatEntityCommandKind kind, C3BotDefinitions definitions)
        {
            int definition = 0;
            bool hostile = false, seen = false, hurt = false;
            float2 at = default;
            int last = -1;
            foreach (C3IdRow match in C3IdRow.Matching(section.OwnIds, target.Value))
            {
                ref readonly OwnRow row = ref section.Own[match.Row];
                if (match.Row <= last || row.Inside != 0) continue;
                last = match.Row;
                (seen, hurt, definition, at) = (true, row.Health < row.MaximumHealth, row.Definition, new float2(row.X, row.Z));
            }

            last = -1;
            foreach (C3IdRow match in C3IdRow.Matching(section.KnownIds, target.Value))
            {
                ref readonly SeenRow row = ref section.Known[match.Row];
                if (match.Row <= last || !row.Visible) continue;
                last = match.Row;
                (seen, hostile, hurt, definition, at) =
                    (true, row.Hostile, row.Health < row.MaximumHealth, row.Definition, new float2(row.X, row.Z));
            }

            if (!seen) return C3BotRefusal.NotInSight;
            if (kind is not (C3CombatEntityCommandKind.Attack or C3CombatEntityCommandKind.Capture)) return null;

            C3BotDefinitions.Definition[] facts = definitions.ByIndex;
            // A healer's attack may name a friend.
            bool healer = false, captors = true, reach = true;
            foreach (WorldEntityId unit in units)
            foreach (C3IdRow match in C3IdRow.Matching(section.OwnIds, unit.Value))
            {
                ref readonly OwnRow row = ref section.Own[match.Row];
                healer |= facts[row.Definition].Healer;
                captors &= facts[definition].Wall || facts[row.Definition].CanCapture && !facts[row.Definition].Building &&
                    facts[row.Definition].Medium != C3ObjectMedium.Water;
                reach &= math.distance(new float2(row.X, row.Z), at) < definitions.Rules.CaptureRadius;
            }

            if (kind == C3CombatEntityCommandKind.Attack) return hostile || healer && hurt ? null : C3BotRefusal.NotHostile;
            if (!hostile) return C3BotRefusal.NotHostile;
            // Whether the target takes a capture is left to the server: a
            // site of what is never captured finished still is.
            if (!captors) return C3BotRefusal.CannotCapture;
            return reach ? null : C3BotRefusal.OutOfReach;
        }

        private static void Refuse(C3LuaBot bot, C3BotOrder order, ulong tick, C3BotRefusal why, int other) =>
            bot.PendingEvents.Add(new EventRow
            {
                Kind = C3BotEventKind.Refused, Tick = tick, Id = order.Number, Slot = (byte)bot.Slot, Reason = (byte)why,
                Other = other
            });

        // Each crew member takes the nearest resource of the patch's kind in
        // the cells the team sees now, the least taken first; with none in
        // sight, the crew walks to where the patch was last seen.
        private bool GatherAtPatch(C3LuaBot bot, C3BotOrder order, C3TeamMemorySystem? memory,
            NativeHashMap<ulong, double2> lastCommands, ulong tick)
        {
            C3PerceptionIndex? index = bot.Pinned;
            if (memory == null || index == null || index.TeamOfSlot[(int)bot.Slot] is not (var team and >= 0) ||
                !index.TryGetSection(team, out C3TeamSection section))
                return false;
            PatchRow? patch = null;
            foreach (PatchRow row in section.Patches.Span)
                if (row.Id == order.Patch)
                    patch = row;
            if (patch is not { } known) return false;
            C3PerceptionGrid grid = index.Grid;
            int tile = (known.Id - 1) / C3PerceptionRules.ResourceKinds;
            int2 low = new int2(tile % grid.PatchColumns, tile / grid.PatchColumns) * C3PerceptionRules.PatchCells;
            int2 high = math.min(low + C3PerceptionRules.PatchCells - 1, new int2(grid.Columns - 1, grid.Rows - 1));
            if (!found.IsCreated) found = new NativeList<C3PerceptionResource>(Allocator.Persistent);
            memory.ResourcesIn(team, low, high, known.Kind, found);
            if (found.Length == 0)
            {
                Command walk = new() { Move = new MoveCommand { UnitIds = order.Units, To = new float2(known.X, known.Z), Queue = order.Queue } };
                C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(world.EntityManager);
                Submit(bot, order, Shape(walk, catalogs), lastCommands, tick);
                return true;
            }

            // Units to targets: each to its nearest, the less taken ones
            // first, so a crew spreads over the patch.
            Dictionary<ulong, List<ulong>> crews = new();
            int[] taken = new int[found.Length];
            float2 centre = new(known.X, known.Z);
            foreach (ulong unit in order.Units)
            {
                float2 from = TryPosition(unit, out float2 at) ? at : centre;
                int best = 0;
                float score = float.MaxValue;
                for (int candidate = 0; candidate < found.Length; candidate++)
                {
                    float distance = math.distance(from, new float2(found[candidate].X, found[candidate].Z)) + taken[candidate] * 8f;
                    if (distance >= score) continue;
                    score = distance;
                    best = candidate;
                }

                taken[best]++;
                if (!crews.TryGetValue(found[best].Id, out List<ulong>? crew)) crews.Add(found[best].Id, crew = new List<ulong>());
                crew.Add(unit);
            }

            C3WorldCatalogs shapes = C3WorldCatalogAccess.Get(world.EntityManager);
            foreach ((ulong target, List<ulong> crew) in crews)
            {
                Command gather = new() { Gather = new GatherCommand { UnitIds = crew.ToArray(), TargetId = target, Queue = order.Queue } };
                Submit(bot, new C3BotOrder { Number = order.Number, Units = crew.ToArray() }, Shape(gather, shapes), lastCommands, tick);
            }

            return true;
        }

        // A ferry this far from another's landing point does not take it.
        private const float LandingRoom = 8f;
        // Nothing the team knows of stands this near a landing point.
        private const float LandingClear = 3f;

        // Each ferry takes the shore's landing point nearest it that nothing
        // the team knows of stands on and that no other ferry of the seat is
        // moored at or bound for, and sails there to moor.
        private void Land(C3LuaBot bot, C3BotOrder order, NativeHashMap<ulong, double2> lastCommands, ulong tick)
        {
            C3PerceptionIndex? index = bot.Pinned;
            if (index == null || index.TeamOfSlot[(int)bot.Slot] is not (var team and >= 0) ||
                !index.TryGetSection(team, out C3TeamSection section))
            {
                Refuse(bot, order, tick, C3BotRefusal.Internal, 0);
                return;
            }

            // Forget the ferries that no longer sail to their landing.
            List<ulong> done = new();
            foreach ((ulong ferry, _) in bot.Landings)
                if (!TryPosition(ferry, out _) || !Sailing(ferry))
                    done.Add(ferry);
            foreach (ulong ferry in done) bot.Landings.Remove(ferry);

            C3PerceptionMap map = index.Map;
            int2[] pairs = map.Landings[order.Shore - 1];
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(world.EntityManager);
            foreach (ulong ferry in order.Units)
            {
                bot.Landings.Remove(ferry);
                float2 from = TryPosition(ferry, out float2 at) ? at : new float2(map.Shores[order.Shore - 1].MooringX, map.Shores[order.Shore - 1].MooringZ);
                float2? best = null;
                float nearest = float.MaxValue;
                foreach (int2 pair in pairs)
                {
                    float2 point = map.Grid.Centre(pair.x);
                    if (Taken(bot, section, map.Grid, point, ferry)) continue;
                    float distance = math.distancesq(from, point);
                    if (distance >= nearest) continue;
                    nearest = distance;
                    best = point;
                }

                if (best is not { } landing)
                {
                    Refuse(bot, new C3BotOrder { Number = order.Number, Units = new[] { ferry } }, tick, C3BotRefusal.NoLanding, 0);
                    continue;
                }

                bot.Landings[ferry] = (order.Shore, landing);
                Command move = new() { Move = new MoveCommand { UnitIds = new[] { ferry }, To = landing } };
                Submit(bot, new C3BotOrder { Number = order.Number, Units = new[] { ferry } }, Shape(move, catalogs), lastCommands, tick);
            }
        }

        private bool Sailing(ulong ferry) =>
            world.GetExistingSystemManaged<C3AuthorityCommandExecutionSystem>() is { } index && index.TryGetIndexedEntity(ferry, out Entity entity) &&
            world.EntityManager.HasBuffer<C3UnitOrder>(entity) && world.EntityManager.GetBuffer<C3UnitOrder>(entity).Length > 0;

        // A landing point something known stands on, or another ferry of the
        // seat is moored at or bound for.
        private static bool Taken(C3LuaBot bot, in C3TeamSection section, C3PerceptionGrid grid, float2 point, ulong ferry)
        {
            foreach ((ulong other, (_, float2 bound)) in bot.Landings)
                if (other != ferry && math.distance(bound, point) < LandingRoom)
                    return true;
            C3CellRows own = grid.RowsNear(section.OwnCells, point, LandingRoom + LandingClear);
            while (own.Next(out int first, out int end))
            for (int index = first; index < end; index++)
            {
                ref readonly OwnRow row = ref section.Own[section.OwnCellRows[index]];
                if ((ulong)row.Id == ferry || row.Inside != 0) continue;
                float distance = math.distance(point, new float2(row.X, row.Z));
                if (row.Ferry == C3BotFerryState.Moored && distance < LandingRoom + LandingClear) return true;
                if (row.Ferry == C3BotFerryState.None && distance < LandingClear) return true;
            }

            C3CellRows known = grid.RowsNear(section.KnownCells, point, LandingClear);
            while (known.Next(out int first, out int end))
            for (int index = first; index < end; index++)
            {
                ref readonly SeenRow row = ref section.Known[index];
                if (row.Visible && math.distance(point, new float2(row.X, row.Z)) < LandingClear) return true;
            }
            return false;
        }

        private bool TryPosition(ulong id, out float2 position)
        {
            position = default;
            C3AuthorityCommandExecutionSystem? index = world.GetExistingSystemManaged<C3AuthorityCommandExecutionSystem>();
            if (index == null || !index.TryGetIndexedEntity(id, out Entity entity) ||
                !world.EntityManager.HasComponent<Unity.Transforms.LocalTransform>(entity))
                return false;
            position = world.EntityManager.GetComponentData<Unity.Transforms.LocalTransform>(entity).Position.xz;
            return true;
        }

        partial void DisposeDirect()
        {
            if (found.IsCreated) found.Dispose();
            navigation.Dispose();
            terrains.Dispose();
            production.Dispose();
        }
    }
}
