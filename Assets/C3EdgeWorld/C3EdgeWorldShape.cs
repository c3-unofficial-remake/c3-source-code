// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using System;
using System.Collections.Generic;
using C3Terrain;
using UnityEngine;

namespace C3EdgeWorld
{
    // The ground past the playable edge as a function of position. Right at
    // the border the map's slopes carry straight on, so the two meet without
    // a crease; farther out the map is mirrored across its edge, so the
    // skirt keeps the map's own hills, textures and scenery; farther still it
    // rises into mountains. Water that meets the border carries on at the
    // border's own depth, so the edge water shades as the map's does; away
    // from it the edge water does not show (WaterHeight), so no stray pond
    // stands past the edge. It depends only on the map, so the same map
    // always gives the same edge.
    internal sealed class C3EdgeWorldShape
    {
        // Water runs along the border shorter than this close over.
        internal const int MinimumChannelWidth = 8;
        // Within SlopeBand the border's slopes carry on; by MirrorBand the
        // mirrored map has taken over.
        internal const float SlopeBand = 1f;
        internal const float MirrorBand = 6f;
        // Mountains begin past the mirrored band.
        internal const float MountainStart = 16f;
        // Mountains never climb faster than this per unit outward, so a
        // camera at its lowest pitch over the skirt still clears them and
        // sees the map over them.
        internal const float MaximumRise = 0.28f;
        // They climb at most this per unit outward: a steeper rise faces the
        // sun along whole sides and lights up far brighter than the map.
        private const float MountainRise = 0.12f;
        private const float MountainHeight = 85f;
        // Ridges and relief this broad keep the mountains' slopes near the
        // map's own: steeper flanks light up far brighter than its ground.
        private const float RidgeScale = 110f;
        private const float ReliefScale = 170f;
        // Dry ground reads this far over the water level to the edge water.
        private const float DryMargin = 0.4f;
        // The mirror wanders by up to this much far out, so the skirt does
        // not read as a reflection.
        private const float MaximumWarp = 10f;
        private const float WarpRamp = 60f;
        private const int SmoothRadius = 3;
        // Past the edge, where the border's water ends wanders along the
        // border by up to this much per unit out, so its shores do not head
        // straight out; at most MaximumWander either way, so a channel never
        // reaches an inlet farther along.
        private const float BorderWander = 0.5f;
        private const float MaximumWander = 16f;

        private readonly C3Heightmap heightmap;
        private readonly float halfWidth;
        private readonly float halfHeight;
        private readonly int perimeter;
        // Per border vertex, clockwise from the north-west corner.
        private readonly float[] wetness;
        // The border's heights, smoothed along it: wet, its depth.
        private readonly float[] borderHeights;
        // Map vertices whose ground the skirt does not mirror
        // (C3EdgeWorldScenery.StampedVertices); null mirrors all.
        private readonly bool[]? stampedVertices;
        private readonly float seedX;
        private readonly float seedZ;

        internal C3EdgeWorldShape(C3Heightmap heightmap, IReadOnlyList<C3EdgeWater> water,
            bool[]? stampedVertices = null)
        {
            this.heightmap = heightmap;
            this.stampedVertices = stampedVertices;
            halfWidth = heightmap.Width * 0.5f;
            halfHeight = heightmap.Height * 0.5f;
            perimeter = 2 * (heightmap.Width + heightmap.Height);
            bool[] wet = new bool[perimeter];
            float[] heights = new float[perimeter];
            Dictionary<float, int> levels = new();
            uint hash = 2166136261;
            // A large map holds hundreds of thousands of fields; only those
            // reaching the border can hold a border vertex.
            List<C3EdgeWater> border = new();
            foreach (C3EdgeWater field in water)
            {
                if (field.Contains(-halfWidth, field.MinimumZ) || field.Contains(halfWidth, field.MinimumZ) ||
                    field.Contains(field.MinimumX, -halfHeight) || field.Contains(field.MinimumX, halfHeight))
                    border.Add(field);
            }

            for (int index = 0; index < perimeter; index++)
            {
                (int dataX, int dataY) = BorderVertex(index);
                float height = heightmap.GetHeight(dataX, dataY);
                heights[index] = height;
                float x = dataX - halfWidth;
                float z = dataY - halfHeight;
                foreach (C3EdgeWater field in border)
                {
                    if (field.Contains(x, z) && height < field.Level)
                    {
                        wet[index] = true;
                        levels[field.Level] = levels.TryGetValue(field.Level, out int count) ? count + 1 : 1;
                        break;
                    }
                }

                hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(height)) * 16777619;
            }

            seedX = (hash & 0xffff) * 0.37f;
            seedZ = (hash >> 16) * 0.37f;
            CloseShortRuns(wet);
            wetness = Smooth(Array.ConvertAll(wet, value => value ? 1f : 0f), SmoothRadius);
            borderHeights = Smooth(heights, SmoothRadius);
            float bestLevel = 0f;
            int bestCount = 0;
            foreach ((float level, int count) in levels)
            {
                if (count > bestCount || count == bestCount && level < bestLevel)
                {
                    (bestLevel, bestCount) = (level, count);
                }
            }

            WaterLevel = bestCount > 0 ? bestLevel : water.Count > 0 ? water[0].Level : null;
        }

        internal float HalfWidth => halfWidth;

        internal float HalfHeight => halfHeight;

        // The level of the water past the edge: that of the water meeting the
        // border, else of the map's first field; none on a dry map.
        internal float? WaterLevel { get; }

        internal float Distance(float x, float z)
        {
            float outsideX = Mathf.Max(Mathf.Abs(x) - halfWidth, 0f);
            float outsideZ = Mathf.Max(Mathf.Abs(z) - halfHeight, 0f);
            return Mathf.Sqrt(outsideX * outsideX + outsideZ * outsideZ);
        }

        // Past the edge by the farther of the two axes: the skirt's rings are
        // squares around the map.
        internal float SquareDistance(float x, float z) =>
            Mathf.Max(Mathf.Abs(x) - halfWidth, Mathf.Abs(z) - halfHeight, 0f);

        internal float Height(float x, float z)
        {
            float distance = Distance(x, z);
            if (distance <= 0f)
            {
                return heightmap.SampleHeight(x, z);
            }

            (float mirrorX, float mirrorZ) = Mirror(x, z, distance);
            float relief = Mathf.Lerp(
                SlopeHeight(x, z),
                heightmap.SampleHeight(mirrorX, mirrorZ),
                Mathf.SmoothStep(0f, 1f, (distance - SlopeBand) / (MirrorBand - SlopeBand)));
            float border = WanderingBorder(x, z, distance);
            float wet = Sample(wetness, border);
            float land = relief + Mountain(x, z, distance) * (1f - wet);
            if (wet <= 0f || WaterLevel is null)
            {
                return land;
            }

            // Water that meets the border carries on no shallower than the
            // border is deep, whatever the mirror brings back: its shallows
            // and islands sink to that depth, its deeper water stays. It takes
            // over across the mirrored band, so the border meets the map.
            // A hard min: the water's look turns on depth near a metre, and
            // a smooth one would sink equal depths.
            float carried = Mathf.Min(land, Sample(borderHeights, border));
            return Mathf.Lerp(land, carried, wet * WaterRules(distance));
        }

        // The ground as the edge water reads it for its depth and clip: the
        // ground itself where the border's water carries on, over the water
        // elsewhere. Dips the mirror brings back from the map stay dry ground
        // instead of standing as ponds.
        internal float WaterHeight(float x, float z)
        {
            float height = Height(x, z);
            if (WaterLevel is not float level || Distance(x, z) <= 0f)
            {
                return height;
            }

            float distance = Distance(x, z);
            float dry = Mathf.Max(height, level + DryMargin);
            float edge = Mathf.Lerp(dry, height, Sample(wetness, WanderingBorder(x, z, distance)));
            return Mathf.Lerp(height, edge, WaterRules(distance));
        }

        // How far the edge's own water rules have taken over: they grow
        // across the mirrored band, so the map's water meets the border
        // unchanged and no shore or shallows end in a line along it.
        private static float WaterRules(float distance) => Mathf.SmoothStep(0f, 1f, distance / MirrorBand);

        // The border position a point past the edge takes its water from:
        // the one it faces, wandering farther along the border the farther
        // out it lies.
        private float WanderingBorder(float x, float z, float distance)
        {
            float reach = Mathf.Min(BorderWander * distance, MaximumWander);
            return Border(x, z) + (Noise(x / 53f + seedZ, z / 53f - seedX) - 0.5f) * 2f * reach;
        }

        // The map's own normal rule (C3TerrainBuilder): central differences
        // one cell apart, so the skirt shades as the map does, even where its
        // mesh is coarse.
        internal Vector3 Normal(float x, float z)
        {
            float gradientX = (Height(x + 1f, z) - Height(x - 1f, z)) * 0.5f;
            float gradientZ = (Height(x, z + 1f) - Height(x, z - 1f)) * 0.5f;
            return new Vector3(-gradientX, 1f, -gradientZ).normalized;
        }

        // The terrain material at a vertex past the edge: the mirrored map
        // vertex's. Materials belong to vertices, as the generator paints them
        // (C3GeneratorKernels): a cell holds its top-left,
        // bottom-left, top-right and bottom-right corners in that order.
        internal (int Tile, C3CellSeason Shown) Material(float x, float z)
        {
            int width = heightmap.Width;
            int height = heightmap.Height;
            (int vertexX, int vertexY) = MirroredVertex(x, z);
            C3TerrainCell cell;
            if (vertexX < width && vertexY < height) return ((cell = heightmap.GetCell(vertexX, vertexY)).Material0, heightmap.Shown(cell.Season));
            if (vertexX < width) return ((cell = heightmap.GetCell(vertexX, vertexY - 1)).Material1, heightmap.Shown(cell.Season));
            if (vertexY < height) return ((cell = heightmap.GetCell(vertexX - 1, vertexY)).Material2, heightmap.Shown(cell.Season));
            return ((cell = heightmap.GetCell(vertexX - 1, vertexY - 1)).Material3, heightmap.Shown(cell.Season));
        }

        // Whether the mirrored vertex lies under a stamp the edge leaves out.
        internal bool Stamped(float x, float z)
        {
            if (stampedVertices == null) return false;
            (int vertexX, int vertexY) = MirroredVertex(x, z);
            return stampedVertices[vertexX * (heightmap.Height + 1) + vertexY];
        }

        private (int X, int Y) MirroredVertex(float x, float z)
        {
            (float mirrorX, float mirrorZ) = Mirror(x, z, Distance(x, z));
            return (Mathf.Clamp(Mathf.RoundToInt(mirrorX + halfWidth), 0, heightmap.Width),
                Mathf.Clamp(Mathf.RoundToInt(halfHeight - mirrorZ), 0, heightmap.Height));
        }

        // The mirrored map cell's alpha variant, whose parity picks the tile set.
        internal byte Variant(float x, float z)
        {
            (int cellX, int cellY) = MirroredCell(x, z);
            return heightmap.GetCell(cellX, cellY).Variant;
        }

        // The map cell whose ground a point past the edge shows.
        internal (int X, int Y) MirroredCell(float x, float z)
        {
            (float mirrorX, float mirrorZ) = Mirror(x, z, Distance(x, z));
            return (Mathf.Clamp(Mathf.FloorToInt(mirrorX + halfWidth), 0, heightmap.Width - 1),
                Mathf.Clamp(Mathf.FloorToInt(halfHeight - mirrorZ), 0, heightmap.Height - 1));
        }

        // The map point a point past the edge mirrors, wandering a little
        // more the farther out it lies.
        internal (float X, float Z) Mirror(float x, float z, float distance)
        {
            (float offsetX, float offsetZ) = Warp(x, z, distance);
            return (Fold(x + offsetX, halfWidth), Fold(z + offsetZ, halfHeight));
        }

        internal (float X, float Z) Warp(float x, float z, float distance)
        {
            float ramp = Mathf.SmoothStep(0f, 1f, (distance - MirrorBand) / WarpRamp);
            if (ramp <= 0f)
            {
                return (0f, 0f);
            }

            float reach = MaximumWarp * ramp * ramp;
            return ((Noise(x / 53f + seedX, z / 53f) - 0.5f) * 2f * reach,
                (Noise(x / 53f - 19f, z / 53f + seedZ) - 0.5f) * 2f * reach);
        }

        // A coordinate mirrored back into the map, again and again past it.
        internal static float Fold(float value, float half)
        {
            float period = 4f * half;
            float t = Mathf.Repeat(value + half, period);
            return t <= 2f * half ? t - half : 3f * half - t;
        }

        // The map continued so its slope carries on across each edge: an odd
        // reflection, whose one-cell central difference at the border equals
        // the map's own one-sided normal there.
        private float SlopeHeight(float x, float z)
        {
            float AcrossZ(float atX)
            {
                if (z > halfHeight) return 2f * Map(atX, halfHeight) - Map(atX, 2f * halfHeight - z);
                if (z < -halfHeight) return 2f * Map(atX, -halfHeight) - Map(atX, -2f * halfHeight - z);
                return Map(atX, z);
            }

            if (x > halfWidth) return 2f * AcrossZ(halfWidth) - AcrossZ(2f * halfWidth - x);
            if (x < -halfWidth) return 2f * AcrossZ(-halfWidth) - AcrossZ(-2f * halfWidth - x);
            return AcrossZ(x);
        }

        private float Map(float x, float z) => heightmap.SampleHeight(x, z);

        // Rises past the mirrored band under an envelope no steeper than
        // MountainRise; ridges and valleys vary it within.
        private float Mountain(float x, float z, float distance)
        {
            float rise = Mathf.Max(distance - MountainStart, 0f);
            if (rise <= 0f)
            {
                return 0f;
            }

            float envelope = MountainHeight * (1f - Mathf.Exp(-MountainRise * rise / MountainHeight));
            float ridge = 1f - Mathf.Abs(Fbm(x / RidgeScale - 3f, z / RidgeScale + 11f) * 2f - 1f);
            float relief = Fbm(x / ReliefScale, z / ReliefScale);
            return envelope * Mathf.Clamp01(0.2f + 0.45f * relief + 0.45f * ridge * ridge);
        }

        // The nearest border vertex, as a position clockwise around the
        // perimeter from the north-west corner.
        internal float Border(float x, float z)
        {
            float clampedX = Mathf.Clamp(x, -halfWidth, halfWidth);
            float clampedZ = Mathf.Clamp(z, -halfHeight, halfHeight);
            float north = halfHeight - clampedZ;
            float east = halfWidth - clampedX;
            float south = clampedZ + halfHeight;
            float west = clampedX + halfWidth;
            float nearest = Mathf.Min(Mathf.Min(north, east), Mathf.Min(south, west));
            int width = heightmap.Width;
            int height = heightmap.Height;
            if (nearest == north) return clampedX + halfWidth;
            if (nearest == east) return width + (halfHeight - clampedZ);
            if (nearest == south) return width + height + (halfWidth - clampedX);
            return 2 * width + height + (clampedZ + halfHeight);
        }

        private (int X, int Y) BorderVertex(int index)
        {
            int width = heightmap.Width;
            int height = heightmap.Height;
            if (index < width) return (index, height);
            index -= width;
            if (index < height) return (width, height - index);
            index -= height;
            if (index < width) return (width - index, 0);
            index -= width;
            return (0, index);
        }

        private float Sample(float[] values, float u)
        {
            float wrapped = Mathf.Repeat(u, perimeter);
            int first = Mathf.FloorToInt(wrapped);
            float t = wrapped - first;
            return Mathf.Lerp(values[first % perimeter], values[(first + 1) % perimeter], t);
        }

        private void CloseShortRuns(bool[] wet)
        {
            int start = Array.IndexOf(wet, false);
            if (start < 0)
            {
                return;
            }

            // Walk the loop from a dry vertex, so a run across the start joins up.
            int runLength = 0;
            for (int step = 1; step <= perimeter; step++)
            {
                int index = (start + step) % perimeter;
                if (wet[index])
                {
                    runLength++;
                    continue;
                }

                if (runLength > 0 && runLength < MinimumChannelWidth)
                {
                    for (int back = 1; back <= runLength; back++)
                    {
                        wet[(index - back + perimeter) % perimeter] = false;
                    }
                }

                runLength = 0;
            }
        }

        private float[] Smooth(float[] values, int radius)
        {
            float[] result = new float[values.Length];
            float sum = 0f;
            for (int offset = -radius; offset <= radius; offset++)
            {
                sum += values[(offset + perimeter) % perimeter];
            }

            for (int index = 0; index < perimeter; index++)
            {
                result[index] = sum / (2 * radius + 1);
                sum += values[(index + radius + 1) % perimeter] - values[(index - radius + perimeter) % perimeter];
            }

            return result;
        }

        private float Fbm(float x, float z)
        {
            float sum = 0f;
            float amplitude = 0.5f;
            float total = 0f;
            for (int octave = 0; octave < 3; octave++)
            {
                sum += Noise(x + seedX, z + seedZ) * amplitude;
                total += amplitude;
                x = x * 2.03f + 13.1f;
                z = z * 2.03f - 7.7f;
                amplitude *= 0.5f;
            }

            return sum / total;
        }

        // Smooth value noise in [0, 1] from an integer hash: the same on every
        // machine and run.
        internal static float Noise(float x, float z)
        {
            int cellX = Mathf.FloorToInt(x);
            int cellZ = Mathf.FloorToInt(z);
            float fractionX = x - cellX;
            float fractionZ = z - cellZ;
            float smoothX = fractionX * fractionX * (3f - 2f * fractionX);
            float smoothZ = fractionZ * fractionZ * (3f - 2f * fractionZ);
            float lower = Mathf.Lerp(Hash(cellX, cellZ), Hash(cellX + 1, cellZ), smoothX);
            float upper = Mathf.Lerp(Hash(cellX, cellZ + 1), Hash(cellX + 1, cellZ + 1), smoothX);
            return Mathf.Lerp(lower, upper, smoothZ);
        }

        internal static float Hash(int x, int z)
        {
            uint value = unchecked((uint)x * 374761393u + (uint)z * 668265263u);
            value = (value ^ (value >> 13)) * 1274126177u;
            value ^= value >> 16;
            return (value & 0xffffff) / (float)0xffffff;
        }
    }

    // A water field in Unity coordinates.
    internal readonly struct C3EdgeWater
    {
        internal C3EdgeWater(float minimumX, float maximumX, float minimumZ, float maximumZ, float level)
        {
            MinimumX = minimumX;
            MaximumX = maximumX;
            MinimumZ = minimumZ;
            MaximumZ = maximumZ;
            Level = level;
        }

        internal float MinimumX { get; }
        internal float MaximumX { get; }
        internal float MinimumZ { get; }
        internal float MaximumZ { get; }
        internal float Level { get; }

        internal bool Contains(float x, float z) =>
            x >= MinimumX - 0.01f && x <= MaximumX + 0.01f &&
            z >= MinimumZ - 0.01f && z <= MaximumZ + 0.01f;
    }
}
