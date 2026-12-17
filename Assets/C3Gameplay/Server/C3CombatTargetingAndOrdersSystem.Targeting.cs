// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3CombatDecisionSystem
    {
        // The scan cell size; the melee reach and the other combat values
        // are the gameplay data's (C3CombatRules).
        private const float ScanCellSize = 4f;
        // Wider searches sample cells at random instead.
        private const int MaximumScanCellRadius = 5;
        // The cells a long-range search samples.
        private const int LongRangeTries = 18;
        // The random start slot of a long-range cell offer, without counting
        // the cell first.
        private const int LongRangeStartSlots = 8;
        // How long a unit leaves a target it gave up for no way there, how
        // far that target moves before it counts as somewhere new, and how
        // often forgotten ones are cleared out.
        private const ulong FailedApproachMemoryTicks = 32 * 30;
        private const float FailedApproachTolerance = 1f;
        private const ulong FailedApproachPruneTicks = 32;

        // A unit and a target it gave up for no way there.
        private struct GivenUpPair : IEquatable<GivenUpPair>
        {
            public Entity Attacker;
            public ulong TargetId;

            public bool Equals(GivenUpPair other) => Attacker == other.Attacker && TargetId == other.TargetId;
            public override int GetHashCode() => Attacker.GetHashCode() * 397 ^ TargetId.GetHashCode();
        }

        // Where that target stood when the unit gave it up.
        private struct FailedApproach
        {
            public GivenUpPair Pair;
            public float2 TargetPosition;
            public ulong TopologyRevision;
            public ulong Tick;
        }

        // How many pairs the memory holds, and when it is next cleared out:
        // a search consults the memory only while it holds any.
        private struct FailedApproachState
        {
            public int Count;
            public ulong NextPruneTick;
        }

        // objprop.minattackradius: the smallest minimum range among the weapons.
        internal static float MinimumAttackRadius(ref C3GameplayDefinitionBlob definition)
        {
            float minimum = -1f;
            for (byte index = 0; index < definition.WeaponCount; index++)
            {
                float range = C3CombatDefinitions.WeaponAtPhysical(ref definition, index).Definition.Value.MinimumRange;
                if (minimum < 0f || range < minimum) minimum = range;
            }
            return minimum;
        }

        // The largest researched radiusmax among the weapons.
        internal static float MaximumWeaponRadius(ref C3GameplayDefinitionBlob definition,
            in C3DefinitionResearch research)
        {
            float radius = 0f;
            for (byte index = 0; index < definition.WeaponCount; index++)
            {
                ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAtPhysical(ref definition, index);
                radius = math.max(radius, weapon.Definition.Value.MaximumRange * research.Weapon(weapon.SourceSlot).RangeFactor);
            }
            return radius;
        }

        // A candidate lies beyond minimumRadius and within radius of position.
        // A melee searcher takes one random unit per scan cell and scores it by
        // dist² × (1 + 0.125 × units already attacking it), stopping once
        // one lies within half a scan cell; an object with shot points
        // samples random cells; anything else takes the nearest. The nearest
        // valid candidate inside minimumRadius comes back as tooClose, for a
        // unit that steps back from it.
        private static C3CombatEntity FindSpatialTarget(
            in TargetSearch Search,
            Entity source,
            in C3UnitSpatialTargetCells Cells,
            in C3UnitSpatialTargetCells HullCells,
            in NativeParallelHashMap<int2, C3UnitSpatialIndex.C3UnitSpatialTargetOwners> CellOwners,
            float2 position,
            float radius,
            float minimumRadius,
            out C3CombatEntity tooClose,
            bool inWeaponRange = false,
            bool strictRadius = false,
            NativeParallelHashMap<GivenUpPair, FailedApproach> givenUp = default)
        {
            {
                tooClose = default;
                ref var catalog = ref Search.Catalog.Value;
                ref var definition = ref catalog.DefinitionAt(Search.DefinitionIndices[source].BlobArrayIndex);
                var range = C3UnitSpatialIndex.C3UnitSpatialCellRange.From(
                    position - radius, position + radius);
                int2 minimum = (int2)math.floor((float2)range.Minimum / C3UnitSpatialIndex.TargetCellSize);
                int2 maximum = (int2)math.floor((float2)range.Maximum / C3UnitSpatialIndex.TargetCellSize);
                uint owner = Search.Owners[source].SlotId.Value;
                bool healer = definition.IsHealer;
                if (!healer && !Search.PeaceAllows(source, source)) return default;
                var filter = new CandidateFilter
                {
                    Source = source,
                    Position = position,
                    Radius = radius,
                    MinimumRadius = minimumRadius,
                    Healer = healer,
                    InWeaponRange = inWeaponRange,
                    StrictRadius = strictRadius,
                    GivenUp = givenUp,
                    Ship = definition.Medium == C3ObjectMedium.Water,
                    CrossRegionReach = Search.CrossRegionReach(source, ref definition)
                };
                C3UnitSpatialIndex.C3UnitSpatialTargetOwners eligibleOwners = EligibleOwners(in Search, owner, healer);
                if (!healer && filter.Ship)
                    return FindShipTarget(in Search, in Cells, in HullCells, in CellOwners, ref definition, ref catalog,
                        eligibleOwners, in filter);
                // An object with shot points (a tower) searches long range at
                // any radius.
                if (!healer && definition.ShotPoints.Length != 0)
                    return FindLongRangeTarget(in Search, in Cells, in CellOwners, ref definition, ref catalog,
                        eligibleOwners, in filter, out tooClose);
                if (!healer && MinimumAttackRadius(ref definition) < catalog.Combat.MeleeAttackRadius &&
                    (int)math.floor(radius / ScanCellSize) + 1 <= MaximumScanCellRadius)
                    return FindSpreadTarget(in Search, in Cells, in CellOwners, ref definition, ref catalog,
                        eligibleOwners, minimum, maximum, in filter, out tooClose);
                float bestDistance = float.MaxValue;
                float closeDistance = float.MaxValue;
                C3CombatEntity best = default;
                for (int row = minimum.y; row <= maximum.y; row++)
                    for (int column = minimum.x; column <= maximum.x; column++)
                    {
                        int2 cell = new(column, row);
                        // The original rejects cells by player mask before
                        // enumerating occupants.
                        if (!Eligible(in CellOwners, cell, eligibleOwners)) continue;
                        if (!Cells.TryGetCell(cell, out var list)) continue;
                        for (int slot = list.Length - 1; slot >= 0; slot--)
                        {
                            var entry = list[slot];
                            // An entry may span cells. Visit its first overlapping cell only.
                            // Anything outside the search box fails the radius test below.
                            if (math.any(cell != math.max(minimum, entry.FirstCell))) continue;
                            Entity candidate = entry.Entity;
                            float distance = math.distancesq(position, Search.Transforms[candidate].Position.xz);
                            if (distance <= filter.MinimumRadius * filter.MinimumRadius)
                            {
                                if (distance < closeDistance &&
                                    filter.Qualifies(in Search, candidate, ref definition, ref catalog))
                                {
                                    closeDistance = distance;
                                    tooClose = new C3CombatEntity(Search.Identities[candidate].Id.Value, candidate);
                                }
                                continue;
                            }
                            if (distance >= bestDistance ||
                                !filter.Accepts(in Search, candidate, distance, ref definition, ref catalog))
                                continue;
                            bestDistance = distance;
                            best = new C3CombatEntity(Search.Identities[candidate].Id.Value, candidate);
                        }
                    }
                return best;
            }
        }

        private static bool Eligible(
            in NativeParallelHashMap<int2, C3UnitSpatialIndex.C3UnitSpatialTargetOwners> CellOwners,
            int2 cell, C3UnitSpatialIndex.C3UnitSpatialTargetOwners eligibleOwners) =>
            CellOwners.TryGetValue(cell, out C3UnitSpatialIndex.C3UnitSpatialTargetOwners cellOwners) &&
            ((cellOwners.Players & eligibleOwners.Players) != 0 || (cellOwners.Other & eligibleOwners.Other) != 0);

        // What every search asks of a candidate: the ring, then the candidate
        // itself.
        private struct CandidateFilter
        {
            public Entity Source;
            public float2 Position;
            public float Radius;
            public float MinimumRadius;
            public bool Healer;
            public bool InWeaponRange;
            public bool StrictRadius;
            // The targets searchers gave up for no way there; unset when none.
            public NativeParallelHashMap<GivenUpPair, FailedApproach> GivenUp;
            // A ship searches without any region test (4778-4825).
            public bool Ship;
            public float CrossRegionReach;

            public bool WithinRadius(float distanceSquared) =>
                distanceSquared <= Radius * Radius && !(StrictRadius && distanceSquared == Radius * Radius);

            public bool Accepts(in TargetSearch search, Entity candidate, float distanceSquared,
                ref C3GameplayDefinitionBlob definition, ref C3NationUnitCatalogBlob catalog) =>
                WithinRadius(distanceSquared) &&
                distanceSquared > MinimumRadius * MinimumRadius &&
                Qualifies(in search, candidate, ref definition, ref catalog);

            public bool Qualifies(in TargetSearch search, Entity candidate,
                ref C3GameplayDefinitionBlob definition, ref C3NationUnitCatalogBlob catalog) =>
                (!GivenUp.IsCreated || !search.StillGivenUp(in GivenUp, Source, candidate, ref definition, ref catalog)) &&
                search.IsValidTarget(Source, candidate, ref definition, ref catalog) &&
                (Healer || search.PeaceAllows(Source, candidate)) &&
                (Healer || search.SearchPicks(candidate, ref definition, ref catalog)) &&
                (!InWeaponRange || search.InWeaponRange(Source, candidate, ref definition, ref catalog)) &&
                (Ship || search.Reachable(Source, candidate, CrossRegionReach));
        }

        private static C3UnitSpatialIndex.C3UnitSpatialTargetOwners EligibleOwners(
            in TargetSearch Search, uint owner, bool healer)
        {
            C3UnitSpatialIndex.C3UnitSpatialTargetOwners eligibleOwners = new() { Other = 2 };
            for (uint targetOwner = 0; targetOwner <= 64; targetOwner++)
            {
                bool hostile = C3Diplomacy.IsHostile(in Search.Diplomacy, owner, targetOwner);
                if (hostile == healer) continue;
                if (targetOwner == 0) eligibleOwners.Other |= 1;
                else eligibleOwners.Players |= 1UL << (int)(targetOwner - 1);
            }
            return eligibleOwners;
        }

        // An index cell holds four scan cells. Each scan cell offers the first
        // valid unit inside the search ring after one random start in the
        // index cell, where the original starts at random in each scan cell.
        private static C3CombatEntity FindSpreadTarget(
            in TargetSearch Search,
            in C3UnitSpatialTargetCells Cells,
            in NativeParallelHashMap<int2, C3UnitSpatialIndex.C3UnitSpatialTargetOwners> CellOwners,
            ref C3GameplayDefinitionBlob definition,
            ref C3NationUnitCatalogBlob catalog,
            C3UnitSpatialIndex.C3UnitSpatialTargetOwners eligibleOwners,
            int2 minimum,
            int2 maximum,
            in CandidateFilter filter,
            out C3CombatEntity tooClose)
        {
            const float nearEnough = ScanCellSize / 2f * (ScanCellSize / 2f);
            const int scanCellsPerIndexCell = C3UnitSpatialIndex.TargetCellSize / (int)ScanCellSize;
            const int allTaken = (1 << (scanCellsPerIndexCell * scanCellsPerIndexCell)) - 1;
            tooClose = default;
            uint seed = Search.Randoms[filter.Source].Seed;
            float nearest = float.MaxValue;
            float closeDistance = float.MaxValue;
            float bestScore = float.MaxValue;
            C3CombatEntity best = default;
            for (int row = minimum.y; row <= maximum.y; row++)
                for (int column = minimum.x; column <= maximum.x; column++)
                {
                    int2 cell = new(column, row);
                    if (!Eligible(in CellOwners, cell, eligibleOwners)) continue;
                    if (!Cells.TryGetCell(cell, out var list)) continue;
                    int count = list.Length;
                    int start = (int)(math.hash(new uint4(seed, (uint)Search.Tick, (uint)column, (uint)row)) % (uint)count);
                    int taken = 0;
                    for (int offset = 0; offset < count && taken != allTaken; offset++)
                    {
                        int slot = count - 1 - start - offset;
                        if (slot < 0) slot += count;
                        var entry = list[slot];
                        if (math.any(cell != math.max(minimum, entry.FirstCell))) continue;
                        Entity candidate = entry.Entity;
                        float2 candidatePosition = Search.Transforms[candidate].Position.xz;
                        int2 scanCell = math.clamp(
                            (int2)math.floor(candidatePosition / ScanCellSize) - cell * scanCellsPerIndexCell,
                            0, scanCellsPerIndexCell - 1);
                        int bit = 1 << (scanCell.y * scanCellsPerIndexCell + scanCell.x);
                        float distance = math.distancesq(filter.Position, candidatePosition);
                        if ((taken & bit) != 0) continue;
                        if (distance <= filter.MinimumRadius * filter.MinimumRadius)
                        {
                            if (distance < closeDistance &&
                                filter.Qualifies(in Search, candidate, ref definition, ref catalog))
                            {
                                closeDistance = distance;
                                tooClose = new C3CombatEntity(Search.Identities[candidate].Id.Value, candidate);
                            }
                            continue;
                        }
                        if (!filter.Accepts(in Search, candidate, distance, ref definition, ref catalog))
                            continue;
                        taken |= bit;
                        ulong id = Search.Identities[candidate].Id.Value;
                        Search.Attackers.TryGetValue(id, out int attackers);
                        nearest = math.min(nearest, distance);
                        float score = distance * (1f + 0.125f * attackers);
                        if (score < bestScore)
                        {
                            bestScore = score;
                            best = new C3CombatEntity(id, candidate);
                            if (nearest < nearEnough) return best;
                        }
                    }
                }
            return best;
        }

        // Random scan cells around the searcher each offer their first valid
        // unit from a random start, whatever its distance. Of the offers
        // beyond the minimum radius, the nearest its shot sectors allow wins,
        // and it must lie within the search radius. Sampling instead of
        // taking the nearest spreads a tower's fire.
        private static C3CombatEntity FindLongRangeTarget(
            in TargetSearch Search,
            in C3UnitSpatialTargetCells Cells,
            in NativeParallelHashMap<int2, C3UnitSpatialIndex.C3UnitSpatialTargetOwners> CellOwners,
            ref C3GameplayDefinitionBlob definition,
            ref C3NationUnitCatalogBlob catalog,
            C3UnitSpatialIndex.C3UnitSpatialTargetOwners eligibleOwners,
            in CandidateFilter filter,
            out C3CombatEntity tooClose)
        {
            const int scanCellsPerIndexCell = C3UnitSpatialIndex.TargetCellSize / (int)ScanCellSize;
            tooClose = default;
            LocalTransform sourceTransform = Search.Transforms[filter.Source];
            int2 center = (int2)math.floor(filter.Position / ScanCellSize);
            int cells = (int)math.floor(filter.Radius / ScanCellSize) + 1;
            // math.hash is linear in its input, so successive draws need a
            // real generator: hashed attempts would sample a lattice of cells.
            var random = new Unity.Mathematics.Random(
                math.hash(new uint2(Search.Randoms[filter.Source].Seed, (uint)Search.Tick)) | 1u);
            float minimumSquared = filter.MinimumRadius * filter.MinimumRadius;
            float bestDistance = float.MaxValue;
            float closeDistance = float.MaxValue;
            C3CombatEntity best = default;
            for (int attempt = 0; attempt < LongRangeTries; attempt++)
            {
                int2 scanCell = center + random.NextInt2(-cells, cells + 1);
                int2 cell = (int2)math.floor((float2)scanCell / scanCellsPerIndexCell);
                if (!Eligible(in CellOwners, cell, eligibleOwners) ||
                    !Cells.TryGetCell(cell, out var list)) continue;
                int start = random.NextInt(LongRangeStartSlots);
                Entity offer = Entity.Null;
                for (int slot = list.Length - 1 - start; slot >= 0; slot--)
                {
                    Entity candidate = list[slot].Entity;
                    if (math.any((int2)math.floor(Search.Transforms[candidate].Position.xz / ScanCellSize) != scanCell) ||
                        !filter.Qualifies(in Search, candidate, ref definition, ref catalog)) continue;
                    offer = candidate;
                    break;
                }
                if (offer == Entity.Null)
                {
                    int stop = math.max(0, list.Length - start);
                    for (int slot = list.Length - 1; slot >= stop; slot--)
                    {
                        Entity candidate = list[slot].Entity;
                        if (math.any((int2)math.floor(Search.Transforms[candidate].Position.xz / ScanCellSize) != scanCell) ||
                            !filter.Qualifies(in Search, candidate, ref definition, ref catalog)) continue;
                        offer = candidate;
                        break;
                    }
                }
                if (offer == Entity.Null) continue;

                float3 offerPosition = Search.Transforms[offer].Position;
                float distance = math.distancesq(filter.Position, offerPosition.xz);
                if (distance <= minimumSquared)
                {
                    if (distance < closeDistance)
                    {
                        closeDistance = distance;
                        tooClose = new C3CombatEntity(Search.Identities[offer].Id.Value, offer);
                    }
                    continue;
                }
                if (distance < bestDistance &&
                    C3CombatShotPoints.AllowsShot(ref definition, in sourceTransform, offerPosition,
                        Search.Turns.TryGetComponent(filter.Source, out C3BuildingTurn sourceTurn) ? sourceTurn.Quarters : 0))
                {
                    bestDistance = distance;
                    best = new C3CombatEntity(Search.Identities[offer].Id.Value, offer);
                }
            }
            return best.Entity != Entity.Null && filter.WithinRadius(bestDistance) ? best : default;
        }

        // The long-range search an idle ship runs for every player: of the
        // scan cells holding an enemy, the one whose enemies most outnumber
        // the rest, an enemy ship counting 6, offers a man, gun or ship
        // (searched from a random start); failing that,
        // the nearest enemy building that is no wall and can't be captured,
        // unless it is a mine, town centre, artillery depot or market. The
        // original first tries enemy towers within 0.75 of the radius, but
        // fills that list only for a team with an AI player.
        private static C3CombatEntity FindShipTarget(
            in TargetSearch Search,
            in C3UnitSpatialTargetCells Cells,
            in C3UnitSpatialTargetCells HullCells,
            in NativeParallelHashMap<int2, C3UnitSpatialIndex.C3UnitSpatialTargetOwners> CellOwners,
            ref C3GameplayDefinitionBlob definition,
            ref C3NationUnitCatalogBlob catalog,
            C3UnitSpatialIndex.C3UnitSpatialTargetOwners eligibleOwners,
            in CandidateFilter filter)
        {
            int2 center = C3CombatTerritoryBlob.ScanCell(Search.ScanHalfMap, filter.Position);
            int reach = (int)math.floor(filter.Radius / C3CombatTerritory.CellSize) + 1;
            int2 firstScan = center - reach;
            int2 lastScan = center + reach;
            if (Search.ScanGridSize > 0)
            {
                firstScan = math.max(firstScan, 0);
                lastScan = math.min(lastScan, Search.ScanGridSize - 1);
            }
            uint owner = Search.Owners[filter.Source].SlotId.Value;
            float minimumSquared = filter.MinimumRadius * filter.MinimumRadius;
            float radiusSquared = filter.Radius * filter.Radius;
            int bestDifference = 0;
            int2 bestScan = default;
            float buildingDistance = float.MaxValue;
            C3CombatEntity building = default;
            for (int row = firstScan.y; row <= lastScan.y; row++)
                for (int column = firstScan.x; column <= lastScan.x; column++)
                {
                    int2 scan = new(column, row);
                    float2 scanPosition = C3CombatTerritoryBlob.ScanCellCentre(Search.ScanHalfMap, scan);
                    if (!Search.PeaceAllows(filter.Source, scanPosition)) continue;
                    ShipScanSpatialCells(Search.ScanHalfMap, scanPosition, out int2 firstCell, out int2 lastCell);
                    bool eligible = false;
                    for (int cellRow = firstCell.y; cellRow <= lastCell.y; cellRow++)
                        for (int cellColumn = firstCell.x; cellColumn <= lastCell.x; cellColumn++)
                            eligible |= Eligible(in CellOwners, new int2(cellColumn, cellRow), eligibleOwners);
                    if (!eligible) continue;
                    int enemies = 0, allies = 0;
                    bool hostileCell = false;
                    for (int cellRow = firstCell.y; cellRow <= lastCell.y; cellRow++)
                        for (int cellColumn = firstCell.x; cellColumn <= lastCell.x; cellColumn++)
                        {
                            int2 cell = new(cellColumn, cellRow);
                            if (!Cells.TryGetCell(cell, out var list)) continue;
                            for (int item = list.Length - 1; item >= 0; item--)
                            {
                                Entity candidate = list[item].Entity;
                                float2 candidatePosition = Search.Transforms[candidate].Position.xz;
                                // An entry may span index cells: count it where its centre lies.
                                if (math.any((int2)math.floor(candidatePosition / C3UnitSpatialIndex.TargetCellSize) != cell) ||
                                    math.any(C3CombatTerritoryBlob.ScanCell(Search.ScanHalfMap, candidatePosition) != scan) ||
                                    !Search.Owners.HasComponent(candidate) || !Search.Life[candidate].IsAlive) continue;
                                uint candidateOwner = Search.Owners[candidate].SlotId.Value;
                                if (!C3Diplomacy.IsHostile(in Search.Diplomacy, owner, candidateOwner))
                                {
                                    if (candidateOwner != 0) allies++;
                                    continue;
                                }
                                hostileCell = true;
                                ref C3GameplayDefinitionBlob candidateDefinition =
                                    ref catalog.DefinitionAt(Search.DefinitionIndices[candidate].BlobArrayIndex);
                                // The material mask is compared with the whole kill mask.
                                if (candidateDefinition.MaterialMask != definition.KillMask && candidateDefinition.Capture == 0)
                                    enemies += candidateDefinition.Medium == C3ObjectMedium.Water ? 6 : 1;
                                if ((candidateDefinition.Capabilities & C3GameplayCapabilityFlags.Building) == 0 ||
                                    candidateDefinition.MovementClassification == C3GameplayMovementClassification.Wall ||
                                    candidateDefinition.Capture != 0 && candidateDefinition.Usage != C3ObjectUsage.Mine &&
                                    candidateDefinition.Usage != C3ObjectUsage.Center &&
                                    candidateDefinition.Usage != C3ObjectUsage.ArtilleryDepot &&
                                    (candidateDefinition.Capabilities & C3GameplayCapabilityFlags.Market) == 0) continue;
                                float distance = math.distancesq(filter.Position, candidatePosition);
                                if (distance >= buildingDistance || distance <= minimumSquared || !(distance < radiusSquared) ||
                                    !Search.IsValidTarget(filter.Source, candidate, ref definition, ref catalog) ||
                                    filter.InWeaponRange && !Search.InWeaponRange(filter.Source, candidate, ref definition, ref catalog) ||
                                    filter.GivenUp.IsCreated &&
                                    Search.StillGivenUp(in filter.GivenUp, filter.Source, candidate, ref definition, ref catalog))
                                    continue;
                                // Keep searching when a friend blocks the candidate's line of fire.
                                if (definition.CheckBuildingTargetLineOfFire != 0 &&
                                    ShipBuildingLineBlocked(in Search, in HullCells, ref catalog, filter.Source, candidate, owner))
                                    continue;
                                buildingDistance = distance;
                                building = new C3CombatEntity(Search.Identities[candidate].Id.Value, candidate);
                            }
                        }

                    int difference = enemies - allies;
                    // A few allies may be sacrificed.
                    if (!hostileCell || difference <= bestDifference ||
                        !(difference > 5 && allies < 30 || enemies >= 1 && allies < 3)) continue;
                    float scanDistance = math.distancesq(filter.Position, scanPosition);
                    if (scanDistance <= minimumSquared || !(scanDistance < radiusSquared)) continue;
                    bestDifference = difference;
                    bestScan = scan;
                }

            if (bestDifference > 0)
            {
                float2 scanPosition = C3CombatTerritoryBlob.ScanCellCentre(Search.ScanHalfMap, bestScan);
                ShipScanSpatialCells(Search.ScanHalfMap, scanPosition, out int2 firstCell, out int2 lastCell);
                var random = new Unity.Mathematics.Random(
                    math.hash(new uint2(Search.Randoms[filter.Source].Seed, (uint)Search.Tick)) | 1u);
                for (int row = firstCell.y; row <= lastCell.y; row++)
                    for (int column = firstCell.x; column <= lastCell.x; column++)
                    {
                        int2 cell = new(column, row);
                        if (!Cells.TryGetCell(cell, out var list)) continue;
                        int start = random.NextInt(list.Length);
                        Entity offer = Entity.Null;
                        for (int slot = list.Length - 1 - start; slot >= 0; slot--)
                        {
                            Entity candidate = list[slot].Entity;
                            if (math.any(C3CombatTerritoryBlob.ScanCell(Search.ScanHalfMap, Search.Transforms[candidate].Position.xz) != bestScan) ||
                                !filter.Qualifies(in Search, candidate, ref definition, ref catalog)) continue;
                            offer = candidate;
                            break;
                        }
                        if (offer == Entity.Null)
                        {
                            int stop = list.Length - start;
                            for (int slot = list.Length - 1; slot >= stop; slot--)
                            {
                                Entity candidate = list[slot].Entity;
                                if (math.any(C3CombatTerritoryBlob.ScanCell(Search.ScanHalfMap, Search.Transforms[candidate].Position.xz) != bestScan) ||
                                    !filter.Qualifies(in Search, candidate, ref definition, ref catalog)) continue;
                                offer = candidate;
                                break;
                            }
                        }
                        if (offer != Entity.Null) return new C3CombatEntity(Search.Identities[offer].Id.Value, offer);
                    }
            }
            return building;
        }

        private static bool ShipBuildingLineBlocked(
            in TargetSearch search, in C3UnitSpatialTargetCells hullCells,
            ref C3NationUnitCatalogBlob catalog, Entity ship, Entity target, uint owner)
        {
            if (catalog.MaximumShotObstacleRadius <= 0f) return false;
            var ray = new C3CombatShotRay(search.Transforms[ship].Position, search.Transforms[target].Position);
            var range = ray.Range(catalog.MaximumShotObstacleRadius);
            int2 first = C3UnitSpatialIndex.C3UnitSpatialTarget.First(range);
            int2 last = C3UnitSpatialIndex.C3UnitSpatialTarget.Last(range);
            for (int row = first.y; row <= last.y; row++)
                for (int column = first.x; column <= last.x; column++)
                {
                    int2 cell = new(column, row);
                    if (!hullCells.TryGetCell(cell, out var list)) continue;
                    for (int item = list.Length - 1; item >= 0; item--)
                    {
                        var member = list[item];
                        Entity obstacle = member.Entity;
                        if (math.any(cell != math.max(first, member.FirstCell)) || obstacle == ship ||
                            !search.Owners.TryGetComponent(obstacle, out WorldEntityOwner occupant) ||
                            search.Diplomacy.IsHostile(owner, occupant.SlotId.Value) || !search.Life[obstacle].IsAlive)
                            continue;
                        ref C3GameplayDefinitionBlob definition =
                            ref catalog.DefinitionAt(search.DefinitionIndices[obstacle].BlobArrayIndex);
                        C3ShotObstacleBounds bounds = definition.ShotObstacleBounds;
                        if (!bounds.IsValid) continue;
                        LocalTransform pose = search.Transforms[obstacle];
                        quaternion inverse = C3CombatShotRay.OrientObstacle(in pose,
                            search.Turns.TryGetComponent(obstacle, out C3BuildingTurn turn) ? turn.Quarters : (byte)0, ref bounds);
                        if (ray.Hits(in bounds, pose.Position, inverse, out _)) return true;
                    }
                }
            return false;
        }

        private static void ShipScanSpatialCells(int2 halfMap, float2 position, out int2 first, out int2 last)
        {
            // Adding the map offset can round a position into this scan cell
            // while its spatial bucket remains just across the cell's edge.
            // Cover that rounding in the query; membership still uses ScanCell.
            float2 roundingSlack = math.max(math.abs((float2)halfMap), math.abs(position) + C3CombatTerritory.CellSize) *
                (2f * math.EPSILON);
            float2 extent = C3CombatTerritory.CellSize * 0.5f + roundingSlack;
            first = (int2)math.floor((position - extent) / C3UnitSpatialIndex.TargetCellSize);
            last = (int2)math.floor((position + extent) / C3UnitSpatialIndex.TargetCellSize);
        }

        [BurstCompile]
        private struct TargetSearch
        {
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> DefinitionIndices;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3BuildingTurn> Turns;
            [ReadOnly] public ComponentLookup<C3WallPiece> WallPieces;
            // Computed builder points by definition (C3CombatDecisionSystem).
            [ReadOnly] public NativeParallelHashMap<uint, int2> ComputedBuilderPointRanges;
            [ReadOnly] public NativeArray<float2> ComputedBuilderPoints;
            [ReadOnly] public ComponentLookup<C3CombatRandom> Randoms;
            [ReadOnly] public BufferLookup<C3HealthRequest> HealthRequests;
            [ReadOnly] public NativeParallelHashMap<ulong, C3DefinitionResearch> Research;
            // Units engaging each target id (the original's stolist count).
            [ReadOnly] public NativeParallelHashMap<ulong, int> Attackers;
            public ulong Tick;
            public C3DiplomacySnapshot Diplomacy;
            // Unset when the world has no navigation map.
            public C3NavigationMap NavigationMap;
            [ReadOnly] public C3NavigationTopologySnapshot Topology;
            // The territory grid's origin remains the same after peace ends.
            public int2 ScanHalfMap;
            public int ScanGridSize;
            // Set only while the peace period lasts.
            public BlobAssetReference<C3CombatTerritoryBlob> PeaceTerritory;

            // Under peace a search runs only from, and only into, the
            // searcher's own or neutral ground, so it never picks a target
            // whose shot would kill the shooter (C3CombatPeaceRules).
            public bool PeaceAllows(Entity searcher, Entity at) => PeaceAllows(searcher, Transforms[at].Position.xz);

            public bool PeaceAllows(Entity searcher, float2 position)
            {
                if (!PeaceTerritory.IsCreated) return true;
                ref C3CombatTerritoryBlob territory = ref PeaceTerritory.Value;
                return !territory.TryGetOwner(position, out uint owner) ||
                    owner == territory.Region(Owners[searcher].SlotId.Value);
            }

            // Whether a weapon reaches the target from where the source stands,
            // chosen as the attack decision chooses it (TrySelectWeapon: a
            // weapon whose attack mask hits the target's material). The range
            // leaves out the idle AddedRange: the decision measures it with
            // the current activity, which is no longer Idle after the first
            // release, so a target only the idle range reaches would be
            // dropped and found again every scan.
            public bool InWeaponRange(
                Entity source,
                Entity target,
                ref C3GameplayDefinitionBlob sourceDefinition,
                ref C3NationUnitCatalogBlob catalog)
            {
                ref C3GameplayDefinitionBlob targetDefinition =
                    ref catalog.DefinitionAt(DefinitionIndices[target].BlobArrayIndex);
                float distance = C3CombatMath.HorizontalDistance(Transforms[source].Position, Transforms[target].Position);
                return C3CombatDefinitions.TrySelectWeapon(ref sourceDefinition, ref targetDefinition, distance,
                        isIdle: false, Randoms[source].Seed, ResearchOf(source), out byte slot, out float selectedDistance,
                        out float maximumRange,
                        Transforms[source].Position.y - Transforms[target].Position.y,
                        Randoms[source].StandingSeconds) &&
                    selectedDistance >= C3CombatDefinitions.WeaponAt(ref sourceDefinition, slot).Definition.Value.MinimumRange &&
                    selectedDistance <= maximumRange;
            }

            // The owner's research on the source's definition.
            public C3DefinitionResearch ResearchOf(Entity source) =>
                C3ResearchStatsTable.Get(Research, Owners[source].SlotId.Value, DefinitionIndices[source]);

            // A ship finds men, iron (artillery) and other water units on its
            // own. Buildings it takes only for an AI player, and there are none.
            public bool ShipPicks(Entity target, ref C3NationUnitCatalogBlob catalog)
            {
                ref C3GameplayDefinitionBlob definition =
                    ref catalog.DefinitionAt(DefinitionIndices[target].BlobArrayIndex);
                return definition.Medium == C3ObjectMedium.Water ||
                    (definition.MaterialMask & (1 << catalog.Combat.BodyMaterial | 1 << catalog.Combat.IronMaterial)) != 0;
            }

            // Automatic land victims are body or iron; only a building
            // attacker may additionally select wood.
            public bool LandScanPicks(Entity target, ref C3GameplayDefinitionBlob source,
                ref C3NationUnitCatalogBlob catalog)
            {
                int material = catalog.DefinitionAt(DefinitionIndices[target].BlobArrayIndex).MaterialMask;
                ref C3CombatRules rules = ref catalog.Combat;
                return (material & (1 << rules.BodyMaterial | 1 << rules.IronMaterial)) != 0 ||
                    (source.MaterialMask & (1 << rules.BuildingMaterial)) != 0 && (material & (1 << rules.WoodMaterial)) != 0;
            }

            // A search takes body or iron victims on land; a ship also takes
            // water units.
            public bool SearchPicks(Entity target, ref C3GameplayDefinitionBlob source,
                ref C3NationUnitCatalogBlob catalog) =>
                source.Medium == C3ObjectMedium.Water
                    ? ShipPicks(target, ref catalog)
                    : LandScanPicks(target, ref source, ref catalog);

            // Whether the source gave the candidate up for no way there and
            // still leaves it: the candidate stands where it stood then, no
            // wall or building has opened or closed a way since, and no
            // weapon reaches it from where the source stands.
            public bool StillGivenUp(in NativeParallelHashMap<GivenUpPair, FailedApproach> givenUp, Entity source,
                Entity candidate, ref C3GameplayDefinitionBlob definition, ref C3NationUnitCatalogBlob catalog) =>
                givenUp.TryGetValue(new GivenUpPair { Attacker = source, TargetId = Identities[candidate].Id.Value },
                    out FailedApproach failed) &&
                (Topology.IsCreated ? Topology.Revision : 0) == failed.TopologyRevision &&
                math.distancesq(Transforms[candidate].Position.xz, failed.TargetPosition) <=
                FailedApproachTolerance * FailedApproachTolerance &&
                !InWeaponRange(source, candidate, ref definition, ref catalog);

            public bool SameRegion(Entity first, Entity second) =>
                !Topology.IsCreated || Topology.SameRegion(ref NavigationMap.Blob.Value,
                    Transforms[first].Position, Transforms[second].Position);

            // A ranged searcher reaches into another navigation region as far
            // as its longest weapon less up to the attack radius dispersion; a
            // melee one never does. Negative means no reach.
            public float CrossRegionReach(Entity source, ref C3GameplayDefinitionBlob definition)
            {
                ref C3CombatRules rules = ref Catalog.Value.Combat;
                float reach = MaximumWeaponRadius(ref definition, ResearchOf(source));
                return reach > rules.MeleeAttackRadius
                    ? reach - rules.AttackRadiusDispersion * C3CombatMath.UnitFraction(Randoms[source].Seed)
                    : -1f;
            }

            // A candidate in another region counts within the cross-region
            // reach, plus twice the searcher's height above it.
            public bool Reachable(Entity source, Entity candidate, float crossRegionReach)
            {
                float3 from = Transforms[source].Position;
                float3 to = Transforms[candidate].Position;
                if (crossRegionReach >= 0f &&
                    math.distance(from.xz, to.xz) <= crossRegionReach + math.max((from.y - to.y) * 2f, 0f))
                    return true;
                return SameRegion(source, candidate);
            }

            public bool IsValidTarget(
                Entity source,
                Entity target,
                ref C3GameplayDefinitionBlob sourceDefinition,
                ref C3NationUnitCatalogBlob catalog,
                bool retaliation = false,
                bool explicitOrder = false)
            {
                if (source == target ||
                    !Life.HasComponent(target) ||
                    !Owners.HasComponent(target) ||
                    !Health.HasComponent(target) ||
                    !DefinitionIndices.HasComponent(target) ||
                    !Life[target].IsAlive)
                {
                    return false;
                }

                uint sourceOwner = Owners[source].SlotId.Value;
                uint targetOwner = Owners[target].SlotId.Value;
                if (sourceDefinition.IsHealer)
                {
                    C3Health targetHealth = Health[target];
                    if (targetHealth.CurrentHitPoints >= targetHealth.MaximumHitPoints ||
                        !HealthRequests.HasBuffer(target) ||
                        C3Diplomacy.IsHostile(in Diplomacy, sourceOwner, targetOwner))
                        return false;
                }
                else if (!(retaliation
                        ? C3Diplomacy.IsHostile(in Diplomacy, targetOwner, sourceOwner)
                        : C3Diplomacy.IsHostile(in Diplomacy, sourceOwner, targetOwner)))
                    return false;

                C3NationUnitIndex targetIndex = DefinitionIndices[target];
                if (!targetIndex.IsResolved || targetIndex.BlobArrayIndex >= catalog.NationUnits.Length)
                    throw new InvalidOperationException("A combat entity has an invalid gameplay definition.");
                ref C3GameplayDefinitionBlob targetDefinition = ref catalog.DefinitionAt(targetIndex.BlobArrayIndex);
                // Searches need the kill mask. An explicit order needs only a
                // weapon whose attack mask hits the target, as in the
                // original: a grenadier's kill mask is body only, yet its
                // grenade attacks buildings. A kill-mask match no weapon can
                // hit would leave an attack that never fires.
                return C3CombatDefinitions.CanTargetMaterial(ref sourceDefinition, ref targetDefinition, explicitOrder);
            }
        }
    }
}
