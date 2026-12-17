// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace C3Lua
{
    // What Lua packs for a [C3LuaRecord(Columns = true)] type
    // (builtin lib/pack.luau): for each field in declaration
    // order, every record's value in one little-endian column. The generated
    // Read<Type>Columns walks it; a list is each record's count, then all
    // the items as one table.
    internal sealed class C3LuaColumns
    {
        private readonly byte[] bytes;
        private int position;

        public C3LuaColumns(byte[] bytes) => this.bytes = bytes;

        public bool AtEnd => position == bytes.Length;

        private int Take(long size)
        {
            if (size < 0 || size > bytes.Length - position) throw new InvalidDataException("The packed records are cut short.");
            int start = position;
            position += (int)size;
            return start;
        }

        public bool Flag() => bytes[Take(1)] != 0;

        public double Number() => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(Take(8), 8)));

        // As Counts, where the largest count is a list that is absent: -1.
        public int[] Lists(int count, out int total)
        {
            int[] counts = new int[count];
            ReadOnlySpan<byte> column = bytes.AsSpan(Take(count * 4L), count * 4);
            long sum = 0;
            for (int index = 0; index < count; index++)
            {
                uint items = BinaryPrimitives.ReadUInt32LittleEndian(column.Slice(index * 4, 4));
                counts[index] = items == uint.MaxValue ? -1 : checked((int)items);
                if (items != uint.MaxValue) sum += items;
            }

            total = checked((int)sum);
            return counts;
        }

        // Lengths, then the bytes; the largest length is a null.
        public string?[] Texts(int count)
        {
            string?[] texts = new string?[count];
            int lengths = Take(count * 4L);
            for (int index = 0; index < count; index++)
            {
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(lengths + index * 4, 4));
                if (length != uint.MaxValue) texts[index] = Encoding.UTF8.GetString(bytes, Take(length), (int)length);
            }

            return texts;
        }
    }

    // A field that names a row of a list of T rows. Lua writes the row's
    // id; packing resolves it in the nearest record that holds such a list
    // and C# reads the row's position there, or none.
    internal readonly struct C3Ref<T> where T : struct
    {
        private readonly int position;

        public C3Ref(int index) => position = index + 1;

        public bool HasValue => position > 0;
        public int Index => position > 0 ? position - 1 : throw new InvalidDataException($"A {typeof(T).Name} reference is missing.");
    }
}
