// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using Unity.Mathematics;

namespace C3World
{
    internal static class C3ConstructionCatalogBuilder
    {
        private const int ConstructionMenuColumns = 8;
        private const int ConstructionMenuRows = 3;

        public static C3ConstructionCatalog Build(
            C3GameplayData data,
            C3NationUnitCatalog gameplay,
            IReadOnlyDictionary<C3NationUnitId,
                C3ObjectDefinition> sources,
            C3ObjectCatalog objects)
        {
            Dictionary<string, C3ConstructionAssetMetadata> assetMetadata =
                new(StringComparer.OrdinalIgnoreCase);
            foreach (C3ConstructionAssetMetadata entry in
                     objects.ConstructionAssetMetadata)
            {
                if (!assetMetadata.TryAdd(entry.ObjectSid, entry))
                {
                    throw new InvalidDataException(
                        $"Construction asset metadata duplicates '{entry.ObjectSid}'.");
                }
            }

            Dictionary<C3NationUnitId, C3MemberLimit> locks = Limits(data);
            Dictionary<C3NationUnitId, C3ConstructionDefinition>
                definitions = new();
            Dictionary<C3NationUnitId,
                IReadOnlyList<C3ConstructionMenuSlot>> menus = new();
            foreach ((C3NationUnitId builderId, C3BuildOption[] builds, C3NationDefinition nation) in Producers(data))
            {
                if (!gameplay.TryGet(builderId, out var builder))
                {
                    throw new InvalidDataException(
                        $"Construction producer '{builderId}' is not a " +
                        "gameplay definition.");
                }

                List<C3ConstructionMenuSlot> slots = new();
                HashSet<int> occupiedSlots = new();
                foreach (C3BuildOption option in builds)
                {
                    C3NationUnitId targetId = new(nation.Id, nation.Members[option.Product.Index].Id);
                    if (!gameplay.TryGet(targetId, out var target))
                    {
                        throw new InvalidDataException(
                            $"Construction option '{targetId}' is not a " +
                            "gameplay definition.");
                    }

                    if (!target.Definition.Building)
                    {
                        continue;
                    }

                    int slot = ResolveMenuSlot(option, builderId, occupiedSlots);
                    C3ConstructionDefinition construction =
                        GetOrAddConstructionDefinition(
                            targetId,
                            sources,
                            locks,
                            assetMetadata,
                            objects,
                            definitions);
                    slots.Add(new C3ConstructionMenuSlot(slot, construction));
                }

                if (slots.Count == 0)
                {
                    continue;
                }

                // The original advances construction only from the builder's
                // construct cycle callback, so a builder without one could
                // never finish a site.
                if (builder.Definition.AnimationCycles?.Cycles.Any(cycle =>
                        cycle.Name == C3AnimationCycleState.Construct && cycle.From == C3AnimationCycleState.Construct) != true)
                {
                    throw new InvalidDataException(
                        $"Builder '{builderId}' has no construct cycle.");
                }

                slots.Sort(static (left, right) =>
                    left.Slot.CompareTo(right.Slot));
                if (!menus.TryAdd(builderId, slots.AsReadOnly()))
                {
                    throw new InvalidDataException(
                        $"Construction menu '{builderId}' is duplicated.");
                }
            }

            // Mines are the objects with usage mine; the resource each one
            // produces names its deposit.
            Dictionary<string, Dictionary<C3ResourceDepositKind,
                C3ConstructionDefinition>> mineVariants = new(
                    StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<C3NationUnitId, C3ObjectDefinition> entry in sources)
            {
                if (!entry.Value.Mine.HasValue)
                {
                    continue;
                }

                C3ConstructionDefinition definition =
                    GetOrAddConstructionDefinition(
                        entry.Key,
                        sources,
                        locks,
                        assetMetadata,
                        objects,
                        definitions);
                string country = entry.Key.NationSid.ToString();
                if (!mineVariants.TryGetValue(country, out var countryMines))
                {
                    mineVariants.Add(country, countryMines = new());
                }

                if (!countryMines.TryAdd(definition.Mine!.ResourceKind, definition))
                {
                    throw new InvalidDataException(
                        $"Country '{country}' defines two {definition.Mine.ResourceKind} mines.");
                }
            }

            foreach (KeyValuePair<string, Dictionary<C3ResourceDepositKind,
                         C3ConstructionDefinition>> country in mineVariants)
            {
                if (country.Value.Count != Enum.GetValues(typeof(C3ResourceDepositKind)).Length)
                {
                    throw new InvalidDataException(
                        $"Country '{country.Key}' does not define all mine variants.");
                }
            }

            C3ConstructionDefinition[] ordered = new C3ConstructionDefinition[
                definitions.Count];
            definitions.Values.CopyTo(ordered, 0);
            return new C3ConstructionCatalog(
                definitions,
                menus,
                mineVariants,
                ordered,
                Placement(data.Rules.Placement),
                objects.Scenery);
        }

        // Where a building may stand, from the rules' placement arguments:
        // a building keeps round(2 * its clearance) navigation cells clear,
        // and a stone or food blocker keeps the resource radius plus its own
        // margin, a mine's stones their margin alone.
        internal static C3PlacementRules Placement(C3PlacementArguments source)
        {
            var rules = new C3PlacementRules
            {
                MaximumHeightDelta = source.HeightDelta,
                BuildingClearanceCells = (int)Math.Round(2 * source.BuildingClearance, MidpointRounding.AwayFromZero),
                UnitClearance = source.UnitRadius,
                StoneClearance = source.ResourceRadius + source.StoneMargin,
                MineStoneClearance = source.StoneMargin,
                FoodClearance = source.ResourceRadius + source.FoodMargin,
                DepositClearance = source.DepositRadius,
                PortPointMinimumDistance = source.PortPointMinimumDistance
            };
            if (!(rules.MaximumHeightDelta >= 0) || rules.BuildingClearanceCells < 0 || !(rules.UnitClearance > 0) ||
                !(rules.StoneClearance >= 0) || !(rules.FoodClearance >= 0) || !(rules.DepositClearance > 0) ||
                !(rules.PortPointMinimumDistance >= 0))
                throw new InvalidDataException("The gameplay data's placement rules are missing or out of range.");
            return rules;
        }

        private static int ResolveMenuSlot(
            C3BuildOption option,
            C3NationUnitId builderId,
            HashSet<int> occupiedSlots)
        {
            int slot = checked(option.X + option.Y * ConstructionMenuColumns);
            if (option.X < 0 || option.X >= ConstructionMenuColumns ||
                option.Y < 0 || option.Y >= ConstructionMenuRows ||
                !occupiedSlots.Add(slot))
            {
                throw new InvalidDataException(
                    $"Construction menu '{builderId}' has an invalid or " +
                    "duplicate grid position.");
            }

            return slot;
        }

        // Every member that builds something, with its nation.
        internal static IEnumerable<(C3NationUnitId Producer, C3BuildOption[] Builds, C3NationDefinition Nation)> Producers(
            C3GameplayData data)
        {
            foreach (C3NationDefinition nation in data.Nations)
                foreach (C3NationMember member in nation.Members)
                    if (member.Builds.Length != 0)
                        yield return (new C3NationUnitId(nation.Id, member.Id), member.Builds, nation);
        }

        internal static Dictionary<C3NationUnitId, C3MemberLimit> Limits(C3GameplayData data)
        {
            Dictionary<C3NationUnitId, C3MemberLimit> result = new();
            foreach (C3NationDefinition nation in data.Nations)
            {
                foreach (C3NationMember member in nation.Members)
                {
                    if (member.Limit is not { } limit) continue;
                    if (string.IsNullOrWhiteSpace(limit.Group) || limit.Count <= 0)
                        throw new InvalidDataException($"Nation '{nation.Id}' limits '{member.Id}' wrongly.");
                    result.Add(new C3NationUnitId(nation.Id, member.Id), limit);
                }
            }

            return result;
        }

        private static C3ConstructionDefinition GetOrAddConstructionDefinition(
            C3NationUnitId id,
            IReadOnlyDictionary<C3NationUnitId,
                C3ObjectDefinition> sources,
            IReadOnlyDictionary<C3NationUnitId, C3MemberLimit> locks,
            IReadOnlyDictionary<string, C3ConstructionAssetMetadata> assetMetadata,
            C3ObjectCatalog objects,
            Dictionary<C3NationUnitId, C3ConstructionDefinition>
                definitions)
        {
            if (definitions.TryGetValue(id, out C3ConstructionDefinition existing))
            {
                return existing;
            }

            if (!sources.TryGetValue(
                    id,
                    out C3ObjectDefinition source) ||
                !source.IsBuilding)
            {
                throw new InvalidDataException(
                    $"Construction definition '{id}' is not an exported building.");
            }

            C3ObjectCollisionMaskDefinition mask =
                objects.ResolveBuildingNavigationMask(source.Alias);
            if (!mask.IsValid)
            {
                throw new InvalidDataException(
                    $"Construction definition '{id}' has no placement footprint.");
            }

            int width = mask.Rows[0].Length;
            int centerColumn = width / 2;
            int centerRow = mask.Rows.Length / 2;
            List<int2> footprint = new();
            for (int row = 0; row < mask.Rows.Length; row++)
            {
                string cells = mask.Rows[row];
                if (cells.Length != width)
                {
                    throw new InvalidDataException(
                        $"Construction footprint '{id}' has uneven rows.");
                }

                for (int column = 0; column < cells.Length; column++)
                {
                    if (cells[column] == '1')
                    {
                        footprint.Add(new int2(
                            column - centerColumn,
                            row - centerRow));
                    }
                    else if (cells[column] != '0')
                    {
                        throw new InvalidDataException(
                            $"Construction footprint '{id}' has an invalid cell.");
                    }
                }
            }

            if (footprint.Count == 0)
            {
                throw new InvalidDataException(
                    $"Construction footprint '{id}' has no occupied cells.");
            }

            assetMetadata.TryGetValue(
                source.Alias,
                out C3ConstructionAssetMetadata custom);
            IReadOnlyList<float2> authoredPoints = custom?.BuilderPoints ??
                Array.Empty<float2>();
            float2[] builderPoints = new float2[authoredPoints.Count];
            for (int index = 0; index < authoredPoints.Count; index++)
            {
                if (!math.all(math.isfinite(authoredPoints[index])))
                {
                    throw new InvalidDataException(
                        $"Construction builder point '{id}' is invalid.");
                }

                builderPoints[index] = authoredPoints[index];
            }

            locks.TryGetValue(id, out C3MemberLimit unitLock);
            bool isMine = source.Mine.HasValue;
            C3MineDefinition? mine = isMine ? Mine(id, source, custom) : null;
            C3WallDefinition? wall = source.IsWall && !source.IsGate
                ? Wall(id, source, sources, objects)
                : null;
            C3ConstructionDefinition result = new(
                id,
                "buildings",
                source.Economy.BuildTime,
                isMine
                    ? C3ConstructionPlacementKind.ResourceDeposit
                    : wall != null
                        ? C3ConstructionPlacementKind.Wall
                        : C3ConstructionPlacementKind.Ground,
                footprint.ToArray(),
                new int2(width, mask.Rows.Length),
                builderPoints,
                custom?.Decal ?? default,
                mine,
                wall,
                source.Usage == C3ObjectUsage.Port,
                C3EconomyCatalogBuilder.Costs(source.Economy.Price).ToArray(),
                unitLock.Group ?? string.Empty,
                unitLock.Count);
            definitions.Add(id, result);
            return result;
        }

        // A wall is laid as piece objects named by sprite (eurswa_02, ...) and
        // converts to the country's gate of the same usage (eursga_14, ...).
        private static C3WallDefinition Wall(
            C3NationUnitId id,
            C3ObjectDefinition source,
            IReadOnlyDictionary<C3NationUnitId, C3ObjectDefinition> sources,
            C3ObjectCatalog objects)
        {
            C3ObjectDefinition? gate = null;
            foreach (KeyValuePair<C3NationUnitId, C3ObjectDefinition> entry in sources)
            {
                if (entry.Key.NationSid.Equals(id.NationSid) && entry.Value.IsGate &&
                    entry.Value.Usage == source.Usage)
                {
                    gate = gate == null
                        ? entry.Value
                        : throw new InvalidDataException($"Wall '{id}' has two gates.");
                }
            }

            if (gate == null) throw new InvalidDataException($"Wall '{id}' has no gate.");
            C3WallPieceDefinition?[] pieces = new C3WallPieceDefinition?[C3WallLayout.SpriteCount];
            for (int sprite = 0; sprite < pieces.Length; sprite++)
            {
                if (!objects.IsWallSprite(sprite)) continue;
                bool isGate = sprite >= C3WallLayout.GateSpriteFirst;
                int suffix = objects.WallVariation(sprite);
                string sid = $"{(isGate ? gate.Value.Alias : source.Alias)}_{suffix:00}";
                C3ObjectCollisionMaskDefinition mask = objects.ResolveBuildingNavigationMask(sid);
                if (!mask.IsValid) throw new InvalidDataException($"Wall piece '{sid}' has no mask.");
                int2[] footprint = C3NavigationObstacleStamping.CreateCellOffsets(mask.Rows);
                IReadOnlyList<float2> builderPoints = objects.WallBuilderPoints(suffix);
                float2[] points = new float2[builderPoints.Count];
                for (int index = 0; index < points.Length; index++) points[index] = builderPoints[index];
                // The diagonal straights reach farther than the other wall pieces.
                float contactRadius = isGate ? 0f : (suffix is 3 or 4 ? .699f : .499f);
                pieces[sprite] = new C3WallPieceDefinition(sprite, sid,
                    objects.Basis(C3MapObjectKind.Building, sid).RollAngle, mask.Priority,
                    isGate ? C3WallLayout.GateFootprint(footprint, objects.GateDoor(suffix, false)) : footprint,
                    isGate ? C3WallLayout.GateFootprint(footprint, objects.GateDoor(suffix, true)) : footprint,
                    points, contactRadius);
            }

            return new C3WallDefinition(new C3NationUnitId(id.NationSid.ToString(), gate.Value.Alias), pieces);
        }

        // The resource a mine yields names its deposit: gold, iron or coal.
        private static C3MineDefinition Mine(
            C3NationUnitId id,
            C3ObjectDefinition source,
            C3ConstructionAssetMetadata? custom)
        {
            C3MineBlock mine = source.Mine!.Value;
            C3ResourceDepositKind kind = mine.Resource switch
            {
                C3ResourceKind.Gold => C3ResourceDepositKind.Gold,
                C3ResourceKind.Iron => C3ResourceDepositKind.Iron,
                C3ResourceKind.Coal => C3ResourceDepositKind.Coal,
                _ => throw new InvalidDataException(
                    $"Mine '{id}' produces {mine.Resource}, not a deposit resource.")
            };
            return new C3MineDefinition(
                kind,
                custom?.ExitPoints ?? Array.Empty<float3>(),
                mine.Capacity,
                mine.Output,
                mine.ExitDelay);
        }
    }
}
