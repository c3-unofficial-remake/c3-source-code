// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3MapGenerator;
using UnityEngine;

namespace C3Objects
{
    internal static class C3GeneratedMapObjectRecords
    {
        // Match setups replace the generator's default peasants with the
        // units of the chosen nations and start option.
        public static IReadOnlyList<C3MapObjectRecord> Create(
            GeneratedMap generated, C3ObjectCatalog objects,
            IReadOnlyList<GeneratedStartingUnit>? startingUnits = null,
            C3ConstructionCatalog? construction = null)
        {
            startingUnits ??= generated.StartingUnits;
            List<C3MapObjectRecord> records = new(
                checked(
                    startingUnits.Count +
                    generated.EnvironmentObjects.Count));
            C3ObjectVisualResolver resolver = new(objects);
            foreach (GeneratedStartingUnit source in startingUnits)
            {
                records.Add(C3MapObjectBuilder.Place(records.Count, source.Basename,
                    source.Building ? C3MapObjectKind.Building : C3MapObjectKind.Unit,
                    new Vector3(source.X, source.Y, -source.Z), resolver, $"player{source.PlayerIndex}",
                    source.CountrySid.Length == 0 ? null : source.CountrySid,
                    facing: source.Building ? null : 90f,
                    construction: source.Building ? construction?.Definitions.FirstOrDefault(definition =>
                        definition.ObjectSid == source.Basename && (source.CountrySid.Length == 0 ||
                            definition.Id.NationSid.ToString() == source.CountrySid)) : null));
            }

            foreach (GeneratedEnvironmentObject source in
                     generated.EnvironmentObjects)
            {
                if (string.IsNullOrWhiteSpace(source.Basename))
                {
                    continue;
                }

                records.Add(C3MapObjectRecord.Create(
                    records.Count,
                    new Vector3(source.X, source.Y, source.Z),
                    new Vector3(
                        source.ScaleX,
                        source.ScaleY,
                        source.ScaleZ),
                    new Vector2(
                        source.OrientationX,
                        source.OrientationZ),
                    true,
                    string.Empty,
                    source.Basename,
                    string.IsNullOrWhiteSpace(source.Race)
                        ? "env"
                        : source.Race.Trim().ToLowerInvariant(),
                    string.Empty,
                    false));
            }

            return records;
        }
    }
}
