// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;

namespace C3Gameplay
{
    public struct C3ExplosionParameters
    {
        public int MaximumSimulatedPoints;
        public float FragmentMinimumSeconds;
        public float FragmentMaximumSeconds;
        public float FragmentMaximumDistance;
        public float FragmentMean;
        public float FragmentStandardDeviation;
        public float FragmentGaussianClamp;
        public float TargetLimitRadius;
        public float DeathCellChance;
        public float CellSize;
        public float QuarterOffset;
        public float QuarterStride;
        public float DeathBaseHeight;
        public float DeathHeightOffset;
        public float DeathHeightScale;
        public float DeathDepthHeightScale;
        public int ShipEmissionCount;
        public float ShipOffset;
        public float ShipSpread;
        public float ShipHeight;
    }

    public sealed class C3ExplosionCatalog
    {
        public C3ExplosionCatalog(C3ExplosionParameters parameters, IReadOnlyList<C3ProjectileNodeDefinition> graph,
            IReadOnlyList<int> buildingNodes, IReadOnlyList<int> shipNodes, string deathFlash = "")
        {
            DeathFlash = deathFlash;
            Parameters = parameters;
            Graph = graph;
            BuildingNodes = buildingNodes;
            ShipNodes = shipNodes;
        }

        public C3ExplosionParameters Parameters { get; }
        public IReadOnlyList<C3ProjectileNodeDefinition> Graph { get; }
        public IReadOnlyList<int> BuildingNodes { get; }
        public IReadOnlyList<int> ShipNodes { get; }
        // The effect a dying building or ship flashes with; its other effects
        // are its death nodes' own (C3ProjectilePresentationDefinition).
        public string DeathFlash { get; }
    }
}
