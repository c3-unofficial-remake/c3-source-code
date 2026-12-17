// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace C3World
{
    [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
    internal struct C3ReplayBatchDecoder : IJob
    {
        [ReadOnly] internal NativeArray<C3ReplayValueBlock.Row> Rows;
        [ReadOnly] internal NativeArray<Batch> Batches;
        [ReadOnly] internal NativeArray<int> ShapeStarts;
        [ReadOnly] internal NativeArray<int> ShapeColumns;
        [ReadOnly] internal NativeArray<int> ShapeKinds;
        [ReadOnly] internal NativeArray<int> Widths;
        [ReadOnly] internal NativeArray<ulong> Ids;
        [ReadOnly] internal NativeArray<byte> Constants;
        [ReadOnly] internal NativeArray<ulong> CommonValues;
        [ReadOnly] internal NativeArray<int> ValueStarts;
        [ReadOnly] internal NativeArray<ulong> Values;
        [ReadOnly] internal NativeArray<byte> Literals;
        [ReadOnly] internal NativeArray<Cursor> CursorUpdates;
        internal NativeArray<int> Cursors;
        internal NativeArray<byte> Output;
        internal NativeArray<int> Error;

        public void Execute()
        {
            for (int batch = 0; batch < Batches.Length; batch++)
            {
                Batch description = Batches[batch];
                if (description.Output < 0) continue;
                for (int cursor = description.FirstCursor; cursor < description.FirstCursor + description.CursorCount; cursor++)
                {
                    Cursor update = CursorUpdates[cursor];
                    Cursors[update.Column] = update.Occurrence;
                }
                int offset = description.Output;
                int end = offset + description.Length;
                int literal = description.Literal;
                int literalEnd = literal + description.LiteralLength;
                for (int row = description.First; row < description.First + description.Count; row++)
                {
                    var entry = Rows[row];
                    if (!CopyLiteral(entry.Offset, ref literal, literalEnd, ref offset, end)) return;
                    int kind = ShapeKinds[entry.Shape];
                    if (kind != C3ReplayValueBlock.MovementKind && !WriteScalar((ulong)kind, 1, ref offset, end)) return;
                    if (!WriteScalar(Ids[entry.EntityIndex], 0, ref offset, end)) return;
                    for (int field = ShapeStarts[entry.Shape]; field < ShapeStarts[entry.Shape + 1]; field++)
                    {
                        int column = ShapeColumns[field];
                        ulong value;
                        if (Constants[column] != 0) value = CommonValues[column];
                        else
                        {
                            value = Values[ValueStarts[column] + Cursors[column]];
                            Cursors[column]++;
                        }
                        if (!WriteScalar(value, Widths[column], ref offset, end)) return;
                    }
                }
                if (!CopyLiteral(description.Trailing, ref literal, literalEnd, ref offset, end) ||
                    offset != end || literal != literalEnd) return;
            }
            Error[0] = 0;
        }

        private bool CopyLiteral(int count, ref int literal, int literalEnd, ref int offset, int end)
        {
            if (count > end - offset || count > literalEnd - literal) return false;
            if (count != 0) NativeArray<byte>.Copy(Literals, literal, Output, offset, count);
            literal += count;
            offset += count;
            return true;
        }

        private bool WriteScalar(ulong value, int width, ref int offset, int end)
        {
            if (width != 0)
            {
                if (width > end - offset || value >> (width * 8) != 0) return false;
                for (int index = 0; index < width; index++) Output[offset++] = (byte)(value >> (index * 8));
                return true;
            }
            do
            {
                if (offset == end) return false;
                Output[offset++] = (byte)((value & 127) | (value > 127 ? 128UL : 0));
                value >>= 7;
            } while (value != 0);
            return true;
        }

        internal readonly struct Batch
        {
            internal readonly int First, Count, Trailing, Literal, LiteralLength, Output, Length, FirstCursor, CursorCount;
            internal Batch(int first, int count, int trailing, int literal, int literalLength, int output, int length,
                int firstCursor, int cursorCount)
            {
                First = first; Count = count; Trailing = trailing; Literal = literal;
                LiteralLength = literalLength; Output = output; Length = length;
                FirstCursor = firstCursor; CursorCount = cursorCount;
            }
        }

        internal readonly struct Cursor
        {
            internal readonly int Column, Occurrence;
            internal Cursor(int column, int occurrence) { Column = column; Occurrence = occurrence; }
        }
    }
}
