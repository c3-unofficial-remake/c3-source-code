// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace C3MapGenerator
{
    public readonly struct GeneratorVector2 : IEquatable<GeneratorVector2>
    {
        public GeneratorVector2(float x, float z)
        {
            X = x;
            Z = z;
        }

        public float X { get; }
        public float Z { get; }

        public bool Equals(GeneratorVector2 other) => X.Equals(other.X) && Z.Equals(other.Z);
        public override bool Equals(object obj) => obj is GeneratorVector2 other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(X, Z);
    }

    public readonly struct GeneratorVector3
    {
        public GeneratorVector3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public float X { get; }
        public float Y { get; }
        public float Z { get; }
    }

    // A generated map's settings: the seed, how many start points it gets,
    // and its generator's fields by their ids as the map settings carry
    // them (C3MapSettings), the map shape among them. The shape says which
    // generator makes the map; a field left out is its schema's default
    // (C3Generator).
    public sealed class MapParameters : IEquatable<MapParameters>
    {
        public const ulong DefaultSeed = 1393753992385309920UL;

        public MapParameters(ulong seed, int players, IReadOnlyDictionary<string, string>? values = null)
        {
            if (players <= 0 || players > 16)
                throw new ArgumentOutOfRangeException(nameof(players));
            Seed = seed;
            Players = players;
            var copy = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (values != null)
                foreach ((string key, string value) in values) copy.Add(key, value ?? throw new ArgumentNullException(nameof(values)));
            Values = copy;
        }

        public ulong Seed { get; }
        public int Players { get; }
        public IReadOnlyDictionary<string, string> Values { get; }
        // The seed's halves, the original's pair of random keys.
        public int Randkey0 => unchecked((int)(Seed >> 32));
        public int Randkey1 => unchecked((int)Seed);

        public static ulong SeedOf(int randkey0, int randkey1) => ((ulong)(uint)randkey0 << 32) | (uint)randkey1;

        // A field's value, or null where the settings leave it to its default.
        public string? Find(string key) => Values.TryGetValue(key, out string value) ? value : null;

        public MapParameters With(string key, string value)
        {
            var values = new Dictionary<string, string>(Values) { [key] = value };
            return new MapParameters(Seed, Players, values);
        }

        public MapParameters WithPlayers(int players) => new(Seed, players, Values);

        public bool Equals(MapParameters? other)
        {
            if (other == null || Seed != other.Seed || Players != other.Players ||
                Values.Count != other.Values.Count) return false;
            foreach ((string key, string value) in Values)
                if (other.Find(key) != value) return false;
            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as MapParameters);
        public override int GetHashCode() => HashCode.Combine(Seed, Players, Values.Count);
    }

    // Why a map's settings cannot be generated, told to the player: a
    // text key and the values of its %name% places, a value behind "@" a
    // text key itself. A generator fails with one (gen.fail), and so does
    // the game where a setting is past a limit of the map's shape.
    public sealed class GeneratorRefusal : FormatException
    {
        public GeneratorRefusal(string key, IReadOnlyDictionary<string, string>? arguments = null)
            : base(Describe(key, arguments))
        {
            Key = key;
            Arguments = arguments ?? new Dictionary<string, string>();
        }

        public string Key { get; }
        public IReadOnlyDictionary<string, string> Arguments { get; }

        private static string Describe(string key, IReadOnlyDictionary<string, string>? arguments)
        {
            string text = "The map cannot be generated: " + key;
            foreach ((string name, string value) in arguments ?? new Dictionary<string, string>()) text += $", {name} = {value}";
            return text;
        }
    }

    public sealed class GeneratorPatternObject
    {
        public string Race { get; set; } = string.Empty;
        public string Basename { get; set; } = string.Empty;
        public GeneratorVector3 Position { get; set; }
        public GeneratorVector3 Direction { get; set; }
        public GeneratorVector3 Up { get; set; }
        public GeneratorVector3 Scaling { get; set; }
    }

    public sealed class GeneratorPattern
    {
        public string Name { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public bool TilesStand { get; set; }
        public bool GameObjectsStand { get; set; }
        public bool HeightFieldStand { get; set; }
        public bool HeightFieldReplace { get; set; }
        public bool HeightFieldReplaceForWater { get; set; }
        public bool HeightFieldUseRandomScale { get; set; }
        public float HeightFieldMinScale { get; set; }
        public float HeightFieldMaxScale { get; set; }
        public float HeightFieldScale { get; set; }
        public float TerrainScale { get; set; }
        public float ObjectsScale { get; set; }
        public bool HeightFieldSmooth { get; set; }
        public int HeightFieldSmoothRadius { get; set; }
        public float HeightFieldSmoothFactor { get; set; }
        public int HeightFieldSmoothOffset { get; set; }
        public bool PatternMaskStand { get; set; }
        public bool PatternMaskReverseStand { get; set; }
        public bool CollisionStand { get; set; }
        public float OffsetX { get; set; }
        public float OffsetZ { get; set; }
        public bool ObjectsOffset { get; set; }
        public bool ObjectsHeightOffset { get; set; }
        public bool IgnoreMatrix { get; set; }
        public bool ObjectAutoOffset { get; set; }
        public float HeightFieldMin { get; set; }
        public float HeightFieldOffset { get; set; }
        public bool[,] Mask { get; set; } = new bool[0, 0];
        // Navigation tags per half-unit sub-cell, rows by z; 0 is none.
        public byte[,] Collision { get; set; } = new byte[0, 0];
        public float[,] HeightField { get; set; } = new float[0, 0];
        public TileRecord[] TileRecords { get; set; } = Array.Empty<TileRecord>();
        public IReadOnlyList<GeneratorPatternObject> Objects { get; set; } = Array.Empty<GeneratorPatternObject>();
        public IReadOnlyList<GeneratedWaterField> WaterFields { get; set; } = Array.Empty<GeneratedWaterField>();

        // The unturned grid centre may sit half a cell before the pivot.
        // Its displacement turns with the authored water positions.
        private GeneratorVector2? turnedWaterOffset;
        internal GeneratorVector2 WaterPivotOffset => turnedWaterOffset ??
            new GeneratorVector2(Width % 2 == 0 ? 0f : -0.5f, Height % 2 == 0 ? 0f : -0.5f);

        public bool Occupied(int row, int column)
        {
            bool masked = Mask != null && Mask[row, column];
            return (masked && PatternMaskStand) || (!masked && PatternMaskReverseStand);
        }

        // The pattern turned a quarter clockwise seen from above, quarters
        // times: rows run south, so a point (x, z) goes to (-z, x). Each
        // grid turns whole, a tile's corners go round with it and so do the
        // objects, their facing and the offsets; nothing is resampled.
        internal GeneratorPattern Turned(int quarters)
        {
            GeneratorPattern turned = this;
            for (int quarter = 0; quarter < (quarters % 4 + 4) % 4; quarter++)
            {
                int cellWidth = turned.Width - 1, cellHeight = turned.Height - 1;
                var next = (GeneratorPattern)turned.MemberwiseClone();
                next.Width = turned.Height;
                next.Height = turned.Width;
                next.Mask = Turn(turned.Mask);
                next.HeightField = Turn(turned.HeightField);
                next.Collision = Turn(turned.Collision);
                next.TileRecords = new TileRecord[turned.TileRecords.Length];
                for (int z = 0; z < cellHeight; z++)
                    for (int x = 0; x < cellWidth; x++)
                    {
                        TileRecord tile = turned.TileRecords[z * cellWidth + x];
                        next.TileRecords[x * cellHeight + cellHeight - 1 - z] =
                            new TileRecord(tile.BottomLeft, tile.BottomRight, tile.TopLeft, tile.TopRight);
                    }
                next.OffsetX = -turned.OffsetZ;
                next.OffsetZ = turned.OffsetX;
                next.Objects = Moved(turned.Objects, v => new GeneratorVector3(-v.Z, v.Y, v.X));
                GeneratorVector2 waterOffset = turned.WaterPivotOffset;
                next.turnedWaterOffset = new GeneratorVector2(-waterOffset.Z, waterOffset.X);
                next.WaterFields = turned.WaterFields.Select(field =>
                    new GeneratedWaterField(field.Width, field.Height, -field.Z, field.Y, field.X)).ToArray();
                turned = next;
            }
            return turned;
        }

        // The pattern mirrored west to east: a point (x, z) goes to (-x, z),
        // each grid's rows are reversed and a tile's corners change sides.
        internal GeneratorPattern Mirrored()
        {
            int cellWidth = Width - 1, cellHeight = Height - 1;
            var mirrored = (GeneratorPattern)MemberwiseClone();
            mirrored.Mask = Mirror(Mask);
            mirrored.HeightField = Mirror(HeightField);
            mirrored.Collision = Mirror(Collision);
            mirrored.TileRecords = new TileRecord[TileRecords.Length];
            for (int z = 0; z < cellHeight; z++)
                for (int x = 0; x < cellWidth; x++)
                {
                    TileRecord tile = TileRecords[z * cellWidth + x];
                    mirrored.TileRecords[z * cellWidth + cellWidth - 1 - x] =
                        new TileRecord(tile.TopRight, tile.BottomRight, tile.TopLeft, tile.BottomLeft);
                }
            mirrored.OffsetX = -OffsetX;
            mirrored.Objects = Moved(Objects, v => new GeneratorVector3(-v.X, v.Y, v.Z));
            mirrored.WaterFields = WaterFields.Select(field =>
                new GeneratedWaterField(field.Width, field.Height, -field.X, field.Y, field.Z)).ToArray();
            return mirrored;
        }

        private static GeneratorPatternObject[] Moved(IReadOnlyList<GeneratorPatternObject> objects,
            Func<GeneratorVector3, GeneratorVector3> move)
        {
            var moved = new GeneratorPatternObject[objects.Count];
            for (int index = 0; index < moved.Length; index++)
            {
                GeneratorPatternObject source = objects[index];
                moved[index] = new GeneratorPatternObject
                {
                    Race = source.Race, Basename = source.Basename, Position = move(source.Position),
                    Direction = move(source.Direction), Up = move(source.Up), Scaling = source.Scaling
                };
            }
            return moved;
        }

        internal GeneratorPattern WithTiles(TileRecord[] tiles)
        {
            var copy = (GeneratorPattern)MemberwiseClone();
            copy.TileRecords = tiles;
            return copy;
        }

        private static T[,] Turn<T>(T[,] grid)
        {
            int rows = grid.GetLength(0), columns = grid.GetLength(1);
            var turned = new T[columns, rows];
            for (int z = 0; z < rows; z++)
                for (int x = 0; x < columns; x++) turned[x, rows - 1 - z] = grid[z, x];
            return turned;
        }

        private static T[,] Mirror<T>(T[,] grid)
        {
            int rows = grid.GetLength(0), columns = grid.GetLength(1);
            var mirrored = new T[rows, columns];
            for (int z = 0; z < rows; z++)
                for (int x = 0; x < columns; x++) mirrored[z, columns - 1 - x] = grid[z, x];
            return mirrored;
        }
    }

    public readonly struct TileRecord
    {
        public TileRecord(int topLeft, int bottomLeft, int topRight, int bottomRight)
        {
            TopLeft = topLeft;
            BottomLeft = bottomLeft;
            TopRight = topRight;
            BottomRight = bottomRight;
        }

        public int TopLeft { get; }
        public int BottomLeft { get; }
        public int TopRight { get; }
        public int BottomRight { get; }
    }

    public readonly struct GeneratorPlacement
    {
        public GeneratorPlacement(string name, float x, float z)
        {
            Name = name;
            X = x;
            Z = z;
        }

        public string Name { get; }
        public float X { get; }
        public float Z { get; }
    }

    public readonly struct GeneratedEnvironmentObject
    {
        public GeneratedEnvironmentObject(
            string race,
            string basename,
            float x,
            float y,
            float z,
            float orientationX,
            float orientationZ,
            float scaleX,
            float scaleY,
            float scaleZ)
        {
            Race = race;
            Basename = basename;
            X = x;
            Y = y;
            Z = z;
            OrientationX = orientationX;
            OrientationZ = orientationZ;
            ScaleX = scaleX;
            ScaleY = scaleY;
            ScaleZ = scaleZ;
        }

        public string Race { get; }
        public string Basename { get; }
        public float X { get; }
        public float Y { get; }
        public float Z { get; }
        public float OrientationX { get; }
        public float OrientationZ { get; }
        public float ScaleX { get; }
        public float ScaleY { get; }
        public float ScaleZ { get; }
    }

    public readonly struct GeneratedStartingUnit
    {
        public GeneratedStartingUnit(
            int playerIndex,
            string basename,
            float x,
            float y,
            float z,
            string countrySid = "",
            bool building = false)
        {
            PlayerIndex = playerIndex;
            Basename = basename;
            X = x;
            Y = y;
            Z = z;
            CountrySid = countrySid;
            Building = building;
        }

        public int PlayerIndex { get; }
        public string Basename { get; }
        // Empty for the player's own country.
        public string CountrySid { get; }
        public bool Building { get; }
        public float X { get; }
        public float Y { get; }
        public float Z { get; }
    }

    public readonly struct GeneratedWaterField
    {
        public GeneratedWaterField(
            float width,
            float height,
            float x,
            float y,
            float z)
        {
            Width = width;
            Height = height;
            X = x;
            Y = y;
            Z = z;
        }

        public float Width { get; }
        public float Height { get; }
        public float X { get; }
        public float Y { get; }
        public float Z { get; }
    }

    // Match inputs the generator reads besides the map parameters, indexed
    // by start point: how many players start on each point when teammates
    // share one, empty otherwise; and the ground each seat's start option
    // reserves around it, by seat (StartSeats' order).
    public sealed class GeneratorStartLayout
    {
        public GeneratorStartLayout(IReadOnlyList<IReadOnlyList<GeneratorReservation>> reservations,
            bool assignedReservations = false, IReadOnlyList<int>? seated = null, IReadOnlyList<int>? teams = null)
        {
            Reservations = reservations;
            AssignedReservations = assignedReservations;
            Seated = seated ?? Array.Empty<int>();
            Teams = teams ?? Array.Empty<int>();
        }

        public IReadOnlyList<IReadOnlyList<GeneratorReservation>> Reservations { get; }
        public bool AssignedReservations { get; }
        public IReadOnlyList<int> Seated { get; }
        // The team of the players on each start point, zero for none.
        public IReadOnlyList<int> Teams { get; }
    }

    // A circle of the pattern mask, relative to a start point.
    public readonly struct GeneratorReservation
    {
        public GeneratorReservation(float offsetX, float offsetZ, float radius)
        {
            OffsetX = offsetX;
            OffsetZ = offsetZ;
            Radius = radius;
        }

        public float OffsetX { get; }
        public float OffsetZ { get; }
        public float Radius { get; }
    }

    public sealed class GeneratedMap
    {
        public MapParameters Parameters { get; set; } = new MapParameters(MapParameters.DefaultSeed, 2);
        // The settings its generator was run with: every field of its
        // schema named, and none left to Random.
        public MapParameters Resolved { get; set; } = new MapParameters(MapParameters.DefaultSeed, 2);
        // Cells a side.
        public int Width { get; set; }
        public int Height { get; set; }
        // 0 summer, 1 autumn, 2 winter, 3 spring, 4 desert.
        public int Season { get; set; }
        public bool Snowy => Season == 2;
        public bool Desert => Season == 4;
        // Its decals' season (C3Decals.C3DecalCatalog.Resolve).
        public int DecalSeason => Season switch { 1 => 3, 2 => 0, 3 => 1, _ => 2 };
        // What the generator names its map by: the base game's, its terrain mask.
        public string MaskName { get; set; } = string.Empty;
        public IReadOnlyList<GeneratorVector2> PlayerSpawns { get; set; } = Array.Empty<GeneratorVector2>();
        // Where each start point's players start when teams share starts,
        // by point; empty when every point is one player's own. A starting
        // unit's player is its seat's index counted over every point's seats.
        public IReadOnlyList<IReadOnlyList<GeneratorVector2>> StartSeats { get; set; } = Array.Empty<IReadOnlyList<GeneratorVector2>>();

        public int SeatIndex(int point, int seat)
        {
            if (StartSeats.Count == 0) return point;
            int index = seat;
            for (int before = 0; before < point; before++) index += StartSeats[before].Count;
            return index;
        }

        public GeneratorVector2 SeatAt(int point, int seat) =>
            StartSeats.Count == 0 ? PlayerSpawns[point] : StartSeats[point][seat];
        public float[,] Heights { get; set; } = new float[0, 0];
        public TileRecord[,] Tiles { get; set; } = new TileRecord[0, 0];
        // Each cell's season where seasons vary across the map
        // (C3World.C3CellSeason, 0 the map's); null where they do not.
        public byte[,]? Seasons { get; set; }
        public IReadOnlyList<GeneratorPlacement> Placements { get; set; } = Array.Empty<GeneratorPlacement>();
        public IReadOnlyList<GeneratedStartingUnit> StartingUnits { get; set; } = Array.Empty<GeneratedStartingUnit>();
        public IReadOnlyList<GeneratedEnvironmentObject> EnvironmentObjects { get; set; } = Array.Empty<GeneratedEnvironmentObject>();
        public IReadOnlyList<GeneratedWaterField> WaterFields { get; set; } = Array.Empty<GeneratedWaterField>();
        public byte[,] Collision { get; set; } = new byte[0, 0];
    }
}
