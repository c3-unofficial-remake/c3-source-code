// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Entities;

namespace C3Navigation
{
    // This is deliberately an explicit simulation value rather than an
    // inference from presentation. A map has one broad topology, while every
    // mover chooses its collision rule when it asks that topology for a path.
    public enum C3NavigationTraversalKind : byte
    {
        Land,
        Water
    }

    public struct C3UnitNavigationTraversal : IComponentData
    {
        public C3NavigationTraversalKind Kind;
    }

    public static class C3NavigationTraversalProfileResolver
    {
        public static C3NavigationTraversalProfile Resolve(
            C3NavigationTraversalKind kind)
        {
            if (kind == C3NavigationTraversalKind.Land)
            {
                return C3NavigationTraversalProfiles.Land;
            }
            if (kind == C3NavigationTraversalKind.Water)
            {
                return C3NavigationTraversalProfiles.Water;
            }

            throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }
}
