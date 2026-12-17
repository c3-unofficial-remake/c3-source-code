// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Gameplay;
using C3Objects;

namespace C3World
{
    internal static class C3ProductionCatalogBuilder
    {
        // The original's menus can put mutually exclusive products in the
        // same cell and use coordinates beyond our minimal 8x3 HUD. Preserve
        // every authored option with a collision-free key; the HUD renders
        // only its visible 24 cells.
        private const int MenuSlotStride = 256;

        public static C3ProductionCatalog Build(
            C3GameplayData data,
            C3NationUnitCatalog gameplay,
            IC3ObjectCatalog objects)
        {
            Dictionary<C3NationUnitId,
                C3ProductionProducer> producers = new();
            Dictionary<string, C3ConstructionAssetMetadata> assets = new(
                StringComparer.OrdinalIgnoreCase);
            foreach (C3ConstructionAssetMetadata asset in
                     objects.ConstructionAssetMetadata)
            {
                if (!assets.TryAdd(asset.ObjectSid, asset))
                {
                    throw new InvalidDataException(
                        $"Construction asset metadata duplicates '{asset.ObjectSid}'.");
                }
            }

            Dictionary<C3NationUnitId, C3MemberLimit> locks = C3ConstructionCatalogBuilder.Limits(data);
            foreach ((C3NationUnitId producer, C3BuildOption[] builds, C3NationDefinition nation) in
                     C3ConstructionCatalogBuilder.Producers(data))
            {
                if (!gameplay.TryGet(
                        producer,
                        out C3NationUnit? producerDefinition))
                {
                    throw new InvalidDataException(
                        $"Production producer '{producer}' is not a gameplay definition.");
                }

                List<C3ProductionOption> options = new();
                foreach (C3BuildOption build in builds)
                {
                    C3NationUnitId product = new(nation.Id, nation.Members[build.Product.Index].Id);
                    if (!gameplay.TryGet(product, out C3NationUnit? productDefinition))
                    {
                        throw new InvalidDataException(
                            $"Production product '{product}' is not a gameplay definition.");
                    }

                    bool isField = producerDefinition.Definition.Usage == C3ObjectUsage.Mill &&
                        productDefinition.Definition.Usage == C3ObjectUsage.Field;
                    if (!productDefinition.Definition.CanSpawnUnit && !isField)
                    {
                        continue;
                    }

                    if (build.X < 0 || build.Y < 0)
                    {
                        throw new InvalidDataException(
                            $"Production menu '{producer}' has a negative slot.");
                    }
                    int slot = checked(build.X + build.Y * MenuSlotStride);

                    locks.TryGetValue(product, out C3MemberLimit unitLock);
                    options.Add(new C3ProductionOption(
                        producer,
                        product,
                        isField ? C3ProductionKind.Field : C3ProductionKind.Unit,
                        slot,
                        build.X,
                        build.Y,
                        productDefinition.Definition.BuildTimeSeconds,
                        productDefinition.Definition.Costs,
                        unitLock.Group ?? string.Empty,
                        unitLock.Count));
                }

                if (options.Count == 0)
                {
                    continue;
                }

                options.Sort(static (left, right) => left.Slot.CompareTo(right.Slot));
                bool isPort = producerDefinition.Definition.Usage == C3ObjectUsage.Port;
                C3ConstructionAssetMetadata? asset = null;
                if (!isPort && assets.TryGetValue(
                        producer.ObjectSid.ToString(), out asset) &&
                    asset.ExitPoints.Count > 4)
                {
                    throw new InvalidDataException(
                        $"Land producer '{producer}' has too many objcustom ExitPoints.");
                }

                IReadOnlyList<Unity.Mathematics.float3> exitPoints = isPort
                    ? Array.Empty<Unity.Mathematics.float3>()
                    : asset?.ExitPoints ?? Array.Empty<Unity.Mathematics.float3>();
                if (!producers.TryAdd(producer, new C3ProductionProducer(
                        producer,
                        options.AsReadOnly(),
                        exitPoints,
                        isPort,
                        producerDefinition.Definition.CanSetRally)))
                {
                    throw new InvalidDataException(
                        $"Production menu '{producer}' is duplicated.");
                }
            }

            return new C3ProductionCatalog(producers);
        }
    }
}
