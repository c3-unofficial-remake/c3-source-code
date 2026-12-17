// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace C3World
{
    internal static class C3MatchImportStream
    {
        // The receiver spools the bytes before importing, so declared field
        // lengths can also be checked against the actual remaining input.
        internal static void Assemble(string received, string destination, ulong tick, bool replay,
            CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(received);
                if (stream.Length > C3MatchFiles.MaximumTransferBytes)
                    throw new InvalidDataException("The match export is too large.");
                using var input = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                if (input.ReadUInt32() != C3MatchExportStream.Magic || ReadFlag(input) != replay || input.ReadUInt64() != tick)
                    throw new InvalidDataException("The match export does not match the offered save.");
                C3MatchMeta meta = C3MatchMeta.FromJson(ReadBytes(input, C3MatchExportStream.MaximumTextBytes));
                if (!meta.finished || meta.map == null || meta.setup == null || meta.players == null || meta.addons == null ||
                    meta.players.Any(player => player == null) || meta.addons.Any(addon => addon == null) || meta.Problem() != null)
                    throw new InvalidDataException("The match export has invalid metadata.");

                using (var writer = new C3MatchContainerWriter(destination, meta,
                    import: file => ReadTables(input, file.Database, replay, cancellationToken)))
                {
                    // The import committed its finished metadata with the rows.
                    writer.Abandon();
                }
                cancellationToken.ThrowIfCancellationRequested();
                using var saved = C3MatchContainerReader.Open(destination);
                Validate(saved, tick, replay, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (EndOfStreamException exception)
            {
                throw new InvalidDataException("The match export ended early.", exception);
            }
        }

        private static void Validate(C3MatchContainerReader saved, ulong tick, bool replay, CancellationToken cancellationToken)
        {
            if (saved.Snapshots.Count(row => row.Kind != C3SnapshotKind.Map) != (replay ? 0 : 1) ||
                saved.AutoCheckpoint != null || saved.SaveCheckpoint != (replay ? null : (ulong?)tick) ||
                saved.Snapshots.Any(row => row.Tick > tick || row.Kind != C3SnapshotKind.Map && row.Kind != C3SnapshotKind.Save))
                throw new InvalidDataException("The match export has invalid checkpoints.");
            var world = C3MatchWorldCodec.DecodeAsync(saved).GetAwaiter().GetResult();
            foreach (var row in saved.Snapshots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (row.Kind == C3SnapshotKind.Map)
                {
                    if (saved.HasWorldSnapshotParts(row.Tick) || saved.Terrain(row.Tick) == null)
                        throw new InvalidDataException("The match export has invalid terrain history.");
                }
                else
                {
                    using var snapshot = C3WorldSnapshot.DecodeAsync(saved, C3WorldSnapshot.Prefix(row.Tick)).GetAwaiter().GetResult();
                }
            }
            if (!saved.Contains(C3ReplayFeed.LayoutsEntry))
            {
                if (replay || saved.HasReplayPayloads)
                    throw new InvalidDataException("The match export is missing its replay layout table.");
                return;
            }
            C3ReplayFeed.ReadMeta(saved, out List<string> batches);
            try
            {
                C3ReplicaBootstrap.ValidateRecording(saved.Read(C3ReplayFeed.BootstrapEntry), world.Blueprint.Terrain, saved.Sids);
                C3ReplayFeed.OlderLayouts(saved, null);
                foreach (string batch in batches)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Reading a batch also checks every record's framing.
                    var records = new C3ReplayFeedCursor(saved.Read(batch));
                    if (!records.MoveNext()) throw new InvalidDataException("The match export has an empty replay batch.");
                }
                foreach (var checkpoint in saved.Checkpoints)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var records = new C3ReplayFeedCursor(saved.Read(checkpoint.Name));
                    if (records.Tick != checkpoint.Tick || !records.MoveNext())
                        throw new InvalidDataException("The match export has an invalid replay checkpoint.");
                    while (records.MoveNext()) cancellationToken.ThrowIfCancellationRequested();
                }
            }
            catch (Exception error) when (error is C3WireFormatException or ArgumentException or OverflowException)
            {
                throw new InvalidDataException("The match export has an invalid replay payload.", error);
            }
        }

        private static void ReadTables(BinaryReader input, C3MatchDatabase db, bool replay, CancellationToken cancellationToken)
        {
            using var decompressor = C3MatchContainer.NewDecompressor();
            var terrain = new HashSet<string>(StringComparer.Ordinal);
            var packs = new HashSet<long>();
            foreach (var table in C3MatchExportStream.Tables)
            {
                var fields = new object[table.Fields.Length];
                byte marker;
                while ((marker = input.ReadByte()) != C3MatchExportStream.End)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (marker != C3MatchExportStream.Row || replay && table.SaveOnly)
                        throw new InvalidDataException("The match export has an invalid row.");
                    for (int index = 0; index < fields.Length; index++)
                        fields[index] = ReadField(input, table.Fields[index]);

                    if ((table.Name == "parts" && (string)fields[0] == C3MatchWorldCodec.TerrainEntry) ||
                        (table.Name == "snapshot_parts" && (string)fields[1] == C3MatchContainer.TerrainPart))
                    {
                        byte[] record = C3MatchContainer.Inflate(decompressor, (byte[])fields[^1], (long)fields[^2]);
                        foreach (byte[] hash in C3TerrainChunks.Hashes(record)) terrain.Add(Convert.ToBase64String(hash));
                    }
                    if (table.Name == "terrain_chunks")
                    {
                        if (!terrain.Remove(Convert.ToBase64String((byte[])fields[0]))) continue;
                        packs.Add((long)fields[1]);
                    }
                    if (table.Name == "terrain_packs" && !packs.Remove((long)fields[0])) continue;
                    db.Execute(table.Insert, fields);
                }
            }
            if (terrain.Count != 0 || packs.Count != 0)
                throw new InvalidDataException("The match export is missing terrain chunks or packs.");
            if (input.BaseStream.ReadByte() != -1)
                throw new InvalidDataException("Unexpected data after the match export.");
        }

        private static object ReadField(BinaryReader input, char type) => type switch
        {
            'i' => input.ReadInt64(),
            'd' => input.ReadDouble(),
            's' => ReadText(input),
            'b' => ReadBytes(input, C3MatchDatabase.MaximumBlobBytes),
            'n' => ReadFlag(input) ? input.ReadInt64() : DBNull.Value,
            _ => throw new InvalidOperationException("Unknown match export field type.")
        };

        private static bool ReadFlag(BinaryReader input) => input.ReadByte() switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("The match export has an invalid flag.")
        };

        private static string ReadText(BinaryReader input)
        {
            byte[] bytes = ReadBytes(input, C3MatchExportStream.MaximumTextBytes);
            try { return new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException("The match export has invalid text.", exception);
            }
        }

        private static byte[] ReadBytes(BinaryReader input, int maximum)
        {
            int length = input.ReadInt32();
            if (length < 0 || length > maximum || length > input.BaseStream.Length - input.BaseStream.Position)
                throw new InvalidDataException("The match export has an invalid field length.");
            byte[] bytes = input.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return bytes;
        }
    }
}
