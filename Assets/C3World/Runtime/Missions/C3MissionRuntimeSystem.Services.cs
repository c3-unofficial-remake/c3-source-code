// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using C3Bot;
using C3Gameplay;
using C3Objects;
using C3Replication;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    // The world as a mission's progression reaches it: the living units by
    // explicit IDs, areas and slots. A call's answer reflects every effect
    // an earlier call of the same script call made.
    public sealed partial class C3MissionRuntimeSystem
    {
        private EntityQuery unitQuery;
        private EntityQuery ledgerQuery;
        private Dictionary<WorldEntityId, LivingUnit>? living;
        // Where the squads the mission forms answer; nobody reads them.
        private Entity commandReplies;
        private ulong requestId;

        internal readonly struct Area
        {
            public Area(float2 center, float2 size)
            {
                Center = center;
                Size = size;
            }

            public float2 Center { get; }
            public float2 Size { get; }

            public bool Contains(float2 position)
            {
                float2 half = Size * 0.5f;
                return math.all(position >= Center - half) && math.all(position <= Center + half);
            }
        }

        private readonly struct LivingUnit
        {
            public LivingUnit(Entity entity, PlayerSlotId owner, float2 position, bool building)
            {
                Entity = entity;
                Owner = owner;
                Position = position;
                Building = building;
            }

            public Entity Entity { get; }
            public PlayerSlotId Owner { get; }
            public float2 Position { get; }
            public bool Building { get; }
        }

        private void CreateQueries()
        {
            unitQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldEntityOwner, LocalTransform, C3LifeState, C3NationUnitIndex>()
                .Build(this);
            ledgerQuery = GetEntityQuery(ComponentType.ReadWrite<C3PlayerResourceLedger>());
        }

        // The living units, read once a script call and kept up to date by
        // the effects it makes.
        private Dictionary<WorldEntityId, LivingUnit> Living()
        {
            if (living != null) return living;
            living = new Dictionary<WorldEntityId, LivingUnit>();
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            using NativeArray<Entity> entities = unitQuery.ToEntityArray(Allocator.Temp);
            using NativeArray<WorldEntityIdentity> ids = unitQuery.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            using NativeArray<WorldEntityOwner> owners = unitQuery.ToComponentDataArray<WorldEntityOwner>(Allocator.Temp);
            using NativeArray<LocalTransform> transforms = unitQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using NativeArray<C3LifeState> lives = unitQuery.ToComponentDataArray<C3LifeState>(Allocator.Temp);
            using NativeArray<C3NationUnitIndex> definitions = unitQuery.ToComponentDataArray<C3NationUnitIndex>(Allocator.Temp);
            for (int index = 0; index < entities.Length; index++)
            {
                if (!lives[index].IsAlive) continue;
                living[ids[index].Id] = new LivingUnit(entities[index], owners[index].SlotId, transforms[index].Position.xz,
                    catalogs.NationUnits.DefinitionAt(definitions[index]).Definition.Building);
            }
            return living;
        }

        private void ForgetLiving() => living = null;

        private IEnumerable<(WorldEntityId Id, LivingUnit Unit)> Among(WorldEntityId[]? units)
        {
            Dictionary<WorldEntityId, LivingUnit> all = Living();
            if (units == null)
            {
                foreach (KeyValuePair<WorldEntityId, LivingUnit> pair in all) yield return (pair.Key, pair.Value);
                yield break;
            }
            foreach (WorldEntityId id in units)
                if (all.TryGetValue(id, out LivingUnit unit)) yield return (id, unit);
        }

        private bool Idle(Entity entity) => !EntityManager.HasComponent<C3UnitActivity>(entity) ||
            EntityManager.GetComponentData<C3UnitActivity>(entity).Kind == C3UnitActivityKind.Idle;

        internal int Count(WorldEntityId[]? units, Area? area, int[]? slots, bool buildings, bool acting)
        {
            int count = 0;
            foreach ((_, LivingUnit unit) in Among(units))
            {
                if (!buildings && unit.Building || area is { } zone && !zone.Contains(unit.Position) ||
                    slots != null && Array.IndexOf(slots, (int)unit.Owner.Value) < 0 || acting && Idle(unit.Entity)) continue;
                count++;
            }
            return count;
        }

        internal WorldEntityId[] Find(WorldEntityId[]? candidates, Area? area, int? slot, string? sid, C3ObjectUsage? usage, bool idle)
        {
            var found = new List<WorldEntityId>();
            foreach ((WorldEntityId id, LivingUnit unit) in Among(candidates))
            {
                if (slot is { } owner && unit.Owner.Value != (uint)owner || area is { } zone && !zone.Contains(unit.Position)) continue;
                if (!string.IsNullOrEmpty(sid) && !string.Equals(
                        C3WorldCatalogAccess.IdOf(EntityManager, unit.Entity).ObjectSid.ToString(), sid, StringComparison.OrdinalIgnoreCase)) continue;
                if (usage is { } use && C3WorldCatalogAccess.CountryUnitOf(EntityManager, unit.Entity).Definition.Usage != use) continue;
                if (idle && !Idle(unit.Entity)) continue;
                found.Add(id);
            }
            return found.ToArray();
        }

        internal Area? Bounds(WorldEntityId[] units, bool average, float radius)
        {
            float2 minimum = new(float.MaxValue), maximum = new(float.MinValue), sum = float2.zero;
            int count = 0;
            foreach ((_, LivingUnit unit) in Among(units))
            {
                minimum = math.min(minimum, unit.Position);
                maximum = math.max(maximum, unit.Position);
                sum += unit.Position;
                count++;
            }
            if (count == 0) return null;
            return average
                ? new Area(sum / count, new float2(math.max(radius * 2f, 1f)))
                : new Area((minimum + maximum) * 0.5f, maximum - minimum + radius * 2f);
        }

        internal uint[] Owners(WorldEntityId[] units)
        {
            Dictionary<WorldEntityId, LivingUnit> all = Living();
            return Array.ConvertAll(units, id => all.TryGetValue(id, out LivingUnit unit) ? unit.Owner.Value : 0u);
        }

        internal WorldEntityId[] Spawn(PlayerSlotId slot, string name, float2 center, int count, float facing)
        {
            count = Math.Min(count, C3Rules.ObjectCapacity(EntityManager));
            if (count <= 0) return Array.Empty<WorldEntityId>();
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3NationUnit definition = Definition(catalogs, name) ??
                throw new C3Lua.C3LuaException($"mission.spawn: no definition is named {name}.");
            // A square block, rows behind the front.
            float spacing = math.max(definition.Definition.BoundingRadius * 2.2f, 1.1f);
            int columns = math.max(1, (int)math.ceil(math.sqrt(count)));
            int rows = (count + columns - 1) / columns;
            float2 forward = new(math.sin(facing), math.cos(facing));
            float2 right = new(forward.y, -forward.x);
            var poses = new (float2 Position, float Facing)[count];
            for (int index = 0; index < count; index++)
            {
                float across = (index % columns - (columns - 1) * 0.5f) * spacing;
                float behind = (index / columns - (rows - 1) * 0.5f) * spacing;
                poses[index] = (center + right * across - forward * behind, facing);
            }
            WorldNavigationObstacle? obstacle = definition.Definition.Building
                ? C3CanonicalWorldImport.ImportNavigationObstacle(
                    ((C3ObjectCatalog)catalogs.Objects).ResolveBuildingNavigationMask(definition.Id.ObjectSid.ToString()))
                : null;
            Entity[] created = C3ObjectPlacementAuthority.Materialize(
                EntityManager, bootstrap!, definition, slot, poses,
                obstacle: obstacle);
            Dictionary<WorldEntityId, LivingUnit> all = Living();
            var ids = new WorldEntityId[created.Length];
            for (int index = 0; index < created.Length; index++)
            {
                ids[index] = EntityManager.GetComponentData<WorldEntityIdentity>(created[index]).Id;
                all[ids[index]] = new LivingUnit(created[index], slot,
                    EntityManager.GetComponentData<LocalTransform>(created[index]).Position.xz, definition.Definition.Building);
            }
            return ids;
        }

        // The country's object, or where the name has no country or that
        // country has none, the first country's object of that name.
        private static C3NationUnit? Definition(C3WorldCatalogs catalogs, string name)
        {
            int separator = name.IndexOf('/');
            if (separator < 0) return null;
            string sid = name[(separator + 1)..];
            if (separator > 0 && catalogs.NationUnits.TryGet(new C3NationUnitId(name[..separator], sid), out C3NationUnit? exact))
                return exact;
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                C3NationUnit candidate = catalogs.NationUnits.DefinitionAt(index);
                if (string.Equals(candidate.Id.ObjectSid.ToString(), sid, StringComparison.OrdinalIgnoreCase)) return candidate;
            }
            return null;
        }

        internal bool Defines(string name)
        {
            int separator = name.IndexOf('/');
            if (separator <= 0) return false;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            string country = name[..separator], item = name[(separator + 1)..];
            return catalogs.NationUnits.TryGet(new C3NationUnitId(country, item), out _) ||
                catalogs.Research.TryGet(new C3ResearchId(country, item), out _);
        }

        internal WorldEntityId? Shelter(Area area)
        {
            foreach ((WorldEntityId id, LivingUnit unit) in Among(null))
                if (area.Contains(unit.Position) &&
                    (EntityManager.HasComponent<C3MineRuntime>(unit.Entity) || EntityManager.HasComponent<C3Transport>(unit.Entity)))
                    return id;
            return null;
        }

        internal void Squad(WorldEntityId[] units, string formation, string country, string troop)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            int formationId = 0;
            for (int index = 0; index < catalogs.Formations.Count; index++)
                if (string.Equals(catalogs.Formations.DefinitionAt(index).Sid, formation, StringComparison.OrdinalIgnoreCase))
                {
                    formationId = catalogs.Formations.DefinitionAt(index).Id;
                    break;
                }
            if (formationId <= 0) return;
            foreach ((WorldEntityId id, LivingUnit unit) in Among(units))
            {
                C3NationUnit officer = C3WorldCatalogAccess.CountryUnitOf(EntityManager, unit.Entity);
                if (!catalogs.Formations.TryGetRecruitment(officer.Id.NationSid.ToString(), officer.Id.ObjectSid.ToString(), out _)) continue;
                C3NationUnitId troops = troop.Length == 0
                    ? default
                    : new C3NationUnitId(country.Length != 0 ? country : officer.Id.NationSid.ToString(), troop);
                Submit(unit.Owner, new C3AuthorityCommandReceiverSystem.SquadCreation(id.Value, formationId, troops));
            }
        }

        private void Submit(PlayerSlotId slot, object command)
        {
            if (commandReplies == Entity.Null || !EntityManager.Exists(commandReplies))
            {
                commandReplies = EntityManager.CreateEntity();
                EntityManager.AddBuffer<C3EconomyCommandResult>(commandReplies);
                EntityManager.SetName(commandReplies, "C3 Mission Command Replies");
            }
            World.GetExistingSystemManaged<C3AuthorityCommandReceiverSystem>()
                .SubmitForSlot(slot, command, commandReplies, ++requestId, out _);
        }

        internal WorldEntityId[] Destroy(WorldEntityId[] units)
        {
            ulong tick = Tick;
            var removed = new List<WorldEntityId>();
            foreach ((WorldEntityId id, LivingUnit unit) in Among(units).ToArray())
            {
                C3EntityDeletion.Destroy(EntityManager, unit.Entity, tick);
                removed.Add(id);
            }
            foreach (WorldEntityId id in removed) Living().Remove(id);
            return removed.ToArray();
        }

        internal void Transfer(WorldEntityId[] units, PlayerSlotId slot)
        {
            Dictionary<WorldEntityId, LivingUnit> all = Living();
            ulong tick = Tick;
            bool mines = false;
            foreach ((WorldEntityId id, LivingUnit unit) in Among(units).ToArray())
            {
                if (unit.Owner == slot ||
                    !C3EconomyAuthority.TransferOwnership(World, unit.Entity, slot.Value, tick, capture: false)) continue;
                all[id] = new LivingUnit(unit.Entity, slot, unit.Position, unit.Building);
                mines |= EntityManager.HasComponent<C3MineRuntime>(unit.Entity);
            }
            if (!mines) return;
            // A mine takes its workers inside along to a hostile owner.
            foreach ((WorldEntityId id, LivingUnit unit) in all.ToArray())
            {
                PlayerSlotId owner = EntityManager.GetComponentData<WorldEntityOwner>(unit.Entity).SlotId;
                if (owner != unit.Owner) all[id] = new LivingUnit(unit.Entity, owner, unit.Position, unit.Building);
            }
        }

        // Moves the living units by the offset at once, onto the ground there.
        internal void Shift(WorldEntityId[] units, float2 offset)
        {
            Dictionary<WorldEntityId, LivingUnit> all = Living();
            bool ground = SystemAPI.TryGetSingleton(out C3CombatTerrain terrain);
            foreach ((WorldEntityId id, LivingUnit unit) in Among(units).ToArray())
            {
                LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(unit.Entity);
                float2 to = transform.Position.xz + offset;
                float height = ground ? C3CombatMath.TerrainHeight(ref terrain.Blob.Value, to) : transform.Position.y;
                transform.Position = new float3(to.x, height, to.y);
                EntityManager.SetComponentData(unit.Entity, transform);
                all[id] = new LivingUnit(unit.Entity, unit.Owner, to, unit.Building);
            }
        }

        // An unplayable unit takes no orders from its player and no
        // targeting from anyone.
        // A replica takes its selectability from its spawn alone, so each
        // client that holds the unit is sent it anew, as a reload would.
        internal void SetPlayable(WorldEntityId[] units, bool playable)
        {
            var replication = World.GetExistingSystemManaged<C3ServerReplicationSystem>();
            foreach ((_, LivingUnit unit) in Among(units))
            {
                Entity entity = unit.Entity;
                if (EntityManager.HasComponent<WorldEntitySelectable>(entity) != playable) replication?.Respawn(entity);
                if (playable)
                {
                    if (!EntityManager.HasComponent<WorldEntitySelectable>(entity)) EntityManager.AddComponent<WorldEntitySelectable>(entity);
                    if (EntityManager.HasComponent<C3MissionUnplayable>(entity)) EntityManager.RemoveComponent<C3MissionUnplayable>(entity);
                }
                else
                {
                    if (EntityManager.HasComponent<WorldEntitySelectable>(entity)) EntityManager.RemoveComponent<WorldEntitySelectable>(entity);
                    if (!EntityManager.HasComponent<C3MissionUnplayable>(entity)) EntityManager.AddComponent<C3MissionUnplayable>(entity);
                }
            }
        }

        // A hidden unit stands as if inside nothing: unseen and untouched.
        internal void SetVisible(WorldEntityId[] units, bool visible)
        {
            foreach ((_, LivingUnit unit) in Among(units))
            {
                // A hidden unit is out of sight as one inside a host is: its
                // activity tells the clients to draw nothing of it.
                bool hidden = EntityManager.HasComponent<C3Interior>(unit.Entity);
                if (!visible && !hidden)
                {
                    EntityManager.AddComponentData(unit.Entity, new C3Interior { HostEntityId = 0 });
                    C3UnitActivityCommands.SetKind(EntityManager, unit.Entity, C3UnitActivityKind.Interior);
                }
                else if (visible && hidden && EntityManager.GetComponentData<C3Interior>(unit.Entity).HostEntityId == 0)
                {
                    EntityManager.RemoveComponent<C3Interior>(unit.Entity);
                    C3UnitActivityCommands.SetKind(EntityManager, unit.Entity, C3UnitActivityKind.Idle);
                }
            }
        }

        internal void SetResource(PlayerSlotId slot, C3ResourceKind kind, int amount)
        {
            using NativeArray<Entity> entities = ledgerQuery.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                C3PlayerResourceLedger ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(entity);
                if (ledger.PlayerSlot != slot.Value) continue;
                int next = math.max(0, amount);
                switch (kind)
                {
                    case C3ResourceKind.Food: ledger.Food = next; break;
                    case C3ResourceKind.Wood: ledger.Wood = next; break;
                    case C3ResourceKind.Stone: ledger.Stone = next; break;
                    case C3ResourceKind.Gold: ledger.Gold = next; break;
                    case C3ResourceKind.Iron: ledger.Iron = next; break;
                    case C3ResourceKind.Coal: ledger.Coal = next; break;
                    default: throw new C3Lua.C3LuaException($"mission.set_resource: no resource {kind}.");
                }
                ledger.Revision++;
                EntityManager.SetComponentData(entity, ledger);
                return;
            }
        }

        internal void Allow(PlayerSlotId slot, string name, bool allowed)
        {
            int separator = name.IndexOf('/');
            if (separator <= 0) throw new C3Lua.C3LuaException($"mission.allow: no definition is named {name}.");
            if (!C3EconomyAuthority.TryGetPlayer(EntityManager, slot.Value, out Entity player, out C3PlayerEconomyState economy)) return;
            var id = new C3NationUnitId(name[..separator], name[(separator + 1)..]);
            if (allowed ? economy.ReenableObject(id) : economy.DisableObject(id)) C3EconomyAuthority.MarkDirty(EntityManager, player, Tick);
        }

        internal void AllowResearch(PlayerSlotId slot, string name, bool allowed)
        {
            if (!C3EconomyAuthority.TryGetPlayer(EntityManager, slot.Value, out Entity player, out C3PlayerEconomyState economy)) return;
            C3ResearchId id = Research(name);
            if (allowed ? economy.EnableResearch(id) : economy.DisableResearch(id)) C3EconomyAuthority.MarkDirty(EntityManager, player, Tick);
        }

        internal void CompleteResearch(PlayerSlotId slot, string name) =>
            World.GetExistingSystemManaged<C3ResearchSystem>().CompleteInstantly(slot.Value, Research(name));

        private static C3ResearchId Research(string name)
        {
            int separator = name.IndexOf('/');
            return separator > 0
                ? new C3ResearchId(name[..separator], name[(separator + 1)..])
                : throw new C3Lua.C3LuaException($"mission: no research is named {name}.");
        }

        internal void Gather(WorldEntityId[] units, C3ResourceKind resource, float2 around)
        {
            foreach ((_, LivingUnit unit) in Among(units))
                C3OrderCommands.GatherSurface(EntityManager, unit.Entity, resource, around, C3OrderQueueMode.Replace, unit.Owner.Value);
        }

        internal void SetAiSeats(int[] slots, int difficulty)
        {
            if (players == null) return;
            C3BotSystem bots = World.GetExistingSystemManaged<C3BotSystem>();
            foreach (C3RosterCountry country in players.Roster.Countries)
            {
                if (country.Bot == null) continue;
                if (Array.IndexOf(slots, (int)country.Slot.Value) >= 0) bots.EnableMissionAi(country.Slot.Value, difficulty);
                else bots.Unseat(country.Slot.Value);
            }
        }

        internal void SetAi(PlayerSlotId slot, int? difficulty)
        {
            C3BotSystem bots = World.GetExistingSystemManaged<C3BotSystem>();
            if (difficulty is { } tier) bots.EnableMissionAi(slot.Value, tier);
            else bots.DisableMissionAi(slot.Value);
        }

        internal void DeclareOutcome(PlayerSlotId slot, bool victory) =>
            World.GetExistingSystemManaged<C3MatchResultSystem>().DeclareScriptedOutcome(slot, victory);

        internal void Reveal(PlayerSlotId slot, float2 center, float radius) =>
            World.GetExistingSystemManaged<C3VisionSystem>().AddMissionReveal(slot.Value, center, radius);

        internal void ResetReveals() => World.GetExistingSystemManaged<C3VisionSystem>().ClearMissionReveals();
    }
}
