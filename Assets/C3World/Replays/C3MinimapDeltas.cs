// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace C3World
{
    // A sample stored against its layer's previous sample as a zstd
    // dictionary. Its header is "C3MD", its depth in the chain and the
    // previous sample's tick in 20 ASCII digits, which one SQL statement
    // follows down the chain.
    internal sealed class C3MinimapDeltas
    {
        private const int HeaderBytes = 25;
        private const int MaximumDepth = 5;
        private const int MaximumSampleBytes = 16 << 20;
        private readonly Dictionary<string, (long Tick, byte[] Bytes, int Depth)> previous = new();

        internal void Clear() => previous.Clear();

        internal byte[] Encode(C3MatchDatabase db, Compressor compressor, long tick, string layer, byte[] bytes)
        {
            if (bytes.Length > MaximumSampleBytes) throw new InvalidDataException("Oversized minimap sample.");
            long next = -1;
            byte[]? following = null;
            db.Query("SELECT tick,data FROM minimap WHERE tick>@p1 AND layer=@p2 ORDER BY tick LIMIT 1", row =>
            {
                next = row.GetInt64(0);
                following = row.GetFieldValue<byte[]>(1);
            }, tick, layer);
            if (following != null && Delta(following) && PreviousTick(following) == tick)
            {
                using var decoder = C3MatchContainer.NewDecompressor();
                byte[] detached = Read(db, decoder, next, layer);
                compressor.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, 9);
                db.Execute("UPDATE minimap SET data=@p1 WHERE tick=@p2 AND layer=@p3", compressor.Wrap(detached).ToArray(), next, layer);
            }
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, 9);
            byte[] stored = compressor.Wrap(bytes).ToArray();
            int depth = 0;
            if (previous.TryGetValue(layer, out var before) && before.Tick < tick && before.Depth < MaximumDepth && next < 0)
            {
                compressor.LoadDictionary(before.Bytes);
                byte[] delta;
                try { delta = compressor.Wrap(bytes).ToArray(); }
                finally { compressor.LoadDictionary(Array.Empty<byte>()); }
                if (delta.Length + HeaderBytes < stored.Length)
                {
                    stored = new byte[delta.Length + HeaderBytes];
                    stored[0] = 67; stored[1] = 51; stored[2] = 77; stored[3] = 68;
                    depth = before.Depth + 1;
                    stored[4] = (byte)depth;
                    Encoding.ASCII.GetBytes(before.Tick.ToString("D20", CultureInfo.InvariantCulture)).CopyTo(stored, 5);
                    delta.CopyTo(stored, HeaderBytes);
                }
            }
            if (!previous.TryGetValue(layer, out before) || tick >= before.Tick) previous[layer] = (tick, bytes, depth);
            return stored;
        }

        internal static byte[] Read(C3MatchDatabase db, Decompressor decompressor, long tick, string layer)
        {
            var chain = new List<(long Tick, long Raw, byte[] Data)>();
            // One statement keeps every dictionary and its dependent sample
            // in the same SQLite snapshot while a recording keeps growing.
            db.Query("WITH RECURSIVE samples(tick,raw_size,data,depth) AS (" +
                "SELECT tick,raw_size,data,0 FROM minimap WHERE tick=@p1 AND layer=@p2 UNION ALL " +
                "SELECT m.tick,m.raw_size,m.data,s.depth+1 FROM minimap m JOIN samples s " +
                "ON m.tick=CAST(substr(s.data,6,20) AS INTEGER) AND m.layer=@p2 " +
                "WHERE substr(s.data,1,4)=X'43334d44' AND s.depth<@p3 AND m.tick<s.tick) " +
                "SELECT tick,raw_size,data FROM samples ORDER BY depth DESC", row =>
            {
                long raw = row.GetInt64(1);
                if (raw < 0 || raw > MaximumSampleBytes) throw new InvalidDataException("Oversized minimap sample.");
                chain.Add((row.GetInt64(0), raw, row.GetFieldValue<byte[]>(2)));
            }, tick, layer, MaximumDepth);
            byte[]? decoded = null;
            long decodedTick = -1;
            foreach (var sample in chain)
            {
                if (Delta(sample.Data))
                {
                    if (sample.Data[4] is < 1 or > MaximumDepth || decoded == null || PreviousTick(sample.Data) != decodedTick)
                        throw new InvalidDataException("A minimap delta has no bounded predecessor.");
                    decompressor.LoadDictionary(decoded);
                    try { decoded = C3MatchContainer.Inflate(decompressor, sample.Data.AsSpan(HeaderBytes).ToArray(), sample.Raw); }
                    finally { decompressor.LoadDictionary(Array.Empty<byte>()); }
                }
                else decoded = C3MatchContainer.Inflate(decompressor, sample.Data, sample.Raw);
                decodedTick = sample.Tick;
            }
            if (decoded == null || decodedTick != tick) throw new InvalidDataException("The minimap sample disappeared during reading.");
            return decoded;
        }

        private static bool Delta(byte[] bytes) => bytes.Length >= HeaderBytes &&
            bytes[0] == 67 && bytes[1] == 51 && bytes[2] == 77 && bytes[3] == 68;

        private static long PreviousTick(byte[] bytes) =>
            long.TryParse(Encoding.ASCII.GetString(bytes, 5, 20), NumberStyles.None, CultureInfo.InvariantCulture, out long tick)
                ? tick : throw new InvalidDataException("Invalid minimap predecessor tick.");
    }
}
