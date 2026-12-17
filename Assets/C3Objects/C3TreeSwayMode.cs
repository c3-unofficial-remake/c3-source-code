// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;

namespace C3Objects
{
    // How the tree sway moves an object of the tree shader profile
    // (C3TreeSway.hlsl), which draws trees, fallen trunks, stumps and plants
    // alike: the shaders read it from the material (_C3TreeSwayMode).
    internal enum C3TreeSwayMode
    {
        Still = 0,
        // A standing tree: it bends about its foot as a stiff beam.
        Tree = 1,
        // Grass, bushes, flowers and reeds: each blade bends from the ground
        // under it.
        Plant = 2
    }

    // What of the scenery's plants an object is (C3ObjectCatalog.Vegetation).
    internal enum C3Vegetation
    {
        // Not a plant: a ruin, a well, a fence, whatever shader draws it.
        None,
        // Grass, bushes, flowers and reeds.
        Plant,
        // A tree, standing or fallen, or a stump.
        Wood
    }

    internal static class C3TreeSwayModes
    {
        // Model units a standing tree reaches up at least.
        private const float StandingHeight = 2f;

        // Only plants sway. Wood is a tree as long as it stands: at least
        // StandingHeight tall and taller than it reaches out from its axis.
        // A trunk lying on the ground or a stump stays still. model is the
        // model's own extent, z up with its foot at the origin.
        public static C3TreeSwayMode Of(C3Vegetation vegetation, Bounds model)
        {
            if (vegetation == C3Vegetation.None) return C3TreeSwayMode.Still;
            if (vegetation == C3Vegetation.Plant) return C3TreeSwayMode.Plant;
            float reach = Mathf.Max(Mathf.Max(-model.min.x, model.max.x), Mathf.Max(-model.min.y, model.max.y));
            return model.max.z >= StandingHeight && model.max.z >= reach ? C3TreeSwayMode.Tree : C3TreeSwayMode.Still;
        }
    }
}
