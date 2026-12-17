// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    // Wall rules that act on pieces after they are laid: gate conversion,
    // gate opening and the breach a destroyed piece leaves.
    internal static class C3WallAuthority
    {
        // A wall piece killed by a hit takes down every wall and gate within
        // the rules' breach radius of it, of any owner; no other wall may
        // stand within their gate neighbour radius of a gate's centre.
        public static float BreachRadius(EntityManager entities) =>
            C3WorldCatalogAccess.Get(entities).Rules.WallBreachRadius;

        private static float GateNeighborRadius(EntityManager entities) =>
            C3WorldCatalogAccess.Get(entities).Rules.GateNeighborRadius;

        // The two pieces a straight, completed piece needs on its line to
        // become a gate: same sprite, completed, and no other wall within
        // the gate neighbour radius of the centre. The original finds them in the laid cluster; a cell
        // walk finds the same pieces and also works for map walls.
        public static bool TryFindGate(EntityManager entities, Entity center,
            out Entity previous, out Entity next, out int gateSprite)
        {
            previous = next = Entity.Null;
            gateSprite = -1;
            if (!entities.HasComponent<C3WallPiece>(center) || entities.HasComponent<C3Gate>(center) ||
                !IsCompleteAlive(entities, center))
            {
                return false;
            }

            int sprite = entities.GetComponentData<C3WallPiece>(center).Sprite;
            C3NationUnitId wall = C3WorldCatalogAccess.IdOf(entities, center);
            gateSprite = C3WallLayout.GateSprite(sprite);
            if (gateSprite < 0) return false;
            float2 position = entities.GetComponentData<LocalTransform>(center).Position.xz;
            int2 cell = C3WallLayout.WallCellAt(position);
            int2 step = C3WallLayout.StraightDelta(sprite);
            int nearby = 0;
            float neighborRadius = GateNeighborRadius(entities);
            using EntityQuery pieces = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3WallPiece>(), ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<C3LifeState>(), ComponentType.ReadOnly<C3NationUnitIndex>());
            using NativeArray<Entity> candidates = pieces.ToEntityArray(Allocator.Temp);
            foreach (Entity candidate in candidates)
            {
                if (!entities.GetComponentData<C3LifeState>(candidate).IsAlive) continue;
                float2 candidatePosition = entities.GetComponentData<LocalTransform>(candidate).Position.xz;
                if (math.distance(candidatePosition, position) >= neighborRadius) continue;
                nearby++;
                int2 candidateCell = C3WallLayout.WallCellAt(candidatePosition);
                if (!candidateCell.Equals(cell - step) && !candidateCell.Equals(cell + step)) continue;
                if (entities.GetComponentData<C3WallPiece>(candidate).Sprite != sprite ||
                    !C3WorldCatalogAccess.IdOf(entities, candidate).Equals(wall) ||
                    !IsCompleteAlive(entities, candidate))
                {
                    continue;
                }

                if (candidateCell.Equals(cell - step)) previous = candidate;
                else next = candidate;
            }

            return nearby == 3 && previous != Entity.Null && next != Entity.Null;
        }

        // The piece and its two neighbours give way to the gate object, built
        // at the centre for the gate's own price. The gate is complete at
        // once: a wall object with an individual upgrade gets its full HP.
        public static bool TryConvertToGate(EntityManager entities, Entity center, ulong tick, out ulong gateId)
        {
            gateId = 0;
            if (!TryFindGate(entities, center, out Entity previous, out Entity next, out int gateSprite))
                return false;
            uint owner = entities.GetComponentData<WorldEntityOwner>(center).SlotId.Value;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entities);
            C3NationUnitId wallId = C3WorldCatalogAccess.IdOf(entities, center);
            if (!catalogs.Construction.TryGetDefinition(wallId, out C3ConstructionDefinition? wall) ||
                wall.Wall == null ||
                !C3EconomyAuthority.TryGetPlayer(entities, owner, out Entity playerEntity, out var player) ||
                !catalogs.NationUnits.TryGet(wall.Wall.Gate, out C3NationUnit gate))
            {
                return false;
            }

            List<C3ResourceCost> price = new(6);
            C3EconomyRules.CurrentPrice(player, catalogs, gate.Id, price);
            C3PlayerResourceLedger ledger = entities.GetComponentData<C3PlayerResourceLedger>(playerEntity);
            if (!ledger.CanAfford(price)) return false;
            ledger.Debit(price);
            foreach (C3ResourceCost cost in price)
                player.Statistics.ChangeResource(C3ResourceStatistic.Buildings, cost.Kind, cost.Amount);
            entities.SetComponentData(playerEntity, ledger);
            C3EconomyAuthority.MarkResourcesDirty(entities, playerEntity, tick);

            LocalTransform transform = entities.GetComponentData<LocalTransform>(center);
            foreach (Entity removed in new[] { previous, center, next })
                C3EntityDeletion.QueueRemoval(entities, removed, tick);

            C3WallPieceDefinition piece = wall.Wall.Piece(gateSprite);
            WorldEntityId gateEntityId = C3ObjectSpawner.AllocateId(entities);
            gateId = gateEntityId.Value;
            Entity site = C3ConstructionSites.Spawn(entities, gateEntityId, gate.Id, piece.ContentKey, gate.Definition.BuildTimeSeconds,
                piece.Footprint, piece.Priority, null, piece, transform.Position.xz, transform.Position.y,
                0, owner);
            entities.AddComponent<C3Gate>(site);
            // A gate has no construction stages, so the client draws it in
            // the entity's own orientation, as it draws map gates; give it
            // the object's default roll the way a map record carries it.
            float roll = math.radians(-piece.RollAngle);
            LocalTransform pose = entities.GetComponentData<LocalTransform>(site);
            pose.Rotation = quaternion.RotateY(-math.atan2(math.cos(roll), math.sin(roll)));
            entities.SetComponentData(site, pose);
            C3ConstructionSite construction = entities.GetComponentData<C3ConstructionSite>(site);
            construction.Progress = 1f;
            construction.VisualStage = 3;
            construction.Status = C3ConstructionStatus.Complete;
            entities.SetComponentData(site, construction);
            C3Health health = entities.GetComponentData<C3Health>(site);
            health.CurrentHitPoints = health.MaximumHitPoints;
            entities.SetComponentData(site, health);
            C3EconomyAuthority.Created(entities, site, playerEntity, player, catalogs.NationUnits, tick);
            return true;
        }

        // Gate buttons set the visual state; open clears the door cells and
        // closed draws them back, for everybody.
        public static void SetGateOpen(EntityManager entities, Entity gate, bool open, ulong tick)
        {
            if (!entities.HasComponent<C3Gate>(gate) ||
                entities.GetComponentData<C3Gate>(gate).Open == open)
            {
                return;
            }

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entities);
            C3NationUnitId wallId = C3WorldCatalogAccess.IdOf(entities, gate);
            int sprite = entities.GetComponentData<C3WallPiece>(gate).Sprite;
            C3WallPieceDefinition? piece = null;
            foreach (C3ConstructionDefinition definition in catalogs.Construction.Definitions)
            {
                if (definition.Wall != null && definition.Wall.Gate.Equals(wallId))
                {
                    piece = definition.Wall.Piece(sprite);
                    break;
                }
            }

            if (piece == null) return;
            IReadOnlyList<int2> footprint = open ? piece.OpenFootprint : piece.Footprint;
            if (footprint.Count == 0)
            {
                C3NavigationObstacleCommands.Remove(entities, gate);
            }
            else if (entities.HasComponent<C3NavigationObstacle>(gate))
            {
                C3NavigationObstacleCommands.Update(entities, gate, piece.Priority, footprint);
            }
            else
            {
                C3NavigationObstacleCommands.Stamp(entities, gate, piece.Priority, footprint,
                    entities.GetComponentData<WorldEntityIdentity>(gate).Id.Value);
            }

            entities.SetComponentData(gate, new C3Gate { Open = open });
            entities.SetComponentEnabled<C3ConstructionReplication>(gate, true);
        }

        // A piece already given way to another gate this tick still lives
        // until C3LifeSystem; its pending death rules it out.
        private static bool IsCompleteAlive(EntityManager entities, Entity entity) =>
            entities.GetComponentData<C3LifeState>(entity).IsAlive &&
            (!entities.HasBuffer<C3LifeRequest>(entity) || entities.GetBuffer<C3LifeRequest>(entity, true).IsEmpty) &&
            entities.HasComponent<C3ConstructionSite>(entity) &&
            entities.GetComponentData<C3ConstructionSite>(entity).Status == C3ConstructionStatus.Complete;
    }
}
