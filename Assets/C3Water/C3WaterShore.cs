// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Terrain;
using UnityEngine;

namespace C3Water
{
    internal static class C3WaterShore
    {
        private const int BucketSize = 64;
        private const int MaximumReach = 5;

        internal static async ValueTask AddAsync(
            List<(Rect Bounds, float Level, C3WaterBuilder.WaterMeshBatch Batch)> fields,
            C3Heightmap ground, C3FrameBudget? budget, CancellationToken cancellationToken,
            HashSet<Vector2Int>? shoreCells)
        {
            Vector2 half = new(ground.Width * 0.5f, ground.Height * 0.5f);
            var footprints = new Dictionary<Vector2Int, List<Rect>>();
            var shorePatches = new Dictionary<Vector2Int, List<ShorePatch>>();
            var shore = new Queue<(Vector2Int Cell, ShorePatch Patch)>();
            var sources = fields.OrderByDescending(field => field.Level).Select(field =>
            {
                Rect bounds = field.Bounds;
                bounds.position += half;
                int left = Mathf.CeilToInt(bounds.xMin) - MaximumReach;
                int bottom = Mathf.CeilToInt(bounds.yMin) - MaximumReach;
                int right = Mathf.FloorToInt(bounds.xMax) + MaximumReach;
                int top = Mathf.FloorToInt(bounds.yMax) + MaximumReach;
                return (Bounds: bounds, field.Level, field.Batch, Limit: new RectInt(left, bottom, right - left, top - bottom));
            }).ToArray();

            foreach (var (bounds, _, _, _) in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int left = Mathf.Max(0, Mathf.FloorToInt(bounds.xMin / BucketSize));
                int bottom = Mathf.Max(0, Mathf.FloorToInt(bounds.yMin / BucketSize));
                int right = Mathf.Min(Mathf.CeilToInt(ground.Width / (float)BucketSize), Mathf.CeilToInt(bounds.xMax / BucketSize));
                int top = Mathf.Min(Mathf.CeilToInt(ground.Height / (float)BucketSize), Mathf.CeilToInt(bounds.yMax / BucketSize));
                for (int x = left; x < right; x++)
                    for (int z = bottom; z < top; z++)
                        Bucket(footprints, new Vector2Int(x, z)).Add(bounds);
                if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
            }

            // Finish the higher field's lap first. Lower water cannot cover
            // all the bank a higher surface reaches.
            for (int index = 0; index < sources.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Rect field = sources[index].Bounds;
                int left = Mathf.Max(0, Mathf.CeilToInt(field.xMin) - 1);
                int bottom = Mathf.Max(0, Mathf.CeilToInt(field.yMin) - 1);
                int right = Mathf.Min(ground.Width, Mathf.FloorToInt(field.xMax) + 1) - 1;
                int top = Mathf.Min(ground.Height, Mathf.FloorToInt(field.yMax) + 1) - 1;
                if (left > right || bottom > top) continue;

                var source = new ShorePatch(field, 0f, Vector2.zero);
                for (int z = bottom; z <= top; z++)
                {
                    Enter(new Vector2Int(left, z), source, index);
                    if (right != left) Enter(new Vector2Int(right, z), source, index);
                }
                for (int x = left + 1; x < right; x++)
                {
                    Enter(new Vector2Int(x, bottom), source, index);
                    if (top != bottom) Enter(new Vector2Int(x, top), source, index);
                }
                while (shore.Count != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (cell, area) = shore.Dequeue();
                    Enter(cell, area, index);
                    Enter(cell + Vector2Int.left, area, index);
                    Enter(cell + Vector2Int.right, area, index);
                    Enter(cell + Vector2Int.down, area, index);
                    Enter(cell + Vector2Int.up, area, index);
                    if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
                }
                if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
            }

            void Enter(Vector2Int cell, ShorePatch from, int field)
            {
                if ((uint)cell.x >= (uint)ground.Width || (uint)cell.y >= (uint)ground.Height) return;
                var (_, level, batch, limit) = sources[field];
                if (!limit.Contains(cell)) return;
                shoreCells?.Add(cell);
                if (!shorePatches.TryGetValue(cell, out var patches))
                {
                    var areas = new List<Rect> { new(cell.x, cell.y, 1f, 1f) };
                    if (footprints.TryGetValue(new Vector2Int(cell.x / BucketSize, cell.y / BucketSize), out var occupied))
                        foreach (Rect bounds in occupied)
                        {
                            Subtract(areas, bounds);
                            if (areas.Count == 0) break;
                        }
                    patches = CellPatches(cell, areas, ground);
                    shorePatches.Add(cell, patches);
                }
                foreach (ShorePatch patch in patches)
                {
                    int previousField = patch.LastField;
                    if (previousField == field || !patch.TouchesBelow(from, level)) continue;
                    patch.LastField = field;
                    // This field can reach its own shore beyond an earlier
                    // field's lap wherever the crossings are still submerged.
                    shore.Enqueue((cell, patch));
                    if (previousField < 0) patch.Draw(batch, level, ground, half);
                }
            }
        }

        private static List<ShorePatch> CellPatches(Vector2Int cell, List<Rect> areas, C3Heightmap ground)
        {
            var patches = new List<ShorePatch>(areas.Count);
            if (areas.Count == 0) return patches;
            int x = cell.x, z = cell.y;
            float southWest = ground.GetHeight(x, z), southEast = ground.GetHeight(x + 1, z);
            float northWest = ground.GetHeight(x, z + 1), northEast = ground.GetHeight(x + 1, z + 1);
            Vector2 lowerSlope = new(southEast - southWest, northWest - southWest);
            Vector2 upperSlope = new(northEast - northWest, northEast - southEast);
            float diagonal = x + z + 1;
            foreach (Rect area in areas)
            {
                float lowerHeight = southWest + Vector2.Dot(lowerSlope, area.min - new Vector2(x, z));
                float upperHeight = northEast + Vector2.Dot(upperSlope, area.min - new Vector2(x + 1, z + 1));
                float minSum = area.xMin + area.yMin, maxSum = area.xMax + area.yMax;
                // The terrain mesh joins the north-west and south-east vertices.
                // A folded cell can have a dry diagonal between two low corners.
                if (lowerSlope.Equals(upperSlope) || maxSum <= diagonal)
                    patches.Add(new ShorePatch(area, lowerHeight, lowerSlope));
                else if (minSum >= diagonal)
                    patches.Add(new ShorePatch(area, upperHeight, upperSlope));
                else
                {
                    patches.Add(new ShorePatch(area, lowerHeight, lowerSlope, maximumSum: diagonal));
                    patches.Add(new ShorePatch(area, upperHeight, upperSlope, minimumSum: diagonal));
                }
            }
            return patches;
        }

        private sealed class ShorePatch
        {
            private readonly Rect bounds;
            private readonly float heightAtMin;
            private readonly Vector2 slope;
            private readonly float minimumSum;
            private readonly float maximumSum;

            public ShorePatch(Rect bounds, float heightAtMin, Vector2 slope,
                float minimumSum = float.NegativeInfinity, float maximumSum = float.PositiveInfinity)
            {
                this.bounds = bounds;
                this.heightAtMin = heightAtMin;
                this.slope = slope;
                this.minimumSum = minimumSum;
                this.maximumSum = maximumSum;
            }

            public int LastField { get; set; } = -1;

            public bool TouchesBelow(ShorePatch from, float level)
            {
                float left = Mathf.Max(bounds.xMin, from.bounds.xMin), right = Mathf.Min(bounds.xMax, from.bounds.xMax);
                float bottom = Mathf.Max(bounds.yMin, from.bounds.yMin), top = Mathf.Min(bounds.yMax, from.bounds.yMax);
                if (left > right || bottom > top) return false;
                float min = Mathf.Max(left + bottom, Mathf.Max(minimumSum, from.minimumSum));
                float max = Mathf.Min(right + top, Mathf.Min(maximumSum, from.maximumSum));
                if (min > max) return false;

                // On this terrain plane the lowest point is at a corner or
                // where the common edge meets the diagonal. Ground above
                // the water plane wins the depth test.
                float x = slope.x < 0f ? right : left, z = slope.y < 0f ? top : bottom;
                float sum = x + z;
                if (sum < min || sum > max)
                {
                    sum = Mathf.Clamp(sum, min, max);
                    x = slope.x >= slope.y ? Mathf.Max(left, sum - top) : Mathf.Min(right, sum - bottom);
                    z = sum - x;
                }
                return heightAtMin + Vector2.Dot(slope, new Vector2(x, z) - bounds.min) < level;
            }

            public void Draw(C3WaterBuilder.WaterMeshBatch batch, float level, C3Heightmap ground, Vector2 half)
            {
                bool upper = float.IsPositiveInfinity(maximumSum);
                if (upper && float.IsNegativeInfinity(minimumSum))
                {
                    Rect world = bounds;
                    world.position -= half;
                    batch.Add(world, level, ground, waveLap: true);
                    return;
                }

                float diagonal = upper ? minimumSum : maximumSum;
                float side = upper ? -1f : 1f;
                Span<Vector2> corners = stackalloc Vector2[4]
                {
                    new(bounds.xMin, bounds.yMax), bounds.max, new(bounds.xMax, bounds.yMin), bounds.min
                };
                Span<Vector2> polygon = stackalloc Vector2[5];
                int count = 0;
                Vector2 previous = corners[3];
                float before = (previous.x + previous.y - diagonal) * side;
                foreach (Vector2 corner in corners)
                {
                    float after = (corner.x + corner.y - diagonal) * side;
                    if (before < 0f && after > 0f || before > 0f && after < 0f)
                        polygon[count++] = Vector2.LerpUnclamped(previous, corner, before / (before - after)) - half;
                    if (after <= 0f) polygon[count++] = corner - half;
                    previous = corner;
                    before = after;
                }
                batch.AddLap(polygon[..count], level, ground);
            }
        }

        private static List<Rect> Bucket(Dictionary<Vector2Int, List<Rect>> buckets, Vector2Int position)
        {
            if (!buckets.TryGetValue(position, out var areas))
                buckets.Add(position, areas = new List<Rect>());
            return areas;
        }

        private static void Subtract(List<Rect> pieces, Rect occupied)
        {
            for (int index = pieces.Count - 1; index >= 0; index--)
            {
                Rect piece = pieces[index];
                if (!piece.Overlaps(occupied)) continue;
                pieces.RemoveAt(index);
                float left = Mathf.Max(piece.xMin, occupied.xMin), right = Mathf.Min(piece.xMax, occupied.xMax);
                Add(piece.xMin, piece.yMin, left, piece.yMax);
                Add(right, piece.yMin, piece.xMax, piece.yMax);
                Add(left, piece.yMin, right, Mathf.Min(piece.yMax, occupied.yMin));
                Add(left, Mathf.Max(piece.yMin, occupied.yMax), right, piece.yMax);
            }

            void Add(float left, float bottom, float right, float top)
            {
                if (left < right && bottom < top) pieces.Add(Rect.MinMaxRect(left, bottom, right, top));
            }
        }
    }
}
