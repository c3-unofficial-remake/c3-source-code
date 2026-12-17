// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using C3Catalogs;
using Unity.Mathematics;

namespace C3World
{
    // How a file keeps a terrain, the world's and a
    // pinned snapshot's alike: a record, packed row tables of its sizes,
    // water and the chunks of its grids by hash, and the chunks, named by
    // their content, which the file keeps once whatever names them. A terrain's new chunks go into
    // one pack compressed together: a map repeats itself across the whole
    // grid, which chunks compressed alone would lose.
    internal static class C3TerrainChunks
    {
        // Elements a chunk side of the height and cell grids; navigation
        // cells are half a cell, so its chunks cover the same ground.
        internal const int ChunkSide = 64;
        internal const int HashBytes = 16;
        // Stock maps are at most 640 cells a side, navigation twice that.
        internal const int MaximumCells = 2048;
        internal const int MaximumNavigationCells = 2 * MaximumCells;

        // The record and the chunks it names, each once. Any thread.
        internal static (byte[] Record, IReadOnlyList<(byte[] Hash, byte[] Bytes)> Chunks) Encode(WorldTerrainBlueprint terrain)
        {
            var chunks = new Dictionary<string, (byte[] Hash, byte[] Bytes)>(StringComparer.Ordinal);
            var named = new List<ChunkRow>();
            using SHA256 sha = SHA256.Create();
            int width = terrain.Width, height = terrain.Height;

            // As the blueprint keeps them: heights and cells x-major, tags by row.
            var heights = new int[(width + 1) * (height + 1)];
            for (int x = 0, at = 0; x <= width; x++)
                for (int y = 0; y <= height; y++, at++)
                    heights[at] = BitConverter.SingleToInt32Bits(terrain.GetHeight(x, y));
            var cells = new byte[width * height * CellBytes];
            for (int x = 0, at = 0; x < width; x++)
                for (int y = 0; y < height; y++, at += CellBytes)
                {
                    WorldTerrainCell cell = terrain.GetCell(x, y);
                    cells[at] = cell.Material0;
                    cells[at + 1] = cell.Material1;
                    cells[at + 2] = cell.Material2;
                    cells[at + 3] = cell.Material3;
                    cells[at + 4] = cell.StoredVariant;
                }
            var tags = new int[terrain.NavigationWidth * terrain.NavigationHeight];
            for (int row = 0, at = 0; row < terrain.NavigationHeight; row++)
                for (int column = 0; column < terrain.NavigationWidth; column++, at++)
                    tags[at] = terrain.GetNavigationTag(column, row);
            SplitInts(heights, width + 1, height + 1, Grid.Heights);
            Split(cells, width, height, CellBytes, Grid.Cells);
            SplitInts(tags, terrain.NavigationHeight, terrain.NavigationWidth, Grid.Tags);
            var tables = new List<C3SnapshotTable>();
            var writer = new C3SnapshotWriter("", default, new C3SnapshotStrings(), tables);
            writer.Row("size", new SizeRow
            {
                Width = width, Height = height, NavigationWidth = terrain.NavigationWidth,
                NavigationHeight = terrain.NavigationHeight, NavigationCellSize = terrain.NavigationCellSize,
                NavigationRowDirection = (byte)terrain.NavigationRowDirection,
                WaterSurfaceOffset = terrain.WaterSurfaceOffset
            });
            var water = new WaterRow[terrain.WaterFields.Count];
            for (int index = 0; index < water.Length; index++)
                water[index] = new WaterRow { Bounds = terrain.WaterFields[index].Bounds, Height = terrain.WaterFields[index].Height };
            writer.Rows("water", water);
            writer.Rows("chunks", named.ToArray());
            return (C3RowTables.Pack(tables), new List<(byte[] Hash, byte[] Bytes)>(chunks.Values));

            void SplitInts(int[] grid, int outer, int inner, Grid kind)
            {
                var bytes = new byte[grid.Length * 4];
                Buffer.BlockCopy(grid, 0, bytes, 0, bytes.Length);
                Split(bytes, outer, inner, 4, kind);
            }

            // A grid of outer by inner elements, row by row of chunks: each
            // chunk its elements, outer then inner, filtered, under its hash.
            void Split(byte[] grid, int outer, int inner, int size, Grid kind)
            {
                int side = Side(kind);
                for (int o = 0; o < outer; o += side)
                    for (int i = 0; i < inner; i += side)
                    {
                        int rows = Math.Min(side, outer - o), columns = Math.Min(side, inner - i);
                        var bytes = new byte[rows * columns * size];
                        for (int r = 0; r < rows; r++)
                            Buffer.BlockCopy(grid, ((o + r) * inner + i) * size, bytes, r * columns * size, columns * size);
                        bytes = Filter(bytes, columns, kind);
                        byte[] hash = new byte[HashBytes];
                        Array.Copy(sha.ComputeHash(bytes), hash, HashBytes);
                        named.Add(new ChunkRow { Low = BitConverter.ToUInt64(hash, 0), High = BitConverter.ToUInt64(hash, 8) });
                        chunks.TryAdd(Convert.ToBase64String(hash), (hash, bytes));
                    }
            }
        }

        // From a record and the file's chunks by hash. Any thread; the file
        // is another machine's, so every size and count is checked.
        internal static WorldTerrainBlueprint Decode(byte[] record, Func<byte[], byte[]> chunk)
        {
            Header header = ReadHeader(record);
            int width = header.Width, height = header.Height, next = 0;
            byte[] heights = Join(width + 1, height + 1, 4, Grid.Heights);
            byte[] cells = Join(width, height, CellBytes, Grid.Cells);
            byte[] tags = Join(header.NavigationHeight, header.NavigationWidth, 4, Grid.Tags);
            var heightValues = new float[(width + 1) * (height + 1)];
            Buffer.BlockCopy(heights, 0, heightValues, 0, heights.Length);
            var cellValues = new WorldTerrainCell[width * height];
            for (int index = 0; index < cellValues.Length; index++)
            {
                int at = index * CellBytes;
                cellValues[index] = WorldTerrainCell.Stored(cells[at], cells[at + 1], cells[at + 2], cells[at + 3], cells[at + 4]);
            }
            var tagValues = new int[header.NavigationWidth * header.NavigationHeight];
            Buffer.BlockCopy(tags, 0, tagValues, 0, tags.Length);
            return new WorldTerrainBlueprint(width, height, heightValues, cellValues, header.NavigationWidth,
                header.NavigationHeight, header.CellSize, header.Direction, tagValues, header.Water, header.WaterSurfaceOffset);

            byte[] Join(int outer, int inner, int size, Grid kind)
            {
                var grid = new byte[(long)outer * inner * size];
                int side = Side(kind);
                for (int o = 0; o < outer; o += side)
                    for (int i = 0; i < inner; i += side)
                    {
                        int rows = Math.Min(side, outer - o), columns = Math.Min(side, inner - i);
                        byte[] bytes = chunk(header.Chunks[next++]);
                        if (bytes.Length != rows * columns * size) throw new InvalidDataException("A terrain chunk has the wrong size.");
                        bytes = Unfilter(bytes, columns, size, kind);
                        for (int r = 0; r < rows; r++)
                            Buffer.BlockCopy(bytes, r * columns * size, grid, ((o + r) * inner + i) * size, columns * size);
                    }
                return grid;
            }
        }

        // The chunks a record names, each once.
        internal static IReadOnlyList<byte[]> Hashes(byte[] record)
        {
            var hashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (byte[] hash in ReadHeader(record).Chunks) hashes.TryAdd(Convert.ToBase64String(hash), hash);
            return new List<byte[]>(hashes.Values);
        }

        private static int Chunks(int outer, int inner, int side) => (outer + side - 1) / side * ((inner + side - 1) / side);

        [C3SnapshotRow("terrain-size")]
        private struct SizeRow
        {
            public int Width;
            public int Height;
            public int NavigationWidth;
            public int NavigationHeight;
            public float NavigationCellSize;
            public byte NavigationRowDirection;
            public float WaterSurfaceOffset;
        }

        [C3SnapshotRow("terrain-water")]
        private struct WaterRow
        {
            public float4 Bounds;
            public float Height;
        }

        // A chunk's hash, in the order the grids name their chunks.
        [C3SnapshotRow("terrain-chunk")]
        private struct ChunkRow
        {
            public ulong Low;
            public ulong High;
        }

        // Whether a chunk's bytes are what its hash names.
        internal static bool Names(byte[] hash, ReadOnlySpan<byte> bytes)
        {
            if (hash.Length != HashBytes || bytes.Length > MaximumChunkBytes) return false;
            using SHA256 sha = SHA256.Create();
            return sha.ComputeHash(bytes.ToArray()).AsSpan(0, HashBytes).SequenceEqual(hash);
        }

        private const int CellBytes = 5;
        internal const int MaximumChunkBytes = 4 * ChunkSide * ChunkSide * 4;

        private static int Side(Grid kind) => kind == Grid.Tags ? 2 * ChunkSide : ChunkSide;

        private enum Grid
        {
            Heights,
            Cells,
            Tags
        }

        // Heights against the one a row back, cells in byte planes, tags as
        // they are: what compresses smallest in a pack.
        private static byte[] Filter(byte[] bytes, int columns, Grid kind)
        {
            switch (kind)
            {
                case Grid.Heights:
                    var values = new int[bytes.Length / 4];
                    Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
                    C3ColumnFilters.Delta(values, columns);
                    Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
                    return bytes;
                case Grid.Cells:
                    var planes = new byte[bytes.Length];
                    C3ColumnFilters.Shuffle(bytes, planes, CellBytes);
                    return planes;
                default:
                    return bytes;
            }
        }

        private static byte[] Unfilter(byte[] filtered, int columns, int size, Grid kind)
        {
            switch (kind)
            {
                case Grid.Heights:
                    var values = new int[filtered.Length / 4];
                    Buffer.BlockCopy(filtered, 0, values, 0, filtered.Length);
                    C3ColumnFilters.Undelta(values, columns);
                    var bytes = new byte[filtered.Length];
                    Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
                    return bytes;
                case Grid.Cells:
                    var cells = new byte[filtered.Length];
                    C3ColumnFilters.Unshuffle(filtered, cells, size);
                    return cells;
                default:
                    return filtered;
            }
        }

        private readonly struct Header
        {
            public Header(int width, int height, int navigationWidth, int navigationHeight, float cellSize,
                WorldNavigationRowDirection direction, WorldWaterField[] water, float waterSurfaceOffset, byte[][] chunks)
            {
                Chunks = chunks;
                Width = width;
                Height = height;
                NavigationWidth = navigationWidth;
                NavigationHeight = navigationHeight;
                CellSize = cellSize;
                Direction = direction;
                Water = water;
                WaterSurfaceOffset = waterSurfaceOffset;
            }

            public int Width { get; }
            public int Height { get; }
            public int NavigationWidth { get; }
            public int NavigationHeight { get; }
            public float CellSize { get; }
            public WorldNavigationRowDirection Direction { get; }
            public WorldWaterField[] Water { get; }
            public float WaterSurfaceOffset { get; }
            public byte[][] Chunks { get; }
        }

        // The record's tables; the file is another machine's, so every size
        // and count is checked.
        private static Header ReadHeader(byte[] record)
        {
            // Water fields grow with the map, as the world's scenery does.
            int maximumChunks = 2 * Chunks(MaximumCells + 1, MaximumCells + 1, ChunkSide) +
                Chunks(MaximumNavigationCells, MaximumNavigationCells, 2 * ChunkSide);
            C3SnapshotReader tables = C3RowTables.Unpack(record, name => name switch
            {
                "water" => C3MatchWorldCodec.Scaled(MaximumCells, MaximumCells),
                "chunks" => maximumChunks,
                _ => 1
            });
            SizeRow size = tables.Rows<SizeRow>("size", 1)[0];
            int width = Bounded(size.Width, MaximumCells), height = Bounded(size.Height, MaximumCells);
            int navigationWidth = Bounded(size.NavigationWidth, MaximumNavigationCells);
            int navigationHeight = Bounded(size.NavigationHeight, MaximumNavigationCells);
            WaterRow[] waterRows = tables.Rows<WaterRow>("water");
            if (waterRows.Length > C3MatchWorldCodec.Scaled(width, height))
                throw new InvalidDataException("The terrain record has a bad count.");
            WorldWaterField[] water = Array.ConvertAll(waterRows, row => new WorldWaterField(row.Bounds, row.Height));
            ChunkRow[] rows = tables.Rows<ChunkRow>("chunks", Chunks(width + 1, height + 1, ChunkSide) +
                Chunks(width, height, ChunkSide) + Chunks(navigationHeight, navigationWidth, Side(Grid.Tags)));
            byte[][] chunks = Array.ConvertAll(rows, row =>
            {
                var hash = new byte[HashBytes];
                BitConverter.TryWriteBytes(hash.AsSpan(0, 8), row.Low);
                BitConverter.TryWriteBytes(hash.AsSpan(8, 8), row.High);
                return hash;
            });
            return new Header(width, height, navigationWidth, navigationHeight, size.NavigationCellSize,
                (WorldNavigationRowDirection)size.NavigationRowDirection, water, size.WaterSurfaceOffset, chunks);
        }

        private static int Bounded(int value, int maximum) =>
            value > 0 && value <= maximum ? value : throw new InvalidDataException("The terrain record has a bad size.");
    }
}
