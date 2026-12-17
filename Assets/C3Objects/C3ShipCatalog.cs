// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3World;
using UnityEngine;

namespace C3Objects
{
    // What a ship's definition says of its hull, by the ship's alias.
    internal sealed class C3ShipCatalog
    {
        private readonly Dictionary<string, C3ShipBlock> ships = new(StringComparer.OrdinalIgnoreCase);

        // Balance variants share an alias and a hull: the first one names it.
        public C3ShipCatalog(IEnumerable<C3ObjectDefinition> objects)
        {
            foreach (C3ObjectDefinition definition in objects)
            {
                if (definition.Ship is not { } ship || ships.ContainsKey(definition.Alias)) continue;
                if (!float.IsFinite(ship.DummyHeight) ||
                    !float.IsFinite(ship.Inertia.Radius) || ship.Inertia.Radius <= 0f ||
                    !float.IsFinite(ship.Inertia.Mass) || ship.Inertia.Mass <= 0f)
                    throw new InvalidDataException($"Invalid ship metadata for '{definition.Id}'.");

                // A ship may carry one child twice, as a mod's ketch two flags alike.
                foreach (C3ShipChild child in ship.Children)
                {
                    if (string.IsNullOrWhiteSpace(child.Name) ||
                        child.FlagOffset is { } offset && (!float.IsFinite(offset.Y) || !float.IsFinite(offset.Z)))
                        throw new InvalidDataException($"Invalid child '{child.Name}' for ship '{definition.Id}'.");
                }

                ships.Add(definition.Alias, ship);
            }
        }

        public bool TryGet(string name, out C3ShipBlock ship) => ships.TryGetValue(name, out ship);

        public IReadOnlyList<C3ShipChild> Children(string name) =>
            ships.TryGetValue(name, out C3ShipBlock ship) ? ship.Children : Array.Empty<C3ShipChild>();

        public float DummyHeight(string name) =>
            ships.TryGetValue(name, out C3ShipBlock ship) ? ship.DummyHeight : 0f;

        // Whether a ship's child is the ladder it lowers when it lands.
        public bool IsLadder(string shipName, string childName)
        {
            foreach (C3ShipChild child in Children(shipName))
                if (child.Ladder && child.Name.Equals(childName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Every ship with a ladder, and its ladder child's name.
        public IEnumerable<(string Ship, string Child)> Ladders()
        {
            foreach ((string name, C3ShipBlock ship) in ships)
            foreach (C3ShipChild child in ship.Children)
                if (child.Ladder) yield return (name, child.Name);
        }

        public bool TryGetFlagOffset(string shipName, string childName, out Vector3 sourceOffset) =>
            TryGetFlagOffset(shipName, childName, 0, out sourceOffset);

        // The offset as the original's scripts apply it: doubled. occurrence:
        // which of the ship's children of that name, counted from 0.
        public bool TryGetFlagOffset(string shipName, string childName, int occurrence, out Vector3 sourceOffset)
        {
            foreach (C3ShipChild child in Children(shipName))
            {
                if (!child.Name.Equals(childName, StringComparison.OrdinalIgnoreCase) || occurrence-- > 0) continue;
                sourceOffset = child.FlagOffset is { } offset ? new Vector3(0f, offset.Y * 2f, offset.Z * 2f) : default;
                return child.FlagOffset != null;
            }
            sourceOffset = default;
            return false;
        }
    }
}
