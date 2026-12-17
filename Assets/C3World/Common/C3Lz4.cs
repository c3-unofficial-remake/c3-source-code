// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace C3World
{
    // LZ4 block format (lz4.org, "LZ4 Block Format Description"): greedy
    // compression with a hash of 4-byte sequences that skips faster through
    // data without matches, and a decompressor that rejects anything but a
    // block that exactly fills its output. A stream's blocks may match the
    // stream's earlier bytes (its history, at most MaximumOffset back), as
    // reference LZ4's linked blocks do. Burst compiles both, for jobs and for
    // direct calls. The transport compresses its batches with it.
    [BurstCompile]
    internal static unsafe class C3Lz4
    {
        public const int HashEntries = 1 << HashLog;
        public const int HashLog = 12;
        public const int StreamHashLog = 16;
        public const int MaximumOffset = 65535;
        private const int MinimumMatch = 4;
        // The format keeps the last 5 bytes literal and starts no match in
        // the last 12.
        private const int LastLiterals = 5;
        private const int MatchLimit = 12;
        // After 2^SkipTrigger positions without a match, the search steps
        // over two at a time, then three, as reference LZ4 does.
        private const int SkipTrigger = 6;

        // The largest block a source of this size can compress to.
        public static int Bound(int length) => length + length / 255 + 16;

        // Returns the compressed length, or -1 when it does not fit.
        public static int Compress(ReadOnlySpan<byte> source, Span<byte> destination, Span<int> hashes)
        {
            if (hashes.Length < HashEntries)
            {
                throw new ArgumentException($"The hash table needs {HashEntries} entries.", nameof(hashes));
            }

            fixed (byte* input = source)
            fixed (byte* output = destination)
            fixed (int* table = hashes)
            {
                return Compress(input, source.Length, output, destination.Length, table);
            }
        }

        // A whole blob as one block after its length, for a transfer that
        // compresses well (the replica bootstrap).
        public static byte[] Pack(byte[] source)
        {
            byte[] packed = new byte[sizeof(int) + Bound(source.Length)];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packed, source.Length);
            int length = Compress(source, packed.AsSpan(sizeof(int)), new int[HashEntries]);
            return packed.AsSpan(0, sizeof(int) + length).ToArray();
        }

        // Null when it is malformed or unpacks past maximumBytes.
        public static byte[]? Unpack(byte[] packed, int maximumBytes)
        {
            if (packed.Length < sizeof(int)) return null;
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(packed);
            if (length <= 0 || length > maximumBytes) return null;
            byte[] source = new byte[length];
            return Decompress(packed.AsSpan(sizeof(int)), source) ? source : null;
        }

        // Fills destination exactly or fails.
        public static bool Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            fixed (byte* input = source)
            fixed (byte* output = destination)
            {
                return Decompress(input, source.Length, output, destination.Length);
            }
        }

        // hashes holds HashEntries entries.
        public static int Compress(byte* source, int length, byte* destination, int capacity, int* hashes)
        {
            UnsafeUtility.MemSet(hashes, 0xFF, HashEntries * sizeof(int));
            return CompressRange(source, 0, length, destination, capacity, hashes, HashLog);
        }

        // Compresses source[start..end) as the next block of a stream whose
        // earlier bytes are source[0..start). hashes holds 2^hashLog positions
        // in source, -1 for none, and carries them on to the stream's next
        // block.
        [BurstCompile]
        public static int CompressRange(byte* source, int start, int end, byte* destination, int capacity,
            int* hashes, int hashLog)
        {
            int input = start;
            int anchor = start;
            int output = 0;
            int limit = end - MatchLimit;
            int matchEnd = end - LastLiterals;
            int attempts = 1 << SkipTrigger;
            while (input < limit)
            {
                uint sequence = *(uint*)(source + input);
                int hash = (int)((sequence * 2654435761u) >> (32 - hashLog));
                int reference = hashes[hash];
                hashes[hash] = input;
                if (reference < 0 || input - reference > MaximumOffset || *(uint*)(source + reference) != sequence)
                {
                    input += attempts++ >> SkipTrigger;
                    continue;
                }

                attempts = 1 << SkipTrigger;
                while (input > anchor && reference > 0 && source[input - 1] == source[reference - 1])
                {
                    input--;
                    reference--;
                }

                int match = MinimumMatch;
                while (input + match + sizeof(ulong) <= matchEnd)
                {
                    ulong difference = *(ulong*)(source + input + match) ^ *(ulong*)(source + reference + match);
                    if (difference != 0)
                    {
                        match += math.tzcnt(difference) >> 3;
                        goto Found;
                    }

                    match += sizeof(ulong);
                }

                while (input + match < matchEnd && source[input + match] == source[reference + match])
                {
                    match++;
                }

                Found:
                if (!Sequence(source + anchor, input - anchor, input - reference, match, destination, capacity,
                        ref output))
                {
                    return -1;
                }

                input += match;
                anchor = input;
            }

            return Sequence(source + anchor, end - anchor, 0, 0, destination, capacity, ref output) ? output : -1;
        }

        // Keeps a stream's last keep bytes at its start and moves its hashed
        // positions with them; returns the new length.
        [BurstCompile]
        public static int SlideHistory(byte* bytes, int length, int keep, int* hashes, int hashLog)
        {
            int shift = length - keep;
            UnsafeUtility.MemMove(bytes, bytes + shift, keep);
            for (int index = 0; index < 1 << hashLog; index++)
            {
                hashes[index] = hashes[index] < shift ? -1 : hashes[index] - shift;
            }

            return keep;
        }

        public static bool Decompress(byte* source, int length, byte* destination, int capacity) =>
            DecompressBlock(source, length, destination, capacity, 0) != 0;

        // The history bytes before destination are the stream's earlier
        // bytes, which matches may copy from. Burst entry points return int:
        // 1 for success.
        [BurstCompile]
        public static int DecompressBlock(byte* source, int length, byte* destination, int capacity, int history)
        {
            int input = 0;
            int output = 0;
            while (input < length)
            {
                byte token = source[input++];
                if (!Length(source, length, ref input, token >> 4, out int literals) ||
                    literals > length - input || literals > capacity - output)
                {
                    return 0;
                }

                UnsafeUtility.MemCpy(destination + output, source + input, literals);
                input += literals;
                output += literals;
                if (input == length)
                {
                    break;
                }

                if (length - input < 2)
                {
                    return 0;
                }

                int offset = source[input] | source[input + 1] << 8;
                input += 2;
                if (offset == 0 || offset > output + history ||
                    !Length(source, length, ref input, token & 15, out int match))
                {
                    return 0;
                }

                match += MinimumMatch;
                if (match > capacity - output)
                {
                    return 0;
                }

                if (offset >= match)
                {
                    UnsafeUtility.MemCpy(destination + output, destination + output - offset, match);
                    output += match;
                }
                else
                {
                    for (int index = 0; index < match; index++, output++)
                    {
                        destination[output] = destination[output - offset];
                    }
                }
            }

            return output == capacity ? 1 : 0;
        }

        private static bool Sequence(byte* literals, int literalCount, int offset, int match, byte* destination,
            int capacity, ref int output)
        {
            int extra = match == 0 ? 0 : match - MinimumMatch;
            int needed = 1 + literalCount / 255 + 1 + literalCount + (match == 0 ? 0 : 2 + extra / 255 + 1);
            if (needed > capacity - output)
            {
                return false;
            }

            destination[output++] = (byte)((math.min(literalCount, 15) << 4) | math.min(extra, 15));
            WriteLength(literalCount, destination, ref output);
            UnsafeUtility.MemCpy(destination + output, literals, literalCount);
            output += literalCount;
            if (match == 0)
            {
                return true;
            }

            destination[output++] = (byte)offset;
            destination[output++] = (byte)(offset >> 8);
            WriteLength(extra, destination, ref output);
            return true;
        }

        private static void WriteLength(int length, byte* destination, ref int output)
        {
            if (length < 15)
            {
                return;
            }

            for (length -= 15; length >= 255; length -= 255)
            {
                destination[output++] = 255;
            }

            destination[output++] = (byte)length;
        }

        private static bool Length(byte* source, int sourceLength, ref int input, int nibble, out int length)
        {
            length = nibble;
            if (nibble != 15)
            {
                return true;
            }

            byte next;
            do
            {
                if (input == sourceLength || length > int.MaxValue - 255)
                {
                    return false;
                }

                next = source[input++];
                length += next;
            }
            while (next == 255);
            return true;
        }
    }
}
