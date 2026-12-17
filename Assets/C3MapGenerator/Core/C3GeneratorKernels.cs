// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using C3MapGenerator.IO;

namespace C3MapGenerator
{
    // The bulk operations of the generator API and of the
    // editor's pattern placement: whole-grid loops over flat row-major
    // grids, row 0 the original's first (north). Heights have a sample a
    // vertex, (width + 1) by (height + 1); tiles four bytes a cell, its
    // top-left, bottom-left, top-right and bottom-right corners;
    // navigation one tag a half cell, 2 width by 2 height.
    internal static class C3GeneratorKernels
    {
        internal static Span<T> Flat<T>(T[,] grid) where T : struct =>
            grid.Length == 0 ? Span<T>.Empty : MemoryMarshal.CreateSpan(ref grid[0, 0], grid.Length);

        // A mask image's start markers in the original's scan order, top
        // row first, at most maximum: each 8-connected blob of marker pixels
        // is one marker at its first pixel. The original reads only pure
        // white, every pixel a marker, so 4pl_mask_mediterranean_51's
        // two-pixel marker seats two players on top of each other there;
        // two stock masks, 8pl_mask_continents_8 and _9, carry their
        // eighth marker as a filtered grey dot instead.
        // clear takes the markers out of the image, as the map reads it.
        internal static List<(int X, int Y)> StartMarkers(Span<byte> rgba, int width, int height, bool clear, int maximum = 8)
        {
            byte[] marks = new byte[width * height];
            for (int index = 0; index < marks.Length; index++)
            {
                byte red = rgba[index * 4];
                if (red < 128 || red != rgba[index * 4 + 1] || red != rgba[index * 4 + 2]) continue;
                marks[index] = 1;
                if (clear) rgba[index * 4] = rgba[index * 4 + 1] = rgba[index * 4 + 2] = 0;
            }

            var markers = new List<(int, int)>();
            foreach (uint first in Components(marks, width, height))
                if (markers.Count < maximum) markers.Add(((int)(first % (uint)width), (int)(first / (uint)width)));
            return markers;
        }

        // The objects a pattern stands at a point, added to objects. One on
        // the ground is listed in grounded and has no height yet; collidable
        // keeps the places taken by objects that collide.
        internal static void StampObjects(GeneratorPattern pattern, float x, float z, C3GeneratorFileReader files,
            HashSet<(float, float)> collidable, List<GeneratedEnvironmentObject> objects, List<int> grounded)
        {
            if (!pattern.GameObjectsStand) return;
            float centerX = x + pattern.OffsetX, centerZ = z + pattern.OffsetZ;
            (int left, int top) = Corner(pattern, centerX, centerZ);
            float objectsX = pattern.ObjectsOffset ? centerX : (left + left + pattern.Width - 1) * .5f;
            float objectsZ = pattern.ObjectsOffset ? centerZ : (top + top + pattern.Height - 1) * .5f;
            foreach (GeneratorPatternObject source in pattern.Objects)
            {
                float objectX = objectsX + source.Position.X * pattern.ObjectsScale;
                float objectZ = objectsZ + source.Position.Z * pattern.ObjectsScale;
                if (files.IsCollisionEnabled(source.Basename) && !collidable.Add((objectX, objectZ))) continue;
                GeneratorVector3 scale = files.ScaleMidpoint(source.Basename, source.Scaling.X * pattern.ObjectsScale,
                    source.Scaling.Y * pattern.ObjectsScale, source.Scaling.Z * pattern.ObjectsScale);
                if (!pattern.ObjectsHeightOffset) grounded.Add(objects.Count);
                objects.Add(new GeneratedEnvironmentObject(source.Race, source.Basename, objectX,
                    pattern.ObjectsHeightOffset ? source.Position.Y * pattern.ObjectsScale * pattern.HeightFieldScale : 0f, objectZ,
                    source.Up.X, source.Up.Z, scale.X, scale.Y, scale.Z));
            }
        }

        // The shore band on a world's collision, indexed [column, row].
        internal static byte[,] ShoreBand(byte[,] collision)
        {
            int width = collision.GetLength(0), height = collision.GetLength(1);
            int[] tags = new int[checked(width * height)];
            for (int row = 0; row < height; row++)
                for (int column = 0; column < width; column++) tags[row * width + column] = collision[column, row];
            C3Navigation.C3ShoreBand.Stamp(tags, width, height);
            for (int row = 0; row < height; row++)
                for (int column = 0; column < width; column++) collision[column, row] = (byte)tags[row * width + column];
            return collision;
        }

        // The original scales a mask to the map by walking the larger of
        // the two, so a shrunk mask keeps its last pixel of each cell and a
        // stretched one repeats pixels.
        internal static void Resample(Span<byte> target, int width, int height, ReadOnlySpan<byte> source, int sourceWidth,
            int sourceHeight, int bytes)
        {
            if (sourceWidth > width)
            {
                for (int sy = 0; sy < sourceHeight; sy++)
                    for (int sx = 0; sx < sourceWidth; sx++)
                    {
                        int x = (int)Math.Floor(sx / (float)sourceWidth * width), y = (int)Math.Floor(sy / (float)sourceHeight * height);
                        source.Slice((sy * sourceWidth + sx) * bytes, bytes).CopyTo(target.Slice((y * width + x) * bytes, bytes));
                    }
                return;
            }

            for (int y = 0; y < height; y++)
            {
                int sy = (int)Math.Floor(y / (float)height * sourceHeight);
                for (int x = 0; x < width; x++)
                {
                    int sx = (int)Math.Floor(x / (float)width * sourceWidth);
                    source.Slice((sy * sourceWidth + sx) * bytes, bytes).CopyTo(target.Slice((y * width + x) * bytes, bytes));
                }
            }
        }

        // Each sample through a table of 256 values; a source smaller than
        // the target is read at its edge. mode: 0 sets, 1 adds, 2 multiplies.
        internal static void Lookup(Span<float> target, int width, int height, ReadOnlySpan<byte> source, int sourceWidth,
            int sourceHeight, int stride, int channel, ReadOnlySpan<float> table, int mode)
        {
            for (int y = 0; y < height; y++)
            {
                int row = Math.Min(y, sourceHeight - 1) * sourceWidth;
                for (int x = 0; x < width; x++)
                {
                    float value = table[source[(row + Math.Min(x, sourceWidth - 1)) * stride + channel]];
                    ref float cell = ref target[y * width + x];
                    cell = mode == 0 ? value : mode == 1 ? cell + value : cell * value;
                }
            }
        }

        // One relaxation toward the mean of the four diagonal neighbours, in
        // place and in scan order as the original's passes run, of every
        // inner sample within [low, high] the mask admits.
        internal static void Smooth(Span<float> grid, int width, int height, float factor, float low, float high, int passes,
            ReadOnlySpan<byte> mask, int maskWidth)
        {
            for (int pass = 0; pass < passes; pass++)
                for (int y = 1; y < height - 1; y++)
                    for (int x = 1; x < width - 1; x++)
                    {
                        int at = y * width + x;
                        float current = grid[at];
                        if (current < low || current > high || maskWidth > 0 && mask[y * maskWidth + x] == 0) continue;
                        float top = (grid[at - width - 1] + grid[at - width + 1]) / 2;
                        float bottom = (grid[at + width - 1] + grid[at + width + 1]) / 2;
                        grid[at] = current + ((top + bottom) / 2 - current) * factor;
                    }
        }

        // Whether any cell within radius of each cell is set.
        internal static void Grow(Span<byte> target, ReadOnlySpan<byte> source, int width, int height, int radius)
        {
            int stride = width + 1;
            int[] sums = new int[checked((height + 1) * stride)];
            for (int y = 0; y < height; y++)
            {
                int row = 0;
                for (int x = 0; x < width; x++)
                {
                    if (source[y * width + x] != 0) row++;
                    sums[(y + 1) * stride + x + 1] = sums[y * stride + x + 1] + row;
                }
            }

            for (int y = 0; y < height; y++)
            {
                int top = Math.Max(y - radius, 0) * stride, bottom = (Math.Min(y + radius, height - 1) + 1) * stride;
                for (int x = 0; x < width; x++)
                {
                    int left = Math.Max(x - radius, 0), right = Math.Min(x + radius, width - 1) + 1;
                    target[y * width + x] = sums[bottom + right] - sums[top + right] - sums[bottom + left] + sums[top + left] > 0
                        ? (byte)1 : (byte)0;
                }
            }
        }

        // A grid of blocks: whether any sample of a block, and reach
        // samples past it, is set. The target is ceil(width / block) wide.
        internal static void Reduce(Span<byte> target, ReadOnlySpan<byte> source, int width, int height, int block, int reach,
            int stride, int channel)
        {
            int columns = (width + block - 1) / block, rows = (height + block - 1) / block;
            for (int by = 0; by < rows; by++)
                for (int bx = 0; bx < columns; bx++)
                {
                    int right = Math.Min(bx * block + block - 1 + reach, width - 1);
                    int bottom = Math.Min(by * block + block - 1 + reach, height - 1);
                    byte any = 0;
                    for (int y = by * block; y <= bottom && any == 0; y++)
                        for (int x = bx * block; x <= right; x++)
                            if (source[(y * width + x) * stride + channel] != 0) { any = 1; break; }
                    target[by * columns + bx] = any;
                }
        }

        // The vertices whose slope, by central differences, is longer than
        // a minimum; the original paints only those.
        internal static List<uint> FindSlopes(ReadOnlySpan<float> heights, int width, int height, float minimum)
        {
            var found = new List<uint>();
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    float dx = heights[y * width + Math.Max(x - 1, 0)] - heights[y * width + Math.Min(x + 1, width - 1)];
                    float dz = heights[Math.Max(y - 1, 0) * width + x] - heights[Math.Min(y + 1, height - 1) * width + x];
                    if (MathF.Sqrt(dx * dx + dz * dz) > minimum) found.Add((uint)(y * width + x));
                }
            return found;
        }

        // The first cell, in scan order, of each 8-connected blob of set cells.
        internal static List<uint> Components(ReadOnlySpan<byte> mask, int width, int height)
        {
            var found = new List<uint>();
            bool[] visited = new bool[width * height];
            var blob = new Stack<int>();
            for (int start = 0; start < visited.Length; start++)
            {
                if (mask[start] == 0 || visited[start]) continue;
                visited[start] = true;
                found.Add((uint)start);
                blob.Push(start);
                while (blob.Count > 0)
                {
                    int at = blob.Pop(), bx = at % width, by = at / width;
                    for (int ny = Math.Max(by - 1, 0); ny <= Math.Min(by + 1, height - 1); ny++)
                        for (int nx = Math.Max(bx - 1, 0); nx <= Math.Min(bx + 1, width - 1); nx++)
                        {
                            int next = ny * width + nx;
                            if (mask[next] == 0 || visited[next]) continue;
                            visited[next] = true;
                            blob.Push(next);
                        }
                }
            }
            return found;
        }

        // Sets every cell connected to a cell through cells of its value;
        // returns how many.
        internal static int Flood(Span<byte> mask, int width, int height, int x, int y, byte value, bool diagonal)
        {
            byte from = mask[y * width + x];
            if (from == value) return 0;
            int count = 0;
            var open = new Stack<int>();
            mask[y * width + x] = value;
            open.Push(y * width + x);
            while (open.Count > 0)
            {
                int at = open.Pop(), cx = at % width, cy = at / width;
                count++;
                for (int ny = Math.Max(cy - 1, 0); ny <= Math.Min(cy + 1, height - 1); ny++)
                    for (int nx = Math.Max(cx - 1, 0); nx <= Math.Min(cx + 1, width - 1); nx++)
                    {
                        if (!diagonal && nx != cx && ny != cy) continue;
                        int next = ny * width + nx;
                        if (mask[next] != from) continue;
                        mask[next] = value;
                        open.Push(next);
                    }
            }
            return count;
        }

        // Gives every zero cell the value of its nearest set cell, nearest by
        // steps across zero cells, through only the cells set in costs where
        // given, a step into a cell costing its value; returns how many cells
        // stay zero. Uneven costs bend the borders between values.
        internal static int Spread(Span<byte> grid, int width, int height, ReadOnlySpan<byte> costs)
        {
            // Dial's buckets: a step costs at most 255, so 256 buckets in turn hold every distance still open.
            var buckets = new List<int>[256];
            for (int index = 0; index < buckets.Length; index++) buckets[index] = new List<int>();
            var distance = new int[width * height];
            Array.Fill(distance, int.MaxValue);
            int filled = 0, open = 0;
            for (int at = 0; at < width * height; at++)
                if (grid[at] != 0)
                {
                    distance[at] = 0;
                    buckets[0].Add(at);
                    filled++;
                    open++;
                }
            Span<int> around = stackalloc int[4];
            for (int reached = 0; open > 0; reached++)
            {
                List<int> bucket = buckets[reached & 255];
                for (int item = 0; item < bucket.Count; item++)
                {
                    int at = bucket[item];
                    open--;
                    if (distance[at] != reached) continue;
                    int x = at % width, y = at / width, count = 0;
                    if (x > 0) around[count++] = at - 1;
                    if (x < width - 1) around[count++] = at + 1;
                    if (y > 0) around[count++] = at - width;
                    if (y < height - 1) around[count++] = at + width;
                    for (int index = 0; index < count; index++)
                    {
                        int next = around[index];
                        int cost = costs.IsEmpty ? 1 : costs[next];
                        if (cost == 0 || reached + cost >= distance[next]) continue;
                        if (distance[next] == int.MaxValue) filled++;
                        distance[next] = reached + cost;
                        grid[next] = grid[at];
                        buckets[(reached + cost) & 255].Add(next);
                        open++;
                    }
                }
                bucket.Clear();
            }
            return width * height - filled;
        }

        // Sets each cell to the value of the sector its direction from the
        // map's centre falls in: sector k from starts[k] to the next one's
        // start (radians, rising, the last wrapping round), its direction
        // bent by bend (radians a cell) where given.
        internal static void Sectors(Span<byte> grid, int width, int height, ReadOnlySpan<float> starts, ReadOnlySpan<byte> values,
            ReadOnlySpan<float> bend)
        {
            const float Turn = 2f * MathF.PI;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int at = y * width + x;
                    float angle = MathF.Atan2(y + 0.5f - height * 0.5f, x + 0.5f - width * 0.5f) + (bend.IsEmpty ? 0f : bend[at]);
                    float from = ((angle - starts[0]) % Turn + Turn) % Turn;
                    int sector = starts.Length - 1;
                    for (int index = 1; index < starts.Length; index++)
                        if (from < ((starts[index] - starts[0]) % Turn + Turn) % Turn)
                        {
                            sector = index - 1;
                            break;
                        }
                    grid[at] = values[sector];
                }
        }

        // Each 8-connected blob of set mask cells of fewer than most cells
        // takes one value: the value at the seeds (cell indices) inside it,
        // else the value most of its cells have in grid. A blob whose seeds
        // hold different values keeps them all. Returns how many blobs it set.
        internal static int Unify(Span<byte> grid, ReadOnlySpan<byte> mask, int width, int height, int most,
            ReadOnlySpan<int> seeds = default)
        {
            var seeded = new Dictionary<int, byte>();
            foreach (int seed in seeds)
                if ((uint)seed < (uint)grid.Length && mask[seed] != 0) seeded.TryAdd(seed, grid[seed]);
            bool[] seen = new bool[width * height];
            var blob = new List<int>();
            var open = new Stack<int>();
            Span<int> counts = stackalloc int[256];
            int unified = 0;
            for (int start = 0; start < seen.Length; start++)
            {
                if (mask[start] == 0 || seen[start]) continue;
                blob.Clear();
                seen[start] = true;
                open.Push(start);
                while (open.Count > 0)
                {
                    int at = open.Pop(), cx = at % width, cy = at / width;
                    blob.Add(at);
                    for (int ny = Math.Max(cy - 1, 0); ny <= Math.Min(cy + 1, height - 1); ny++)
                        for (int nx = Math.Max(cx - 1, 0); nx <= Math.Min(cx + 1, width - 1); nx++)
                        {
                            int next = ny * width + nx;
                            if (mask[next] == 0 || seen[next]) continue;
                            seen[next] = true;
                            open.Push(next);
                        }
                }
                if (blob.Count >= most) continue;
                int value = -1;
                bool split = false;
                foreach (int seed in seeds)
                    if (seeded.TryGetValue(seed, out byte at) && blob.Contains(seed))
                    {
                        if (value >= 0 && value != at) split = true;
                        value = at;
                    }
                if (split) continue;
                if (value < 0)
                {
                    counts.Clear();
                    foreach (int at in blob) counts[grid[at]]++;
                    value = 0;
                    for (int candidate = 1; candidate < 256; candidate++)
                        if (counts[candidate] > counts[value]) value = candidate;
                }
                foreach (int at in blob) grid[at] = (byte)value;
                unified++;
            }
            return unified;
        }

        // Adds value noise: octaves of a hashed lattice, the first scale
        // cells wide, each next one half as wide and half as strong.
        internal static void Noise(Span<float> grid, int width, int height, uint seed, float scale, int octaves, float amplitude)
        {
            static float Lattice(uint seed, int x, int y)
            {
                uint hash = seed ^ (uint)x * 0x9E3779B1u ^ (uint)y * 0x85EBCA77u;
                hash = (hash ^ hash >> 15) * 0x2C1B3C6Du;
                hash = (hash ^ hash >> 12) * 0x297A2D39u;
                return ((hash ^ hash >> 15) & 0xFFFFFF) / (float)0xFFFFFF * 2 - 1;
            }

            for (int octave = 0; octave < octaves; octave++, scale /= 2, amplitude /= 2, seed += 0x632BE5ABu)
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        float fx = x / scale, fy = y / scale;
                        int ix = (int)MathF.Floor(fx), iy = (int)MathF.Floor(fy);
                        float tx = fx - ix, ty = fy - iy;
                        tx = tx * tx * (3 - 2 * tx);
                        ty = ty * ty * (3 - 2 * ty);
                        float top = Lattice(seed, ix, iy) + (Lattice(seed, ix + 1, iy) - Lattice(seed, ix, iy)) * tx;
                        float bottom = Lattice(seed, ix, iy + 1) + (Lattice(seed, ix + 1, iy + 1) - Lattice(seed, ix, iy + 1)) * tx;
                        grid[y * width + x] += (top + (bottom - top) * ty) * amplitude;
                    }
        }

        // The original's pattern mask circle and its ellipse, around a point
        // in the original's coordinates (the map's centre is 0, 0).
        internal static void Ellipse(Span<byte> mask, int width, int height, float centerX, float centerZ, float radiusX,
            float radiusZ, byte value, bool circle)
        {
            for (int z = -(int)Math.Round(radiusZ); z < Math.Floor(radiusZ * 2); z++)
                for (int x = -(int)Math.Round(radiusX); x < Math.Floor(radiusX * 2); x++)
                {
                    if (circle ? MathF.Sqrt(x * x + z * z) >= radiusX : x * x / (radiusX * radiusX) + z * z / (radiusZ * radiusZ) > 1)
                        continue;
                    int mapX = (int)Math.Floor(centerX + width / 2 + x), mapZ = (int)Math.Floor(centerZ + height / 2 + z);
                    if (mapX >= 0 && mapX < width && mapZ >= 0 && mapZ < height) mask[mapZ * width + mapX] = value;
                }
        }

        // The original's locks, a vertex at a time: water deeper than depth
        // first, then a slope steeper than slope to a neighbour or than
        // diagonal across the cell relocks the vertex as terrain.
        internal static void LockTerrain(Span<byte> navigation, ReadOnlySpan<float> heights, ReadOnlySpan<byte> water, int width,
            int height, byte waterTag, float depth, byte slopeTag, float slope, float diagonal)
        {
            int stride = width + 1, columns = width * 2, rows = height * 2;
            void Mark(Span<byte> tags, int x, int y, byte tag)
            {
                if (x >= 0 && x < columns && y >= 0 && y < rows) tags[y * columns + x] = tag;
            }

            for (int y = 0; y <= height; y++)
                for (int x = 0; x <= width; x++)
                {
                    int left = Math.Max(x - 1, 0), right = Math.Min(x + 1, width), top = Math.Max(y - 1, 0), bottom = Math.Min(y + 1, height);
                    float current = heights[y * stride + x];
                    if (water[Math.Min(y, height - 1) * width + Math.Min(x, width - 1)] != 0 && current < depth)
                    {
                        Mark(navigation, x * 2, y * 2, waterTag);
                        Mark(navigation, x * 2 - 1, y * 2 - 1, waterTag);
                        Mark(navigation, x * 2 - 1, y * 2, waterTag);
                        Mark(navigation, x * 2, y * 2 - 1, waterTag);
                    }

                    float below = heights[bottom * stride + x], beside = heights[y * stride + right];
                    if (Math.Abs(current - heights[y * stride + left]) > slope || Math.Abs(current - beside) > slope ||
                        Math.Abs(current - below) > slope || Math.Abs(current - heights[top * stride + x]) > slope)
                    {
                        Mark(navigation, x * 2, y * 2, slopeTag);
                        Mark(navigation, x * 2 - 1, y * 2 - 1, slopeTag);
                        Mark(navigation, x * 2 - 1, y * 2, slopeTag);
                        Mark(navigation, x * 2, y * 2 - 1, slopeTag);
                    }

                    if (Math.Abs(below - beside) > diagonal || Math.Abs(current - heights[bottom * stride + right]) > diagonal)
                    {
                        Mark(navigation, x * 2, y * 2, slopeTag);
                        Mark(navigation, x * 2 + 1, y * 2 + 1, slopeTag);
                        Mark(navigation, x * 2 + 1, y * 2, slopeTag);
                        Mark(navigation, x * 2, y * 2 + 1, slopeTag);
                    }
                }
        }

        // Tags an empty cell with at least three tagged neighbours, in scan
        // order, forward or backward.
        internal static void FillHoles(Span<byte> tags, int width, int height, byte tag, bool reverse)
        {
            int step = reverse ? -1 : 1;
            for (int y = reverse ? height - 1 : 0; y >= 0 && y < height; y += step)
                for (int x = reverse ? width - 1 : 0; x >= 0 && x < width; x += step)
                {
                    int at = y * width + x;
                    if (tags[at] != 0) continue;
                    int neighbours = (x > 0 && tags[at - 1] != 0 ? 1 : 0) + (x + 1 < width && tags[at + 1] != 0 ? 1 : 0) +
                        (y > 0 && tags[at - width] != 0 ? 1 : 0) + (y + 1 < height && tags[at + width] != 0 ? 1 : 0);
                    if (neighbours >= 3) tags[at] = tag;
                }
        }

        // The original stamps the shore band once the map stands.
        internal static void ShoreBand(Span<byte> navigation, int width, int height)
        {
            int[] tags = new int[checked(width * height)];
            for (int index = 0; index < tags.Length; index++) tags[index] = navigation[index];
            C3Navigation.C3ShoreBand.Stamp(tags, width, height);
            for (int index = 0; index < tags.Length; index++) navigation[index] = (byte)tags[index];
        }

        // How many squares of a size fit the free cells by random trial:
        // the mean of the passes, each on a copy of the mask, as the
        // original counts free patterns.
        internal static int FreeSquares(ReadOnlySpan<byte> occupied, int width, int height, int size, int tries, int passes,
            GeneratorRandom random)
        {
            int words = (width + 63) / 64;
            ulong[] source = new ulong[words * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    if (occupied[y * width + x] != 0) source[y * words + x / 64] |= 1UL << (x % 64);
            ulong[] rows = new ulong[source.Length];
            int accepted = 0;
            for (int pass = 0; pass < passes; pass++)
            {
                source.CopyTo(rows, 0);
                for (int attempt = 0; attempt < tries; attempt++)
                {
                    int x = (int)Math.Floor(random.Random() * (width - size)), y = (int)Math.Floor(random.Random() * (height - size));
                    if (x < 0 || y < 0) continue;
                    int first = x / 64, last = (x + size - 1) / 64;
                    bool taken = false;
                    for (int row = y; row < y + size && !taken; row++)
                        for (int word = first; word <= last; word++)
                            if ((rows[row * words + word] & Span(word, x, size)) != 0) { taken = true; break; }
                    if (taken) continue;
                    accepted++;
                    for (int row = y; row < y + size; row++)
                        for (int word = first; word <= last; word++) rows[row * words + word] |= Span(word, x, size);
                }
            }
            return (int)Math.Floor(accepted / (float)passes);

            // The bits of [x, x + size) that lie in a word.
            static ulong Span(int word, int x, int size)
            {
                int from = Math.Max(x - word * 64, 0), to = Math.Min(x + size - word * 64, 64);
                ulong upTo = to == 64 ? ulong.MaxValue : (1UL << to) - 1;
                return upTo & ~((1UL << from) - 1);
            }
        }

        // The cells a pattern takes of the pattern mask, by its stand flags.
        internal static (int Row, int Column)[] Occupied(GeneratorPattern pattern)
        {
            var cells = new List<(int, int)>();
            for (int row = 0; row < pattern.Height - 1; row++)
                for (int column = 0; column < pattern.Width - 1; column++)
                    if (pattern.Occupied(row, column)) cells.Add((row, column));
            return cells.ToArray();
        }

        // Whether a pattern stands at a point: every cell it takes lies on
        // the map and is free.
        internal static bool Fits(ReadOnlySpan<byte> occupied, int width, int height, GeneratorPattern pattern,
            (int Row, int Column)[] cells, float x, float z)
        {
            (int left, int top) = Corner(pattern, x + pattern.OffsetX, z + pattern.OffsetZ);
            foreach ((int row, int column) in cells)
            {
                int mapX = left + column + width / 2, mapZ = top + row + height / 2;
                if (mapX < 0 || mapX >= width || mapZ < 0 || mapZ >= height || occupied[mapZ * width + mapX] != 0) return false;
            }
            return true;
        }

        internal static void Mark(Span<byte> occupied, int width, int height, GeneratorPattern pattern, (int Row, int Column)[] cells,
            float x, float z)
        {
            (int left, int top) = Corner(pattern, x + pattern.OffsetX, z + pattern.OffsetZ);
            foreach ((int row, int column) in cells)
            {
                int mapX = left + column + width / 2, mapZ = top + row + height / 2;
                if (mapX >= 0 && mapX < width && mapZ >= 0 && mapZ < height) occupied[mapZ * width + mapX] = 1;
            }
        }

        private static (int Left, int Top) Corner(GeneratorPattern pattern, float x, float z) =>
            ((int)Math.Floor(x - ((pattern.Width - 1) / 2)), (int)Math.Floor(z - ((pattern.Height - 1) / 2)));

        // One placement's tiles, and the edges where its mask meets the
        // tiles around it.
        internal static void StampTiles(GeneratorPattern pattern, float x, float z, Span<byte> tiles, int width, int height)
        {
            (int left, int top) = Corner(pattern, x, z);
            int cellWidth = pattern.Width - 1, cellHeight = pattern.Height - 1;
            bool In(int cx, int cz) => cx + width / 2 >= 0 && cx + width / 2 < width && cz + height / 2 >= 0 && cz + height / 2 < height;
            int At(int row, int column) => (row * width + column) * 4;
            for (int cz = 0; cz < cellHeight; cz++)
                for (int cx = 0; cx < cellWidth; cx++)
                    if (!pattern.Mask[cz, cx] && In(left + cx, top + cz))
                    {
                        TileRecord tile = pattern.TileRecords[cz * cellWidth + cx];
                        int at = At(top + cz + height / 2, left + cx + width / 2);
                        (tiles[at], tiles[at + 1], tiles[at + 2], tiles[at + 3]) =
                            ((byte)tile.TopLeft, (byte)tile.BottomLeft, (byte)tile.TopRight, (byte)tile.BottomRight);
                    }

            // corner: 0 top-left, 1 bottom-left, 2 top-right, 3 bottom-right.
            void Copy(Span<byte> cells, int row, int column, int corner, byte value)
            {
                if (row >= 0 && row < height && column >= 0 && column < width) cells[At(row, column) + corner] = value;
            }

            int patternMaxX = left + cellWidth;
            for (int cz = 0; cz < cellHeight; cz++)
                for (int cx = 0; cx < cellWidth; cx++)
                {
                    if (!pattern.Mask[cz, cx] || !In(left + cx, top + cz)) continue;
                    int mapX = left + cx + width / 2, mapZ = top + cz + height / 2, at = At(mapZ, mapX);
                    byte topLeft = tiles[at], bottomLeft = tiles[at + 1], topRight = tiles[at + 2], bottomRight = tiles[at + 3];
                    if (cz > 0 && !pattern.Mask[cz - 1, cx])
                    {
                        Copy(tiles, mapZ - 1, mapX, 1, topLeft);
                        Copy(tiles, mapZ - 1, mapX, 3, topRight);
                    }
                    if (cz + 1 < cellHeight && !pattern.Mask[cz + 1, cx])
                    {
                        Copy(tiles, mapZ + 1, mapX, 0, bottomLeft);
                        Copy(tiles, mapZ + 1, mapX, 2, bottomRight);
                    }
                    if (cx > 0 && !pattern.Mask[cz, cx - 1])
                    {
                        Copy(tiles, mapZ, mapX - 1, 2, topLeft);
                        Copy(tiles, mapZ, mapX - 1, 3, bottomLeft);
                    }
                    if (cx + 1 < cellWidth && !pattern.Mask[cz, cx + 1])
                    {
                        Copy(tiles, mapZ, mapX + 1, 0, topRight);
                        Copy(tiles, mapZ, mapX + 1, 1, bottomRight);
                    }
                    if (cz > 0 && cx > 0 && !pattern.Mask[cz - 1, cx - 1]) Copy(tiles, mapZ - 1, mapX - 1, 3, topLeft);
                    if (cz > 0 && cx + 1 < cellWidth && !pattern.Mask[cz - 1, cx + 1]) Copy(tiles, mapZ - 1, mapX + 1, 1, topRight);
                    if (cz + 1 < cellHeight && cx > 0 && !pattern.Mask[cz + 1, cx - 1]) Copy(tiles, mapZ + 1, mapX - 1, 2, bottomLeft);
                    if (cz + 1 < cellHeight && cx + 1 < cellWidth && top + cz != patternMaxX && left + cx != patternMaxX &&
                        !pattern.Mask[cz + 1, cx + 1]) Copy(tiles, mapZ + 1, mapX + 1, 0, bottomRight);
                }

            for (int cx = 0; cx < cellWidth; cx++)
            {
                int column = left + cx + width / 2;
                if (!pattern.Mask[0, cx] && In(left + cx, top - 1) && In(left + cx, top))
                {
                    int outside = At(top - 1 + height / 2, column), inside = At(top + height / 2, column);
                    (tiles[inside], tiles[inside + 2]) = (tiles[outside + 1], tiles[outside + 3]);
                }
                if (!pattern.Mask[cellHeight - 1, cx] && In(left + cx, top + cellHeight) && In(left + cx, top + cellHeight - 1))
                {
                    int outside = At(top + cellHeight + height / 2, column), inside = At(top + cellHeight - 1 + height / 2, column);
                    (tiles[inside + 1], tiles[inside + 3]) = (tiles[outside], tiles[outside + 2]);
                }
            }

            for (int cz = 0; cz < cellHeight; cz++)
            {
                int row = top + cz + height / 2;
                if (!pattern.Mask[cz, 0] && In(left - 1, top + cz) && In(left, top + cz))
                {
                    int outside = At(row, left - 1 + width / 2), inside = At(row, left + width / 2);
                    (tiles[inside], tiles[inside + 1]) = (tiles[outside + 2], tiles[outside + 3]);
                }
                if (!pattern.Mask[cz, cellWidth - 1] && In(left + cellWidth, top + cz) && In(left + cellWidth - 1, top + cz))
                {
                    int outside = At(row, left + cellWidth + width / 2), inside = At(row, left + cellWidth - 1 + width / 2);
                    (tiles[inside + 2], tiles[inside + 3]) = (tiles[outside], tiles[outside + 1]);
                }
            }
        }

        // The same on a grid of numbers, indexed [row, column, corner].
        internal static void StampTiles(GeneratorPattern pattern, float x, float z, int[,,] tiles, int width, int height)
        {
            byte[] cells = new byte[tiles.Length];
            Span<int> numbers = MemoryMarshal.CreateSpan(ref tiles[0, 0, 0], tiles.Length);
            for (int index = 0; index < cells.Length; index++) cells[index] = (byte)numbers[index];
            StampTiles(pattern, x, z, cells.AsSpan(), width, height);
            for (int index = 0; index < cells.Length; index++) numbers[index] = cells[index];
        }

        // A pattern's height field over the ground it stands on.
        internal static void StampHeights(GeneratorPattern pattern, float px, float pz, Span<float> heights, int width, int height)
        {
            if (!pattern.HeightFieldStand) return;
            (int left, int top) = Corner(pattern, px, pz);
            int stride = width + 1;
            float ground = PatternGround(px, pz, heights, width, height);
            float scale = pattern.HeightFieldScale, min = pattern.HeightFieldMin, offset = pattern.HeightFieldOffset;
            for (int z = 0; z < pattern.Height - 1; z++)
                for (int x = 0; x < pattern.Width - 1; x++)
                {
                    int mapX = left + x + width / 2, mapZ = top + z + height / 2;
                    if (pattern.Mask[z, x] || mapX < 0 || mapX >= width || mapZ < 0 || mapZ >= height) continue;
                    ref float cell = ref heights[mapZ * stride + mapX];
                    float value = pattern.HeightField[z, x];
                    if (pattern.HeightFieldReplaceForWater) cell = scale * value + offset;
                    else
                    {
                        value = (value - min) * scale + min;
                        cell = pattern.HeightFieldReplace
                            ? value + ground + offset
                            : cell + value + offset + (ground - cell) * pattern.TerrainScale;
                    }
                }
        }

        private static float PatternGround(float x, float z, ReadOnlySpan<float> heights, int width, int height) =>
            heights[Math.Clamp((int)Math.Floor(z) + height / 2 - 1, 0, height) * (width + 1) +
                Math.Clamp((int)Math.Floor(x) + width / 2, 0, width)];

        internal static void StampWater(GeneratorPattern pattern, float x, float z, ReadOnlySpan<float> heights,
            int width, int height, Dictionary<(float X, float Z, float Width, float Height), GeneratedWaterField> water)
        {
            if (pattern.WaterFields.Count == 0) return;
            float centreX = x + pattern.OffsetX, centreZ = z + pattern.OffsetZ;
            if (!pattern.ObjectsOffset)
            {
                centreX = MathF.Floor(centreX) + 0.5f + pattern.WaterPivotOffset.X;
                centreZ = MathF.Floor(centreZ) + 0.5f + pattern.WaterPivotOffset.Z;
            }
            float ground = pattern.HeightFieldReplaceForWater ? 0f : WaterGround(heights, x, z, width, height);
            float scale = pattern.ObjectsScale;
            foreach (GeneratedWaterField field in pattern.WaterFields)
            {
                float fieldX = centreX + field.X * scale, fieldZ = centreZ + field.Z * scale;
                float fieldWidth = field.Width, fieldHeight = field.Height;
                if (!ClipWaterAxis(width * 0.5f, ref fieldX, ref fieldWidth) ||
                    !ClipWaterAxis(height * 0.5f, ref fieldZ, ref fieldHeight)) continue;
                water[(fieldX, fieldZ, fieldWidth, fieldHeight)] =
                    new GeneratedWaterField(fieldWidth, fieldHeight, fieldX, ground + field.Y * scale, fieldZ);
            }
        }

        private static bool ClipWaterAxis(float limit, ref float centre, ref float size)
        {
            float low = centre - size * 0.5f, high = centre + size * 0.5f;
            if (low >= limit || high <= -limit) return false;
            if (low < -limit || high > limit)
            {
                low = MathF.Max(low, -limit);
                high = MathF.Min(high, limit);
                size = high - low;
                centre = low + size * 0.5f;
            }
            return true;
        }

        private static float WaterGround(ReadOnlySpan<float> heights, float x, float z, int width, int height)
        {
            float mapX = Math.Clamp(x + width * 0.5f, 0f, width);
            float mapZ = Math.Clamp(z + height * 0.5f, 0f, height);
            int column = Math.Min((int)mapX, width - 1), row = Math.Min((int)mapZ, height - 1);
            float dx = mapX - column, dz = mapZ - row;
            int stride = width + 1, first = row * stride + column;
            float topLeft = heights[first], bottomRight = heights[first + stride + 1];
            // The ray meets one of the two triangles across the cell's diagonal.
            if (dx <= dz)
            {
                float bottomLeft = heights[first + stride];
                return topLeft + (bottomLeft - topLeft) * dz + (bottomRight - bottomLeft) * dx;
            }
            float topRight = heights[first + 1];
            return topLeft + (topRight - topLeft) * dx + (bottomRight - topRight) * dz;
        }

        // The original stands a pattern's lock layer after the slope pass:
        // mountains, ravines and plateaus carry one, hills none.
        internal static void StampNavigation(GeneratorPattern pattern, float px, float pz, Span<byte> navigation, int width, int height)
        {
            (int left, int top) = Corner(pattern, px, pz);
            for (int row = 0; row < pattern.Collision.GetLength(0); row++)
                for (int column = 0; column < pattern.Collision.GetLength(1); column++)
                {
                    byte tag = pattern.Collision[row, column];
                    int mapRow = (top + height / 2) * 2 + row, mapColumn = (left + width / 2) * 2 + column;
                    if (tag == 0 || mapColumn < 0 || mapColumn >= width * 2 || mapRow < 0 || mapRow >= height * 2) continue;
                    navigation[mapRow * width * 2 + mapColumn] = tag;
                }
        }

        // Smooths the ground around a pattern's edge; exterior keeps what
        // the passes compute past the map's edge.
        internal static void SmoothEdges(GeneratorPattern pattern, float px, float pz, Span<float> heights, int width, int height,
            Dictionary<(int, int), float> exterior)
        {
            (int left, int top) = Corner(pattern, px, pz);
            int offset = pattern.HeightFieldSmoothRadius - pattern.HeightFieldSmoothOffset;
            bool Masked(int z, int x)
            {
                if (z == pattern.Height - 1 || x == pattern.Width - 1) return true;
                if (z < 0) z += pattern.Height;
                if (x < 0) x += pattern.Width;
                return pattern.Mask[z, x];
            }

            for (int z = 0; z < pattern.Height; z++)
                for (int x = 0; x < pattern.Width; x++)
                {
                    if (Masked(z, x)) continue;
                    bool edge = z == 0 || x == 0 || Masked(z + 1, x) || Masked(z - 1, x) || Masked(z, x + 1) || Masked(z + 1, x + 1) ||
                        Masked(z + 1, x - 1) || Masked(z - 1, x - 1) || Masked(z - 1, x + 1);
                    if (!edge) continue;
                    int worldX = left + x, worldZ = top + z;
                    float dx = worldX - px, dz = worldZ - pz;
                    double distance = Math.Sqrt(dx * dx + dz * dz);
                    if (distance == 0) continue;
                    int smoothX = (int)Math.Round(worldX + offset * dx / distance);
                    int smoothZ = (int)Math.Round(worldZ + .8 * offset * dz / distance);
                    for (int pass = 0; pass < (int)pattern.HeightFieldSmoothFactor; pass++)
                        SmoothCircle(heights, smoothX, smoothZ, pattern.HeightFieldSmoothRadius, width, height, exterior);
                }
        }

        private static void SmoothCircle(Span<float> heights, int centerX, int centerZ, int radius, int width, int height,
            Dictionary<(int, int), float> exterior)
        {
            int stride = width + 1;
            float Get(Span<float> grid, int x, int z)
            {
                int mapX = x + width / 2, mapZ = z + height / 2;
                return mapX >= 0 && mapX < width && mapZ >= 0 && mapZ < height ? grid[mapZ * stride + mapX]
                    : exterior.TryGetValue((mapX, mapZ), out float value) ? value : 0f;
            }

            for (int z = centerZ - radius; z <= centerZ + radius; z++)
                for (int x = centerX - radius; x <= centerX + radius; x++)
                {
                    if ((x - centerX) * (x - centerX) + (z - centerZ) * (z - centerZ) >= radius * radius) continue;
                    float value = (Get(heights, x, z - 1) + Get(heights, x, z + 1) + Get(heights, x - 1, z) + Get(heights, x + 1, z)) * .25f;
                    int mapX = x + width / 2, mapZ = z + height / 2;
                    if (mapX >= 0 && mapX < width && mapZ >= 0 && mapZ < height) heights[mapZ * stride + mapX] = value;
                    else exterior[(mapX, mapZ)] = value;
                }
        }

        // The ground under a point in the original's coordinates, on the
        // triangle of its cell the original's ray meets.
        internal static float Ground(ReadOnlySpan<float> heights, float x, float z, int width, int height)
        {
            int stride = width + 1;
            int mapX = Math.Clamp((int)Math.Floor(x + width / 2f), 0, width - 1);
            int cellZ = Math.Clamp(height / 2 - (int)Math.Floor(-z) - 1, 0, height - 1);
            float h00 = heights[cellZ * stride + mapX], h10 = heights[cellZ * stride + mapX + 1];
            float h01 = heights[(cellZ + 1) * stride + mapX], h11 = heights[(cellZ + 1) * stride + mapX + 1];
            float gx = (int)Math.Floor(x), gz = (int)Math.Floor(z);
            float firstX = gx + 1, firstY = h11, firstZ = gz + 1, secondX = gx, secondY = h00, secondZ = gz;
            float sx, sy, sz;
            if (x - gx <= z - gz) { sx = gx; sy = h01; sz = gz + 1; }
            else { sx = gx + 1; sy = h10; sz = gz; }
            float e1x = secondX - firstX, e1y = secondY - firstY, e1z = secondZ - firstZ;
            float e2x = sx - firstX, e2y = sy - firstY, e2z = sz - firstZ;
            float nx = e2z * e1y - e2y * e1z, ny = e2x * e1z - e2z * e1x, nz = e2y * e1x - e2x * e1y;
            float inverse = 1f / MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            nx *= inverse;
            ny *= inverse;
            nz *= inverse;
            float plane = -(firstZ * nz + firstY * ny + firstX * nx);
            return -(z * nz + x * nx + plane) / ny;
        }

        // A corner grid, (width + 1) by (height + 1), of a tile grid: each
        // cell's top-left corner, and the far corners of the last row and column.
        internal static void TilePoints(Span<byte> points, ReadOnlySpan<byte> tiles, int width, int height)
        {
            int stride = width + 1;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++) points[y * stride + x] = tiles[(y * width + x) * 4];
                points[y * stride + width] = tiles[(y * width + width - 1) * 4 + 2];
            }
            for (int x = 0; x < width; x++) points[height * stride + x] = tiles[((height - 1) * width + x) * 4 + 1];
            points[height * stride + width] = tiles[((height - 1) * width + width - 1) * 4 + 3];
        }

        internal static void TileCells(Span<byte> tiles, ReadOnlySpan<byte> points, int width, int height)
        {
            int stride = width + 1;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int at = (y * width + x) * 4, point = y * stride + x;
                    (tiles[at], tiles[at + 1], tiles[at + 2], tiles[at + 3]) =
                        (points[point], points[point + stride], points[point + 1], points[point + stride + 1]);
                }
        }

        // Where a point is empty, the tile of one of two grids, by whether
        // the ground there lies under a threshold; a source smaller than
        // the region is read at its edge and its zero writes nothing.
        internal static void Choose(Span<byte> points, int stride, int offset, ReadOnlySpan<float> heights, int heightStride, int columns,
            int rows, float threshold, ReadOnlySpan<byte> low, ReadOnlySpan<byte> high, int sourceWidth, int sourceHeight)
        {
            for (int y = 0; y < rows; y++)
                for (int x = 0; x < columns; x++)
                {
                    ref byte point = ref points[offset + y * stride + x];
                    if (point != 0) continue;
                    int at = Math.Min(y, sourceHeight - 1) * sourceWidth + Math.Min(x, sourceWidth - 1);
                    byte tile = heights[y * heightStride + x] < threshold ? low[at] : high[at];
                    if (tile != 0) point = tile;
                }
        }
    }
}
