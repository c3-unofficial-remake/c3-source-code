// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Navigation
{
    // Around every water cell touching land or a bridge, land turns into
    // land border and water into water border. Both lie above the topology
    // priority, so no zone, link or trace spans a coast: land and water fall
    // into separate regions of the one topology. The original lays this
    // band before every topology build.
    //
    // It rewrites tags in place while it scans, columns outer, so a water
    // cell an earlier seed already bordered seeds nothing. That order decides
    // the band's shape; keep it. A second pass finds no seed.
    public static class C3ShoreBand
    {
        // The bridge tag and the shore band's width in navigation cells, in
        // the navigation map's encoding, which the gameplay data's vanilla
        // map tags must agree with (C3GameplayCatalogBuilder.VanillaMapTags).
        public const int BridgeTag = 10;
        public const int Radius = 3;

        // Row-major tags whose row 0 is the original's first collision row
        // (C3NavigationGridRowDirection.NegativeZ).
        public static void Stamp(int[] tags, int width, int height)
        {
            if (tags.Length != checked(width * height))
                throw new ArgumentException("The tags do not cover the grid.", nameof(tags));
            for (int column = 0; column < width; column++)
            {
                for (int row = 0; row < height; row++)
                {
                    if (tags[row * width + column] != C3NavigationTraversalProfiles.WaterTag ||
                        !TouchesLand(tags, width, height, column, row))
                    {
                        continue;
                    }

                    for (int dc = -Radius; dc <= Radius; dc++)
                    {
                        for (int dr = -Radius; dr <= Radius; dr++)
                        {
                            int c = column + dc;
                            int r = row + dr;
                            if (dc * dc + dr * dr >= Radius * Radius ||
                                (uint)c >= (uint)width || (uint)r >= (uint)height)
                            {
                                continue;
                            }

                            int index = r * width + c;
                            if (tags[index] == 0)
                                tags[index] = C3NavigationTraversalProfiles.LandBorderTag;
                            else if (tags[index] == C3NavigationTraversalProfiles.WaterTag)
                                tags[index] = C3NavigationTraversalProfiles.WaterBorderTag;
                        }
                    }
                }
            }
        }

        private static bool TouchesLand(int[] tags, int width, int height, int column, int row)
        {
            for (int dc = -1; dc <= 1; dc++)
            {
                for (int dr = -1; dr <= 1; dr++)
                {
                    int c = column + dc;
                    int r = row + dr;
                    if ((uint)c >= (uint)width || (uint)r >= (uint)height) continue;
                    int tag = tags[r * width + c];
                    if (tag == 0 || tag == BridgeTag || tag == C3Bridge.RampTag) return true;
                }
            }

            return false;
        }
    }
}
