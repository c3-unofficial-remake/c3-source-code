// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace C3MapGenerator.IO
{
    public readonly struct C3PatternVector4
    {
        public C3PatternVector4(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        public float X { get; }
        public float Y { get; }
        public float Z { get; }
        public float W { get; }
    }

    public sealed class C3PatternObject
    {
        internal C3PatternObject(
            string race,
            string basename,
            C3PatternVector4 position,
            C3PatternVector4 direction,
            C3PatternVector4 up,
            C3PatternVector4 scaling)
        {
            Race = race;
            BaseName = basename;
            Position = position;
            Direction = direction;
            Up = up;
            Scaling = scaling;
        }

        public string Race { get; }
        public string BaseName { get; }
        public C3PatternVector4 Position { get; }
        public C3PatternVector4 Direction { get; }
        public C3PatternVector4 Up { get; }
        public C3PatternVector4 Scaling { get; }
    }

    public sealed class C3PatternBinary
    {
        internal C3PatternBinary(
            int width,
            int height,
            bool[][] mask,
            float[][] heightField,
            byte[][] tileRecords,
            byte[][] collisionRecords,
            byte[][] trailingRecords)
        {
            Width = width;
            Height = height;
            Mask = mask;
            HeightField = heightField;
            TileRecords = tileRecords;
            CollisionRecords = collisionRecords;
            TrailingRecords = trailingRecords;
        }

        public int Width { get; }
        public int Height { get; }
        public bool[][] Mask { get; }
        public float[][] HeightField { get; }
        public byte[][] TileRecords { get; }
        // Four int32 navigation tags per cell, one per half-unit sub-cell:
        // x0z0, x1z0, x0z1, x1z1. Masked cells may hold garbage.
        public byte[][] CollisionRecords { get; }
        // 13 bytes per cell, meaning unknown; newer patterns only.
        public byte[][] TrailingRecords { get; }
    }

    public sealed class C3Pattern
    {
        internal C3Pattern(
            string name,
            int width,
            int height,
            bool tilesStand,
            bool gameObjectsStand,
            bool heightFieldStand,
            bool heightFieldReplace,
            bool heightFieldReplaceForWater,
            bool heightFieldUseRandomScale,
            float heightFieldMinScale,
            float heightFieldMaxScale,
            float heightFieldScale,
            float terrainScale,
            float objectsScale,
            bool heightFieldSmooth,
            int heightFieldSmoothRadius,
            float heightFieldSmoothFactor,
            int heightFieldSmoothOffset,
            bool maskStand,
            bool inverseMaskStand,
            bool collisionStand,
            float offsetX,
            float offsetZ,
            bool objectsOffset,
            bool objectsHeightOffset,
            bool ignoreMatrix,
            bool objectAutoOffset,
            float heightFieldMin,
            float heightFieldOffset,
            C3PatternObject[] objects,
            GeneratedWaterField[] waterFields,
            C3PatternBinary binary)
        {
            Name = name;
            Width = width;
            Height = height;
            TilesStand = tilesStand;
            GameObjectsStand = gameObjectsStand;
            HeightFieldStand = heightFieldStand;
            HeightFieldReplace = heightFieldReplace;
            HeightFieldReplaceForWater = heightFieldReplaceForWater;
            HeightFieldUseRandomScale = heightFieldUseRandomScale;
            HeightFieldMinScale = heightFieldMinScale;
            HeightFieldMaxScale = heightFieldMaxScale;
            HeightFieldScale = heightFieldScale;
            TerrainScale = terrainScale;
            ObjectsScale = objectsScale;
            HeightFieldSmooth = heightFieldSmooth;
            HeightFieldSmoothRadius = heightFieldSmoothRadius;
            HeightFieldSmoothFactor = heightFieldSmoothFactor;
            HeightFieldSmoothOffset = heightFieldSmoothOffset;
            MaskStand = maskStand;
            InverseMaskStand = inverseMaskStand;
            CollisionStand = collisionStand;
            OffsetX = offsetX;
            OffsetZ = offsetZ;
            ObjectsOffset = objectsOffset;
            ObjectsHeightOffset = objectsHeightOffset;
            IgnoreMatrix = ignoreMatrix;
            ObjectAutoOffset = objectAutoOffset;
            HeightFieldMin = heightFieldMin;
            HeightFieldOffset = heightFieldOffset;
            Objects = objects;
            WaterFields = waterFields;
            Binary = binary;
        }

        public string Name { get; }
        public int Width { get; }
        public int Height { get; }
        public bool TilesStand { get; }
        public bool GameObjectsStand { get; }
        public bool HeightFieldStand { get; }
        public bool HeightFieldReplace { get; }
        public bool HeightFieldReplaceForWater { get; }
        public bool HeightFieldUseRandomScale { get; }
        public float HeightFieldMinScale { get; }
        public float HeightFieldMaxScale { get; }
        public float HeightFieldScale { get; }
        public float TerrainScale { get; }
        public float ObjectsScale { get; }
        public bool HeightFieldSmooth { get; }
        public int HeightFieldSmoothRadius { get; }
        public float HeightFieldSmoothFactor { get; }
        public int HeightFieldSmoothOffset { get; }
        public bool MaskStand { get; }
        public bool InverseMaskStand { get; }
        public bool CollisionStand { get; }
        public float OffsetX { get; }
        public float OffsetZ { get; }
        public bool ObjectsOffset { get; }
        public bool ObjectsHeightOffset { get; }
        public bool IgnoreMatrix { get; }
        public bool ObjectAutoOffset { get; }
        public float HeightFieldMin { get; }
        public float HeightFieldOffset { get; }
        public C3PatternObject[] Objects { get; }
        public GeneratedWaterField[] WaterFields { get; }
        public C3PatternBinary Binary { get; }
    }

    public sealed class C3PatternLibrary
    {
        private readonly C3GeneratorStage stage;
        private readonly Dictionary<string, string> binaryFiles =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, C3Pattern> loaded =
            new(StringComparer.OrdinalIgnoreCase);

        internal C3PatternLibrary(C3GeneratorStage stage)
        {
            this.stage = stage;
            foreach (C3GeneratorPatternFileRow file in stage.Library.Patterns) binaryFiles[file.Name] = file.File;
        }

        public bool Has(string name) => stage.Pattern(name.ToLowerInvariant()) != null && binaryFiles.ContainsKey(name);

        public C3Pattern Load(string name)
        {
            string key = name.ToLowerInvariant();
            if (loaded.TryGetValue(key, out C3Pattern result))
            {
                return result;
            }

            C3GeneratorPatternRow metadata = stage.Pattern(key) ??
                throw new KeyNotFoundException($"pattern metadata not found: {name}");
            if (!binaryFiles.TryGetValue(key, out string binaryPath))
            {
                throw new KeyNotFoundException($"pattern binary not found: {name}");
            }

            C3Pattern pattern = ParsePattern(metadata, LoadBinary(binaryPath));
            loaded.Add(key, pattern);
            return pattern;
        }

        private static C3PatternBinary LoadBinary(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 8)
            {
                throw new InvalidDataException($"short pattern header: {path}");
            }

            int width = checked((int)ReadUInt32(data, 0));
            int height = checked((int)ReadUInt32(data, 4));
            int cellWidth = width - 1;
            int cellHeight = height - 1;
            if (cellWidth < 0 || cellHeight < 0)
            {
                throw new InvalidDataException($"invalid pattern dimensions: {path}");
            }

            int cellCount = checked(cellWidth * cellHeight);
            int position = 8;
            if (data.Length - position < cellCount)
            {
                throw new InvalidDataException($"short pattern mask: {path}");
            }

            bool[][] mask = new bool[cellHeight][];
            for (int row = 0; row < cellHeight; row++)
            {
                mask[row] = new bool[cellWidth];
                for (int column = 0; column < cellWidth; column++)
                {
                    mask[row][column] = data[position + row * cellWidth + column] != 0;
                }
            }

            position += cellCount;
            int heightCount = checked(width * height);
            int heightSize = checked(heightCount * 4);
            if (data.Length - position < heightSize)
            {
                throw new InvalidDataException($"short pattern height field: {path}");
            }

            float[][] heightField = new float[height][];
            for (int row = 0; row < height; row++)
            {
                heightField[row] = new float[width];
                for (int column = 0; column < width; column++)
                {
                    heightField[row][column] = ReadSingle(data, position);
                    position += 4;
                }
            }

            int remaining = data.Length - position;
            long modernSize = (long)cellCount * (24 + 16 + 13);
            int tileSize = remaining >= modernSize ? 24 : 5;
            byte[][] tileRecords;
            byte[][] collisionRecords;
            byte[][] trailingRecords;
            (tileRecords, position) = ReadRecords(data, position, cellCount, tileSize, path, "tile");
            (collisionRecords, position) = ReadRecords(data, position, cellCount, 16, path, "collision");
            trailingRecords = Array.Empty<byte[]>();
            if (position < data.Length)
            {
                (trailingRecords, position) = ReadRecords(
                    data, position, cellCount, 13, path, "trailing");
            }

            if (position != data.Length)
            {
                throw new InvalidDataException(
                    $"unparsed pattern bytes at {position}/{data.Length}: {path}");
            }

            return new C3PatternBinary(
                width, height, mask, heightField, tileRecords, collisionRecords, trailingRecords);
        }

        private static (byte[][] Records, int Position) ReadRecords(
            byte[] data,
            int position,
            int count,
            int size,
            string path,
            string kind)
        {
            int byteCount = checked(count * size);
            if (position < 0 || position > data.Length || data.Length - position < byteCount)
            {
                throw new InvalidDataException($"short pattern {kind} records: {path}");
            }

            byte[][] records = new byte[count][];
            for (int index = 0; index < count; index++)
            {
                records[index] = new byte[size];
                Buffer.BlockCopy(data, position + index * size, records[index], 0, size);
            }

            return (records, position + byteCount);
        }

        private static C3Pattern ParsePattern(C3GeneratorPatternRow row, C3PatternBinary binary)
        {
            if (row.Width != binary.Width || row.Height != binary.Height)
            {
                throw new InvalidDataException(
                    $"pattern dimensions disagree for {row.Name}: " +
                    $"metadata=({row.Width}, {row.Height}) binary=({binary.Width}, {binary.Height})");
            }

            C3PatternObject[] objects = new C3PatternObject[row.Objects.Length];
            for (int index = 0; index < objects.Length; index++)
            {
                C3GeneratorPatternObjectRow item = row.Objects[index];
                objects[index] = new C3PatternObject(item.Race, item.BaseName,
                    Vector(item.Position), Vector(item.Direction), Vector(item.Up), Vector(item.Scaling));
            }

            return new C3Pattern(
                row.Name,
                row.Width,
                row.Height,
                row.TilesStand,
                row.GameObjectsStand,
                row.HeightFieldStand,
                row.HeightFieldReplace,
                row.HeightFieldReplaceForWater,
                row.HeightFieldUseRandomScale,
                row.HeightFieldMinScale,
                row.HeightFieldMaxScale,
                row.HeightFieldScale,
                row.TerrainScale,
                row.ObjectsScale,
                row.HeightFieldSmooth,
                row.HeightFieldSmoothRadius,
                row.HeightFieldSmoothFactor,
                row.HeightFieldSmoothOffset,
                row.MaskStand,
                row.InverseMaskStand,
                row.CollisionStand,
                row.OffsetX,
                row.OffsetZ,
                row.ObjectsOffset,
                row.ObjectsHeightOffset,
                row.IgnoreMatrix,
                row.ObjectAutoOffset,
                row.HeightFieldMin,
                row.HeightFieldOffset,
                objects,
                Array.ConvertAll(row.WaterFields, field => new GeneratedWaterField(
                    field.Width, field.Height, field.X, field.Y, field.Z)),
                binary);
        }

        private static C3PatternVector4 Vector(C3GeneratorVectorRow vector) => new(vector.X, vector.Y, vector.Z, vector.W);

        private static uint ReadUInt32(byte[] data, int offset)
        {
            return (uint)(data[offset] |
                (data[offset + 1] << 8) |
                (data[offset + 2] << 16) |
                (data[offset + 3] << 24));
        }

        private static float ReadSingle(byte[] data, int offset)
        {
            int bits = unchecked((int)ReadUInt32(data, offset));
            return BitConverter.Int32BitsToSingle(bits);
        }
    }
}
