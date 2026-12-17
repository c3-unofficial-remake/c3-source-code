// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Burst;

namespace C3World
{
    // The column filters of our file formats (C3Columns), as Burst direct
    // calls: they run on any thread, so files encode and decode off the main
    // thread. Little-endian only, as the formats are.
    [BurstCompile]
    public static unsafe class C3ColumnFilters
    {
        // Byte planes: every element's first byte, then every second one.
        public static void Shuffle(ReadOnlySpan<byte> source, Span<byte> destination, int elementSize)
        {
            Check(source.Length, destination.Length, elementSize);
            fixed (byte* from = source)
            fixed (byte* to = destination)
            {
                Shuffle(from, to, source.Length / elementSize, elementSize);
            }
        }

        public static void Unshuffle(byte[] source, byte[] destination, int elementSize)
        {
            Check(source.Length, destination.Length, elementSize);
            fixed (byte* from = source)
            fixed (byte* to = destination)
            {
                Unshuffle(from, to, source.Length / elementSize, elementSize);
            }
        }

        public static void Unshuffle<T>(byte[] source, T[] destination) where T : unmanaged
        {
            Check(source.Length, destination.Length * sizeof(T), sizeof(T));
            fixed (byte* from = source)
            fixed (T* to = destination)
            {
                Unshuffle(from, (byte*)to, destination.Length, sizeof(T));
            }
        }

        // Each 4- or 8-byte integer minus the one `stride` back (the one
        // before for the first `stride`), in place; Undelta restores it.
        public static void Delta<T>(T[] values, int stride) where T : unmanaged
        {
            fixed (T* pointer = values)
            {
                if (sizeof(T) == 4) Delta32((int*)pointer, values.Length, stride);
                else if (sizeof(T) == 8) Delta64((long*)pointer, values.Length, stride);
                else throw new ArgumentException($"Cannot delta {sizeof(T)}-byte values.");
            }
        }

        public static void Undelta<T>(T[] values, int stride) where T : unmanaged
        {
            fixed (T* pointer = values)
            {
                if (sizeof(T) == 4) Undelta32((int*)pointer, values.Length, stride);
                else if (sizeof(T) == 8) Undelta64((long*)pointer, values.Length, stride);
                else throw new ArgumentException($"Cannot undelta {sizeof(T)}-byte values.");
            }
        }

        // One field of every row: the `size` bytes at `offset` of each
        // `stride`-byte row, packed into `field`; Join puts them back.
        public static void Split(ReadOnlySpan<byte> rows, int stride, int offset, int size, Span<byte> field)
        {
            int count = CheckField(rows.Length, stride, offset, size, field.Length);
            fixed (byte* from = rows)
            fixed (byte* to = field)
            {
                Split(from, to, count, stride, offset, size);
            }
        }

        public static void Join(ReadOnlySpan<byte> field, int stride, int offset, int size, Span<byte> rows)
        {
            int count = CheckField(rows.Length, stride, offset, size, field.Length);
            fixed (byte* from = field)
            fixed (byte* to = rows)
            {
                Join(from, to, count, stride, offset, size);
            }
        }

        // Undelta over a column's raw bytes of 4- or 8-byte integers.
        public static void Undelta(Span<byte> values, int size, int stride)
        {
            fixed (byte* pointer = values)
            {
                if (size == 4) Undelta32((int*)pointer, values.Length / 4, stride);
                else if (size == 8) Undelta64((long*)pointer, values.Length / 8, stride);
                else throw new ArgumentException($"Cannot undelta {size}-byte values.");
            }
        }

        private static int CheckField(int rows, int stride, int offset, int size, int field)
        {
            if (stride <= 0 || size <= 0 || offset < 0 || offset + size > stride || rows % stride != 0 ||
                (long)rows / stride * size != field)
            {
                throw new ArgumentException(
                    $"Cannot move {size} bytes at {offset} of {stride}-byte rows between {rows} and {field} bytes.");
            }

            return rows / stride;
        }

        private static void Check(int source, int destination, int elementSize)
        {
            if (elementSize <= 0 || source != destination || source % elementSize != 0)
            {
                throw new ArgumentException(
                    $"Cannot filter {source} bytes into {destination} in {elementSize}-byte elements.");
            }
        }

        [BurstCompile]
        internal static void Shuffle(byte* source, byte* destination, int count, int size)
        {
            for (int plane = 0; plane < size; plane++)
            {
                byte* to = destination + (long)plane * count;
                for (int index = 0; index < count; index++) to[index] = source[(long)index * size + plane];
            }
        }

        [BurstCompile]
        internal static void Unshuffle(byte* source, byte* destination, int count, int size)
        {
            for (int plane = 0; plane < size; plane++)
            {
                byte* from = source + (long)plane * count;
                for (int index = 0; index < count; index++) destination[(long)index * size + plane] = from[index];
            }
        }

        // A strided gather: memory-bound, so the common sizes move as one load each.
        [BurstCompile]
        internal static void Split(byte* rows, byte* field, int count, int stride, int offset, int size)
        {
            byte* from = rows + offset;
            switch (size)
            {
                case 1:
                    for (int index = 0; index < count; index++) field[index] = from[(long)index * stride];
                    break;
                case 2:
                    for (int index = 0; index < count; index++) ((ushort*)field)[index] = *(ushort*)(from + (long)index * stride);
                    break;
                case 4:
                    for (int index = 0; index < count; index++) ((uint*)field)[index] = *(uint*)(from + (long)index * stride);
                    break;
                case 8:
                    for (int index = 0; index < count; index++) ((ulong*)field)[index] = *(ulong*)(from + (long)index * stride);
                    break;
                default:
                    for (int index = 0; index < count; index++)
                        Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCpy(field + (long)index * size,
                            from + (long)index * stride, size);
                    break;
            }
        }

        [BurstCompile]
        internal static void Join(byte* field, byte* rows, int count, int stride, int offset, int size)
        {
            byte* to = rows + offset;
            switch (size)
            {
                case 1:
                    for (int index = 0; index < count; index++) to[(long)index * stride] = field[index];
                    break;
                case 2:
                    for (int index = 0; index < count; index++) *(ushort*)(to + (long)index * stride) = ((ushort*)field)[index];
                    break;
                case 4:
                    for (int index = 0; index < count; index++) *(uint*)(to + (long)index * stride) = ((uint*)field)[index];
                    break;
                case 8:
                    for (int index = 0; index < count; index++) *(ulong*)(to + (long)index * stride) = ((ulong*)field)[index];
                    break;
                default:
                    for (int index = 0; index < count; index++)
                        Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCpy(to + (long)index * stride,
                            field + (long)index * size, size);
                    break;
            }
        }

        [BurstCompile]
        internal static void Delta32(int* values, int count, int stride)
        {
            for (int index = count - 1; index > 0; index--)
                values[index] = unchecked(values[index] - values[index >= stride ? index - stride : index - 1]);
        }

        [BurstCompile]
        internal static void Undelta32(int* values, int count, int stride)
        {
            for (int index = 1; index < count; index++)
                values[index] = unchecked(values[index] + values[index >= stride ? index - stride : index - 1]);
        }

        [BurstCompile]
        internal static void Delta64(long* values, int count, int stride)
        {
            for (int index = count - 1; index > 0; index--)
                values[index] = unchecked(values[index] - values[index >= stride ? index - stride : index - 1]);
        }

        [BurstCompile]
        internal static void Undelta64(long* values, int count, int stride)
        {
            for (int index = 1; index < count; index++)
                values[index] = unchecked(values[index] + values[index >= stride ? index - stride : index - 1]);
        }
    }
}
