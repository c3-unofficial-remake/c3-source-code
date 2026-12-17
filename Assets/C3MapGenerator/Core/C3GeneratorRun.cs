// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using C3Lua;
using Unity.Mathematics;

namespace C3MapGenerator
{
    // What a generator is run with (GeneratorSetup in engine/gen.luau).
    internal sealed class C3GeneratorRun
    {
        public C3GeneratorRun(string generator, MapParameters parameters, IReadOnlyDictionary<string, string> settings,
            IReadOnlyDictionary<string, double> values, GeneratorStartLayout? start)
        {
            Generator = generator;
            Parameters = parameters;
            Settings = settings;
            Values = values;
            Start = start;
        }

        // The id it was registered under (gen.register).
        public string Generator { get; }
        public MapParameters Parameters { get; }
        // Every field of the generator's schema, as the map settings carry it and as its number.
        public IReadOnlyDictionary<string, string> Settings { get; }
        public IReadOnlyDictionary<string, double> Values { get; }
        public GeneratorStartLayout? Start { get; }

        // Pushes the setup a generator's layout and generate take.
        public int Push(IntPtr stack)
        {
            C3GeneratorRun run = this;
            MapParameters parameters = run.Parameters;
            C3Luau.CreateTable(stack, 0, 8);
            C3Luau.PushNumber(stack, parameters.Randkey0);
            C3Luau.SetField(stack, -2, C3Luau.Key("seed_high"));
            C3Luau.PushNumber(stack, parameters.Randkey1);
            C3Luau.SetField(stack, -2, C3Luau.Key("seed_low"));
            C3Luau.PushNumber(stack, parameters.Players);
            C3Luau.SetField(stack, -2, C3Luau.Key("players"));
            C3Luau.CreateTable(stack, 0, run.Settings.Count);
            foreach ((string key, string value) in run.Settings)
            {
                C3Luau.Push(stack, key);
                C3Luau.Push(stack, value);
                C3Luau.Set(stack, -3);
            }
            C3Luau.SetField(stack, -2, C3Luau.Key("settings"));
            C3Luau.CreateTable(stack, 0, run.Values.Count);
            foreach ((string key, double value) in run.Values)
            {
                C3Luau.Push(stack, key);
                C3Luau.PushNumber(stack, value);
                C3Luau.Set(stack, -3);
            }
            C3Luau.SetField(stack, -2, C3Luau.Key("values"));

            IReadOnlyList<int> seated = run.Start?.Seated ?? Array.Empty<int>();
            C3Luau.CreateTable(stack, seated.Count, 0);
            for (int index = 0; index < seated.Count; index++)
            {
                C3Luau.PushNumber(stack, seated[index]);
                C3Luau.SetIndex(stack, -2, index + 1);
            }
            C3Luau.SetField(stack, -2, C3Luau.Key("seated"));
            IReadOnlyList<int> teams = run.Start?.Teams ?? Array.Empty<int>();
            C3Luau.CreateTable(stack, teams.Count, 0);
            for (int index = 0; index < teams.Count; index++)
            {
                C3Luau.PushNumber(stack, teams[index]);
                C3Luau.SetIndex(stack, -2, index + 1);
            }
            C3Luau.SetField(stack, -2, C3Luau.Key("teams"));
            int players = run.Start?.Reservations.Count ?? 0;
            C3Luau.CreateTable(stack, players, 0);
            for (int player = 0; player < players; player++)
            {
                IReadOnlyList<GeneratorReservation> circles = run.Start!.Reservations[player];
                C3Luau.CreateTable(stack, circles.Count, 0);
                for (int index = 0; index < circles.Count; index++)
                {
                    C3Luau.CreateTable(stack, 0, 2);
                    C3Luau.PushPoint(stack, new float2(circles[index].OffsetX, circles[index].OffsetZ));
                    C3Luau.SetField(stack, -2, C3Luau.Key("at"));
                    C3Luau.PushNumber(stack, circles[index].Radius);
                    C3Luau.SetField(stack, -2, C3Luau.Key("radius"));
                    C3Luau.SetIndex(stack, -2, index + 1);
                }
                C3Luau.SetIndex(stack, -2, player + 1);
            }
            C3Luau.SetField(stack, -2, C3Luau.Key("reservations"));
            C3Luau.PushBoolean(stack, run.Start is { AssignedReservations: true } ? 1 : 0);
            C3Luau.SetField(stack, -2, C3Luau.Key("assigned"));
            return 1;
        }

        // The map a generator returned, in the layouts the world reads:
        // heights and tiles by column, heights from the south.
        public GeneratedMap Read(IntPtr stack, C3GeneratorApi api)
        {
            C3GeneratorRun run = this;
            if (C3Luau.Type(stack, -1) != C3Luau.Table) throw new InvalidDataException("The generator returned no map.");
            int width = Cells(stack, "width"), height = Cells(stack, "height");
            float[,] heights = new float[width + 1, height + 1];
            Field(stack, "heights");
            ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(Grid(stack, "heights", (width + 1) * (height + 1) * 4));
            for (int y = 0; y <= height; y++)
                for (int x = 0; x <= width; x++) heights[x, height - y] = samples[y * (width + 1) + x];
            C3Luau.SetTop(stack, -2);

            TileRecord[,] tiles = new TileRecord[width, height];
            Field(stack, "tiles");
            ReadOnlySpan<byte> corners = Grid(stack, "tiles", width * height * 4);
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int at = (y * width + x) * 4;
                    tiles[x, y] = new TileRecord(corners[at], corners[at + 1], corners[at + 2], corners[at + 3]);
                }
            C3Luau.SetTop(stack, -2);

            // A cell's season where it is not the map's (C3CellSeason: the
            // generator's season number plus one), rows from the north.
            int season = (int)Number(stack, "season", 0, 4);
            byte[,]? seasons = null;
            Field(stack, "seasons");
            if (C3Luau.Type(stack, -1) != C3Luau.Nil)
            {
                ReadOnlySpan<byte> grid = Grid(stack, "seasons", width * height);
                seasons = new byte[width, height];
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        int cell = grid[y * width + x];
                        if (cell > 4)
                            throw new InvalidDataException("The generated map's seasons must be 0 to 4 a cell.");
                        seasons[x, y] = cell == season ? (byte)0 : (byte)(cell + 1);
                    }
            }
            C3Luau.SetTop(stack, -2);

            byte[,] collision = new byte[width * 2, height * 2];
            Field(stack, "navigation");
            ReadOnlySpan<byte> tags = Grid(stack, "navigation", width * height * 4);
            for (int y = 0; y < height * 2; y++)
                for (int x = 0; x < width * 2; x++) collision[x, y] = tags[y * width * 2 + x];
            C3Luau.SetTop(stack, -2);

            var water = new List<GeneratedWaterField>();
            Field(stack, "water");
            bool hasWater = C3Luau.Type(stack, -1) != C3Luau.Nil;
            C3Luau.SetTop(stack, -2);
            int block = hasWater ? (int)Number(stack, "water_block", 1, C3GeneratorApi.MaximumCells) : 1;
            float level = hasWater ? (float)Number(stack, "water_level", -1024, 1024) : 0f;
            Field(stack, "water");
            ReadOnlySpan<byte> wet = default;
            if (hasWater)
            {
                int columns = (width + block - 1) / block, rows = (height + block - 1) / block;
                wet = Grid(stack, "water", columns * rows);
                for (int y = 0; y < rows; y++)
                    for (int x = 0; x < columns; x++)
                    {
                        if (wet[y * columns + x] == 0) continue;
                        int fieldWidth = Math.Min(block, width - x * block), fieldHeight = Math.Min(block, height - y * block);
                        water.Add(new GeneratedWaterField(fieldWidth, fieldHeight, x * block + fieldWidth * 0.5f - width * 0.5f, level,
                            y * block + fieldHeight * 0.5f - height * 0.5f));
                    }
            }
            foreach (GeneratedWaterField field in api.WaterFields)
                if (!CoveredBySea(field, wet, width, height, block, level)) water.Add(field);
            C3Luau.SetTop(stack, -2);

            Field(stack, "starts");
            IReadOnlyList<GeneratorVector2> starts = Points(stack, run.Parameters.Players);
            C3Luau.SetTop(stack, -2);
            Field(stack, "seats");
            var seats = new List<IReadOnlyList<GeneratorVector2>>();
            if (C3Luau.Type(stack, -1) != C3Luau.Nil)
            {
                if (C3Luau.Type(stack, -1) != C3Luau.Table || C3Luau.Length(stack, -1) != starts.Count)
                    throw new InvalidDataException("The generator gave no seats for each start point.");
                for (int point = 0; point < starts.Count; point++)
                {
                    C3Luau.GetIndex(stack, -1, point + 1);
                    seats.Add(Points(stack, C3Luau.Type(stack, -1) == C3Luau.Table ? C3Luau.Length(stack, -1) : -1));
                    C3Luau.SetTop(stack, -2);
                }
            }
            C3Luau.SetTop(stack, -2);
            int seatCount = seats.Count == 0 ? starts.Count : seats.Sum(point => point.Count);
            Field(stack, "name");
            string name = C3Luau.Text(stack, -1) ?? string.Empty;
            C3Luau.SetTop(stack, -2);
            foreach (GeneratedStartingUnit unit in api.Units)
                if (unit.PlayerIndex < 0 || unit.PlayerIndex >= seatCount)
                    throw new InvalidDataException($"The generator placed a unit of player {unit.PlayerIndex}, who does not play.");
            return new GeneratedMap
            {
                Parameters = run.Parameters,
                Resolved = run.Parameters,
                Width = width,
                Height = height,
                Season = season,
                Seasons = seasons,
                MaskName = name,
                PlayerSpawns = starts,
                StartSeats = seats,
                Heights = heights,
                Tiles = tiles,
                Placements = api.Placements.ToArray(),
                StartingUnits = api.Units.ToArray(),
                EnvironmentObjects = api.Objects.ToArray(),
                WaterFields = water,
                Collision = collision
            };
        }

        private static bool CoveredBySea(GeneratedWaterField field, ReadOnlySpan<byte> wet,
            int width, int height, int block, float level)
        {
            const float levelTolerance = 0.00001f;
            if (wet.IsEmpty || MathF.Abs(field.Y - level) > levelTolerance) return false;

            float x = field.X + width * 0.5f, z = field.Z + height * 0.5f;
            int firstColumn = (int)MathF.Floor((x - field.Width * 0.5f) / block);
            int firstRow = (int)MathF.Floor((z - field.Height * 0.5f) / block);
            int lastColumn = (int)MathF.Ceiling((x + field.Width * 0.5f) / block);
            int lastRow = (int)MathF.Ceiling((z + field.Height * 0.5f) / block);
            int columns = (width + block - 1) / block, rows = (height + block - 1) / block;
            if (firstColumn < 0 || firstRow < 0 || lastColumn > columns || lastRow > rows) return false;
            for (int row = firstRow; row < lastRow; row++)
                for (int column = firstColumn; column < lastColumn; column++)
                    if (wet[row * columns + column] == 0) return false;
            return true;
        }

        // The list of vectors on the stack's top: a start point a player,
        // as layout returns them.
        public static IReadOnlyList<GeneratorVector2> Points(IntPtr stack, int players)
        {
            if (C3Luau.Type(stack, -1) != C3Luau.Table || C3Luau.Length(stack, -1) != players)
                throw new InvalidDataException($"The generator gave no start point for each of {players} players.");
            var points = new GeneratorVector2[players];
            for (int index = 0; index < players; index++)
            {
                C3Luau.GetIndex(stack, -1, index + 1);
                float2 point = C3Luau.Point(stack, -1) ?? throw new InvalidDataException("A start point is no vector.");
                C3Luau.SetTop(stack, -2);
                if (!(math.all(math.abs(point) <= C3GeneratorApi.MaximumCells))) throw new InvalidDataException("A start point lies off any map.");
                points[index] = new GeneratorVector2(point.x, point.y);
            }
            return points;
        }

        private static void Field(IntPtr stack, string name) => C3Luau.GetField(stack, -1, C3Luau.Key(name));

        private static int Cells(IntPtr stack, string name)
        {
            double cells = Number(stack, name, 2, C3GeneratorApi.MaximumCells);
            return cells == Math.Floor(cells) && (int)cells % 2 == 0 ? (int)cells
                : throw new InvalidDataException($"The generated map's {name} is no even count of cells.");
        }

        // A number field of the table on the stack's top.
        private static double Number(IntPtr stack, string name, double minimum, double maximum)
        {
            Field(stack, name);
            bool number = C3Luau.Type(stack, -1) == C3Luau.Number;
            double value = number ? C3Luau.ToNumber(stack, -1) : double.NaN;
            C3Luau.SetTop(stack, -2);
            return value >= minimum && value <= maximum ? value
                : throw new InvalidDataException($"The generated map's {name} must be a number from {minimum} to {maximum}.");
        }

        // The buffer on the stack's top, which stays there while it is read.
        private static ReadOnlySpan<byte> Grid(IntPtr stack, string name, int bytes)
        {
            Span<byte> grid = C3Luau.Type(stack, -1) == C3Luau.Buffer ? C3Luau.BufferBytes(stack, -1) : Span<byte>.Empty;
            return grid.Length >= bytes ? grid
                : throw new InvalidDataException($"The generated map's {name} must be a buffer of {bytes} bytes.");
        }
    }
}
