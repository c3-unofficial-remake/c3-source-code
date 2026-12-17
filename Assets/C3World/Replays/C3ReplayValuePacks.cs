// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using System.Security.Cryptography;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace C3World
{
    // Reads replay rows whether plain or packed, keeping recently decoded
    // blocks; stores, unpacks and prunes value blocks in a match file.
    internal sealed class C3ReplayValuePacks
    {
        internal const string Prefix = "replay/value-blocks/";
        internal const int MaximumRawBytes = C3ReplayValueBlock.MaximumRawBytes;
        private const long MaximumCacheBytes = 128L << 20;
        // A packed row holds a reference instead of a zstd frame: "C3VB", the
        // SHA-256 of its block's stored bytes, and its index in the block.
        internal const string ReferenceRows = "CASE WHEN length(data)=40 THEN substr(data,1,4)=X'43335642' ELSE 0 END";
        private readonly object gate = new();
        private readonly LinkedList<(byte[] Reference, byte[][] Batches, long Bytes)> cache = new();
        private long cachedBytes;

        internal void Clear()
        {
            lock (gate) { cache.Clear(); cachedBytes = 0; }
        }

        private static bool Reference(byte[] bytes) => bytes.Length == 40 &&
            bytes[0] == 67 && bytes[1] == 51 && bytes[2] == 86 && bytes[3] == 66;

        internal static string Name(byte[] reference) => Prefix +
            BitConverter.ToString(reference, 4, 32).Replace("-", "").ToLowerInvariant() + ".bin";

        internal byte[]? Read(C3MatchDatabase db, Decompressor decompressor, long sequence) =>
            ReadRecord(db, decompressor, sequence, checkpoint: false);

        internal List<byte[]> ReadMany(C3MatchDatabase db, Decompressor decompressor, IReadOnlyList<long> sequences)
        {
            var selections = new Dictionary<string, ISet<int>>(StringComparer.Ordinal);
            var firsts = new List<long>();
            foreach (long sequence in sequences)
                db.Query("SELECT substr(data,1,40) FROM replay_feed WHERE seq=@p1", row =>
                {
                    byte[] data = row.GetFieldValue<byte[]>(0);
                    if (!Reference(data)) return;
                    string name = Name(data);
                    if (!selections.TryGetValue(name, out ISet<int> wanted))
                    {
                        selections.Add(name, wanted = new HashSet<int>());
                        firsts.Add(sequence);
                    }
                    wanted.Add(checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(36))));
                }, sequence);
            // A seek's tail often crosses a block boundary: decode the blocks
            // side by side, then read every batch from the cache.
            if (firsts.Count > 1)
            {
                try
                {
                    Parallel.ForEach(firsts, sequence =>
                    {
                        using var own = C3MatchContainer.NewDecompressor();
                        ReadRecord(db, own, sequence, checkpoint: false, selections);
                    });
                }
                catch (AggregateException error)
                {
                    ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw();
                }
            }
            var batches = new List<byte[]>(sequences.Count);
            foreach (long sequence in sequences)
                batches.Add(ReadRecord(db, decompressor, sequence, checkpoint: false, selections) ??
                    throw new InvalidDataException("The replay batch disappeared during reading."));
            return batches;
        }

        internal byte[] ReadCheckpoint(C3MatchDatabase db, Decompressor decompressor, long tick) =>
            ReadRecord(db, decompressor, tick, checkpoint: true) ??
                throw new InvalidDataException("The replay checkpoint disappeared during reading.");

        private byte[]? ReadRecord(C3MatchDatabase db, Decompressor decompressor, long key, bool checkpoint,
            IReadOnlyDictionary<string, ISet<int>>? selections = null)
        {
            string table = checkpoint ? "replay_checkpoints" : "replay_feed";
            string column = checkpoint ? "tick" : "seq";
            byte[]? data = null, packed = null;
            long raw = 0, blockSize = 0;
            db.Query($"SELECT raw_size,data FROM {table} WHERE {column}=@p1", row =>
            {
                raw = row.GetInt64(0);
                data = row.GetFieldValue<byte[]>(1);
            }, key);
            if (data == null) return null;
            if (!Reference(data)) return C3MatchContainer.Inflate(decompressor, data, raw);
            if (Cached(data) is { } cached) return Selected(cached, data, raw);
            // The row and its block come from one SQLite snapshot, even when
            // the recorder replaces their representation meanwhile. SQLite
            // reads a selected blob whole, so only a cache miss selects it.
            db.Query($"SELECT r.raw_size,r.data,p.raw_size,p.data FROM {table} r LEFT JOIN parts p " +
                $"ON p.name=@p2 || lower(hex(substr(r.data,5,32))) || '.bin' WHERE r.{column}=@p1", row =>
            {
                raw = row.GetInt64(0);
                data = row.GetFieldValue<byte[]>(1);
                if (!Reference(data)) return;
                if (row.IsDBNull(2) || row.GetInt64(2) > MaximumRawBytes)
                    throw new InvalidDataException("A replay row has no bounded value block.");
                blockSize = row.GetInt64(2);
                packed = row.GetFieldValue<byte[]>(3);
            }, key, Prefix);
            if (data == null) return null;
            if (!Reference(data)) return C3MatchContainer.Inflate(decompressor, data, raw);
            if (packed == null) throw new InvalidDataException("A replay row has no value block.");
            int wanted = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(36)));
            ISet<int>? selected = checkpoint ? new HashSet<int> { wanted } :
                selections != null && selections.TryGetValue(Name(data), out ISet<int> range) ? range : null;
            byte[][] decoded = C3ReplayValueBlock.Decode(C3MatchContainer.Inflate(decompressor, packed, blockSize), selected);
            lock (gate)
            {
                for (var entry = cache.First; entry != null; entry = entry.Next)
                {
                    if (!SameBlock(data, entry.Value.Reference)) continue;
                    for (int index = 0; index < decoded.Length; index++)
                        if (decoded[index].Length == 0) decoded[index] = entry.Value.Batches[index];
                    cachedBytes -= entry.Value.Bytes;
                    cache.Remove(entry);
                    break;
                }
                long bytes = decoded.Sum(batch => (long)batch.Length);
                cache.AddFirst((data, decoded, bytes));
                cachedBytes += bytes;
                while (cachedBytes > MaximumCacheBytes && cache.Count > 1)
                {
                    cachedBytes -= cache.Last!.Value.Bytes;
                    cache.RemoveLast();
                }
            }
            return Selected(decoded, data, raw);
        }

        // The decoded block holding the referenced batch, if the cache has it.
        private byte[][]? Cached(byte[] reference)
        {
            uint requested = BinaryPrimitives.ReadUInt32LittleEndian(reference.AsSpan(36));
            lock (gate)
                for (var entry = cache.First; entry != null; entry = entry.Next)
                {
                    if (!SameBlock(reference, entry.Value.Reference)) continue;
                    if (requested >= entry.Value.Batches.Length || entry.Value.Batches[requested].Length == 0) return null;
                    cache.Remove(entry);
                    cache.AddFirst(entry);
                    return entry.Value.Batches;
                }
            return null;
        }

        private static bool SameBlock(byte[] reference, byte[] other) =>
            reference.AsSpan(0, 36).SequenceEqual(other.AsSpan(0, 36));

        private static byte[] Selected(byte[][] batches, byte[] reference, long raw)
        {
            uint index = BinaryPrimitives.ReadUInt32LittleEndian(reference.AsSpan(36));
            if (index >= batches.Length || batches[index].LongLength != raw)
                throw new InvalidDataException("A replay value reference changed its payload size.");
            return batches[index];
        }

        internal static Prepared Prepare(IReadOnlyList<long> keys, IReadOnlyList<byte[]> batches,
            IReadOnlyDictionary<string, C3WireLayout> layouts, bool checkpoint, bool verify = false)
        {
            if (batches.Sum(batch => (long)batch.Length) > MaximumRawBytes || batches.Count is < 1 or > 4096)
                throw new InvalidDataException("Replay value block exceeds its bound.");
            byte[] encoded = new C3ReplayValueBlock(layouts).Encode(batches);
            if (encoded.Length > MaximumRawBytes) throw new InvalidDataException("Replay value block exceeds its bound.");
            if (verify)
            {
                byte[][] decoded = C3ReplayValueBlock.Decode(encoded);
                if (decoded.Length != batches.Count) throw new InvalidDataException("Replay value block changed its row count.");
                for (int batch = 0; batch < batches.Count; batch++)
                    if (!decoded[batch].AsSpan().SequenceEqual(batches[batch]))
                        throw new InvalidDataException("Replay value block changed a recorded byte.");
            }
            using var compressor = new Compressor(9);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
            byte[] packed = compressor.Wrap(encoded).ToArray();
            byte[] reference = new byte[40];
            reference[0] = 67; reference[1] = 51; reference[2] = 86; reference[3] = 66;
            using (var hash = SHA256.Create()) hash.ComputeHash(packed).CopyTo(reference, 4);
            return new Prepared(keys.ToArray(), batches.Select(batch => batch.Length).ToArray(), checkpoint,
                encoded.Length, packed, reference);
        }

        internal sealed class Prepared
        {
            private readonly long[] keys;
            private readonly int[] sizes;
            private readonly bool checkpoint;
            private readonly int encodedSize;
            private readonly byte[] packed, reference;

            internal Prepared(long[] keys, int[] sizes, bool checkpoint, int encodedSize, byte[] packed, byte[] reference)
            {
                this.keys = keys; this.sizes = sizes; this.checkpoint = checkpoint;
                this.encodedSize = encodedSize; this.packed = packed; this.reference = reference;
            }

            internal bool Checkpoint => checkpoint;
            internal long LastKey => keys[^1];

            internal void Write(C3MatchContainerWriter writer) => writer.Transaction(file =>
            {
                file.Database.Execute("INSERT OR IGNORE INTO parts VALUES(@p1,@p2,@p3)", Name(reference), encodedSize, packed);
                for (int index = 0; index < keys.Length; index++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(reference.AsSpan(36), (uint)index);
                    string table = checkpoint ? "replay_checkpoints" : "replay_feed";
                    string column = checkpoint ? "tick" : "seq";
                    file.Database.Execute($"UPDATE {table} SET data=@p1,raw_size=@p2 WHERE {column}=@p3",
                        reference, sizes[index], keys[index]);
                }
            });
        }

        internal static void PrepareCut(C3MatchDatabase db, long first, long tick)
        {
            var rows = new List<(bool Checkpoint, long Key)>();
            db.Scan($"SELECT seq FROM replay_feed WHERE seq<@p1 AND {ReferenceRows} AND substr(data,1,36) IN " +
                $"(SELECT substr(data,1,36) FROM replay_feed WHERE seq>=@p1 AND {ReferenceRows})",
                row => rows.Add((false, row.GetInt64(0))), first);
            db.Scan($"SELECT tick FROM replay_checkpoints WHERE tick<=@p1 AND resume_seq<@p2 AND {ReferenceRows} " +
                "AND substr(data,1,36) IN (SELECT substr(data,1,36) FROM replay_checkpoints " +
                $"WHERE (tick>@p1 OR resume_seq>=@p2) AND {ReferenceRows})",
                row => rows.Add((true, row.GetInt64(0))), tick, first);
            Unpack(db, rows);
        }

        internal static void UnpackAll(C3MatchDatabase db)
        {
            var rows = new List<(bool Checkpoint, long Key)>();
            db.Scan($"SELECT seq FROM replay_feed WHERE {ReferenceRows} ORDER BY seq", row => rows.Add((false, row.GetInt64(0))));
            db.Scan($"SELECT tick FROM replay_checkpoints WHERE {ReferenceRows} ORDER BY tick", row => rows.Add((true, row.GetInt64(0))));
            Unpack(db, rows);
            Prune(db);
        }

        private static void Unpack(C3MatchDatabase db, IReadOnlyList<(bool Checkpoint, long Key)> rows)
        {
            var packs = new C3ReplayValuePacks();
            using var decompressor = C3MatchContainer.NewDecompressor();
            using var compressor = new Compressor();
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
            foreach (var row in rows)
            {
                byte[] bytes = packs.ReadRecord(db, decompressor, row.Key, row.Checkpoint) ??
                    throw new InvalidDataException("The replay row disappeared during unpacking.");
                compressor.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, row.Checkpoint ? 3 : 9);
                string table = row.Checkpoint ? "replay_checkpoints" : "replay_feed";
                string column = row.Checkpoint ? "tick" : "seq";
                db.Execute($"UPDATE {table} SET data=@p1 WHERE {column}=@p2", compressor.Wrap(bytes).ToArray(), row.Key);
            }
        }

        internal static void Prune(C3MatchDatabase db) =>
            db.Execute("DELETE FROM parts WHERE name>=@p1 AND name<@p2 AND name NOT IN " +
                $"(SELECT @p1 || lower(hex(substr(data,5,32))) || '.bin' FROM replay_feed WHERE {ReferenceRows} " +
                $"UNION SELECT @p1 || lower(hex(substr(data,5,32))) || '.bin' FROM replay_checkpoints WHERE {ReferenceRows})",
                Prefix, Prefix + "~");
    }
}
