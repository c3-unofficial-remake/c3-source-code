// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace C3World
{
    // How a column is stored. A column is one container row: a raw
    // little-endian array with no inner framing. The filters make it compress
    // well under the container's zstd; the manifest records each column's
    // encoding, so a column can change it without the layout changing.
    internal enum C3ColumnEncoding : byte
    {
        Raw,
        // Byte planes of the element: every first byte, then every second.
        Shuffle,
        // The integer difference from the element `parameter` back (from
        // the one before for the first `parameter`), then shuffled. A grid
        // with `parameter` its row length deltas against its neighbour.
        Delta
    }

    // The column primitives every file format of ours shares: the world,
    // world snapshots, and later host migration. Everything here runs on
    // any thread; the filters are Burst direct calls (C3ColumnFilters).
    internal static class C3Columns
    {
        // The most a format's columns may hold in all, inflated.
        public const long MaximumTotalBytes = C3SnapshotTables.MaximumBytes;
        public const int MaximumStringBytes = 64 << 10;
        // A world snapshot stores a column per field of every saved type.
        public const int MaximumColumns = 4096;

        public static void RequireLittleEndian()
        {
            if (!BitConverter.IsLittleEndian)
            {
                throw new PlatformNotSupportedException("C3 files are little-endian.");
            }
        }
    }

    // Columns in the making; Encode filters them.
    internal sealed class C3ColumnWriter
    {
        private readonly List<Column> columns = new();
        private long total;

        public void Bytes(string name, byte[] values) => Add(name, values, 1, values.Length, C3ColumnEncoding.Raw, 1);

        public void Ints(string name, int[] values, C3ColumnEncoding encoding = C3ColumnEncoding.Shuffle,
            int stride = 1) => Add(name, Copy(values, sizeof(int)), sizeof(int), values.Length, encoding, stride);

        // From unmanaged memory a capture owns: copied here, on the worker
        // that encodes, so the capture itself allocates nothing large.
        public void Bytes(string name, ReadOnlyMemory<byte> values) => Bytes(name, values.ToArray());

        public void Ints(string name, ReadOnlyMemory<int> values) =>
            Add(name, MemoryMarshal.AsBytes(values.Span).ToArray(), sizeof(int), values.Length, C3ColumnEncoding.Shuffle, 1);

        public void ULongs(string name, ReadOnlyMemory<ulong> values, C3ColumnEncoding encoding) =>
            Add(name, MemoryMarshal.AsBytes(values.Span).ToArray(), sizeof(ulong), values.Length, encoding, 1);

        // Values of `elementSize` bytes the caller packed; one-byte values stay raw.
        public void Values(string name, byte[] values, int elementSize, C3ColumnEncoding encoding, int stride = 1) =>
            Add(name, values, elementSize, values.Length / elementSize,
                elementSize > 1 ? encoding : C3ColumnEncoding.Raw, stride);

        // A string table: the UTF-8 bytes of every string in turn, and
        // their lengths. Returns the byte count for the manifest.
        public int Strings(IReadOnlyList<string> values)
        {
            byte[][] encoded = new byte[values.Count][];
            int[] lengths = new int[values.Count];
            long bytes = 0;
            for (int index = 0; index < values.Count; index++)
            {
                encoded[index] = Encoding.UTF8.GetBytes(values[index]);
                if (encoded[index].Length > C3Columns.MaximumStringBytes)
                {
                    throw new InvalidDataException($"The string {index} takes {encoded[index].Length} bytes.");
                }

                lengths[index] = encoded[index].Length;
                bytes += lengths[index];
            }

            byte[] text = new byte[checked((int)bytes)];
            for (int index = 0, at = 0; index < encoded.Length; at += encoded[index].Length, index++)
            {
                encoded[index].CopyTo(text, at);
            }

            Bytes("strings.bin", text);
            Ints("string-lengths.bin", lengths);
            return text.Length;
        }

        // The filtered entries under the prefix, and the column table for
        // the manifest.
        public IReadOnlyList<(string Entry, byte[] Bytes)> Encode(string prefix, BinaryWriter table)
        {
            C3Columns.RequireLittleEndian();
            List<(string, byte[])> entries = new(columns.Count);
            table.Write(columns.Count);
            // The columns are this writer's: each shuffles in place through
            // one scratch, so a save makes no second copy of its world.
            byte[] planes = Array.Empty<byte>();
            foreach (Column column in columns)
            {
                byte[] bytes = column.Bytes;
                if (column.Encoding == C3ColumnEncoding.Delta)
                {
                    if (column.ElementSize == sizeof(int)) Delta<int>(bytes, column.Parameter);
                    else Delta<long>(bytes, column.Parameter);
                }

                if (column.Encoding != C3ColumnEncoding.Raw)
                {
                    if (planes.Length < bytes.Length) planes = new byte[bytes.Length];
                    C3ColumnFilters.Shuffle(bytes, planes.AsSpan(0, bytes.Length), column.ElementSize);
                    planes.AsSpan(0, bytes.Length).CopyTo(bytes);
                }

                byte[] name = Encoding.UTF8.GetBytes(column.Name);
                table.Write((ushort)name.Length);
                table.Write(name);
                table.Write((byte)column.Encoding);
                table.Write(column.ElementSize);
                table.Write(column.Count);
                table.Write(column.Parameter);
                entries.Add((prefix + column.Name, bytes));
            }

            return entries;
        }

        private static void Delta<T>(byte[] bytes, int stride) where T : unmanaged
        {
            T[] values = new T[bytes.Length / System.Runtime.InteropServices.Marshal.SizeOf<T>()];
            Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
            C3ColumnFilters.Delta(values, stride);
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        }

        private void Add(string name, byte[] bytes, int elementSize, int count, C3ColumnEncoding encoding, int parameter)
        {
            if (encoding == C3ColumnEncoding.Delta && elementSize is not (sizeof(int) or sizeof(long)))
            {
                throw new ArgumentException($"Column {name} cannot delta {elementSize}-byte elements.");
            }

            // The decoder's limits: a file it cannot open is never written.
            if (columns.Count == C3Columns.MaximumColumns)
            {
                throw new InvalidDataException($"The columns pass {C3Columns.MaximumColumns} at {name}.");
            }

            total += bytes.Length;
            if (total > C3Columns.MaximumTotalBytes)
            {
                throw new InvalidDataException($"The columns pass {C3Columns.MaximumTotalBytes} bytes at {name}.");
            }

            columns.Add(new Column(name, bytes, elementSize, count, encoding, Math.Max(1, parameter)));
        }

        private static byte[] Copy(Array values, int elementSize)
        {
            byte[] bytes = new byte[values.Length * elementSize];
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
            return bytes;
        }

        private sealed class Column
        {
            public Column(string name, byte[] bytes, int elementSize, int count, C3ColumnEncoding encoding,
                int parameter)
            {
                Name = name;
                Bytes = bytes;
                ElementSize = elementSize;
                Count = count;
                Encoding = encoding;
                Parameter = parameter;
            }

            public string Name { get; }
            public byte[] Bytes { get; }
            public int ElementSize { get; }
            public int Count { get; }
            public C3ColumnEncoding Encoding { get; }
            public int Parameter { get; }
        }
    }

    // The columns a manifest lists, read and checked against what the
    // manifest's own counts make them. Archives come from other machines:
    // before anything inflates, every column must be exactly the size its
    // count makes it, all of them together within the format's budget, and
    // each entry's compressed bytes no more than those contents can take.
    internal sealed class C3ColumnReader
    {
        private readonly Dictionary<string, (C3ColumnEncoding Encoding, int ElementSize, int Count, int Parameter)>
            table = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> inflated = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int ElementSize, long Count)> expected = new(StringComparer.Ordinal);
        private readonly List<string> order = new();

        public C3ColumnReader(BinaryReader manifest)
        {
            C3Columns.RequireLittleEndian();
            int count = manifest.ReadInt32();
            if (count is < 0 or > C3Columns.MaximumColumns)
            {
                throw new InvalidDataException($"The manifest lists {count} columns.");
            }

            for (int index = 0; index < count; index++)
            {
                int nameLength = manifest.ReadUInt16();
                byte[] name = manifest.ReadBytes(nameLength);
                C3ColumnEncoding encoding = (C3ColumnEncoding)manifest.ReadByte();
                int elementSize = manifest.ReadInt32();
                int elements = manifest.ReadInt32();
                int parameter = manifest.ReadInt32();
                if (name.Length != nameLength || !Enum.IsDefined(typeof(C3ColumnEncoding), encoding) ||
                    elementSize is < 0 or > 1 << 16 || elements < 0 || parameter < 1 ||
                    encoding == C3ColumnEncoding.Delta && elementSize is not (4 or 8) ||
                    encoding != C3ColumnEncoding.Raw && elementSize == 0 ||
                    !table.TryAdd(Encoding.UTF8.GetString(name), (encoding, elementSize, elements, parameter)))
                {
                    throw new InvalidDataException($"The manifest's column {index} is invalid.");
                }

                order.Add(Encoding.UTF8.GetString(name));
            }
        }

        // The column this name must be, from the manifest's counts.
        public void Expect(string name, int elementSize, long count) => expected[name] = (elementSize, count);

        // The columns under this name prefix go unread.
        public void Skip(string prefix)
        {
            order.RemoveAll(name => name.StartsWith(prefix, StringComparison.Ordinal));
            foreach (string name in table.Keys.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                table.Remove(name);
        }

        public void ExpectStrings(int count, int bytes)
        {
            Expect("strings.bin", 1, bytes);
            Expect("string-lengths.bin", 4, count);
        }

        // Inflates every expected column in parallel; unless `all`, the
        // manifest may list columns the caller leaves unread.
        public async Task LoadAsync(C3MatchContainerReader archive, string prefix, bool all = true)
        {
            if (all && expected.Count != table.Count)
            {
                throw new InvalidDataException(
                    $"The manifest lists {table.Count} columns; its counts make {expected.Count}.");
            }

            long total = 0;
            foreach (KeyValuePair<string, (int ElementSize, long Count)> column in expected)
            {
                long bytes = column.Value.Count * column.Value.ElementSize;
                total += bytes;
                string entry = prefix + column.Key;
                if (!table.TryGetValue(column.Key, out var listed) || listed.ElementSize != column.Value.ElementSize ||
                    listed.Count != column.Value.Count || !archive.Contains(entry) || archive.Size(entry) != bytes ||
                    archive.CompressedSize(entry) > bytes + bytes / 1000 + 1024 ||
                    total > C3Columns.MaximumTotalBytes)
                {
                    throw new InvalidDataException($"The column {column.Key} is not the size its manifest makes it.");
                }
            }

            List<string> names = new(expected.Keys);
            archive.ValidateDecodeBudget(names.ConvertAll(name => prefix + name));
            byte[][] read = await Task.WhenAll(names.ConvertAll(name => Task.Run(() => archive.Read(prefix + name))));
            for (int index = 0; index < names.Count; index++) inflated[names[index]] = read[index];
        }

        // The columns packed after the manifest, in its order, every one
        // expected.
        public void Load(BinaryReader packed)
        {
            if (expected.Count != order.Count)
                throw new InvalidDataException($"The manifest lists {order.Count} columns; its counts make {expected.Count}.");
            foreach (string name in order)
            {
                long bytes = expected.TryGetValue(name, out var column) ? column.Count * column.ElementSize : -1;
                if (bytes < 0 || table[name].ElementSize != column.ElementSize || table[name].Count != column.Count ||
                    bytes > packed.BaseStream.Length - packed.BaseStream.Position)
                    throw new InvalidDataException($"Truncated column {name}.");
                inflated[name] = packed.ReadBytes((int)bytes);
            }

            if (packed.BaseStream.Position != packed.BaseStream.Length)
                throw new InvalidDataException("The packed columns run past their manifest.");
        }

        public byte[] Bytes(string name) => Rows(name);

        // A column of rows as stored, shuffle undone.
        public byte[] Rows(string name)
        {
            var column = table[name];
            byte[] bytes = inflated[name];
            if (column.Encoding == C3ColumnEncoding.Raw || column.ElementSize <= 1) return bytes;
            byte[] rows = new byte[bytes.Length];
            C3ColumnFilters.Unshuffle(bytes, rows, column.ElementSize);
            return rows;
        }

        // A column's bytes as its writer packed them: shuffle and delta undone.
        public byte[] Values(string name)
        {
            byte[] bytes = Rows(name);
            var column = table[name];
            if (column.Encoding == C3ColumnEncoding.Delta)
                C3ColumnFilters.Undelta(bytes, column.ElementSize, column.Parameter);
            return bytes;
        }

        public int[] Ints(string name) => Values<int>(name);
        public ulong[] ULongs(string name) => Values<ulong>(name);

        public string[] Strings(int byteCount)
        {
            byte[] text = Bytes("strings.bin");
            int[] lengths = Ints("string-lengths.bin");
            string[] strings = new string[lengths.Length];
            int at = 0;
            for (int index = 0; index < lengths.Length; index++)
            {
                if (lengths[index] < 0 || lengths[index] > C3Columns.MaximumStringBytes ||
                    lengths[index] > byteCount - at)
                {
                    throw new InvalidDataException($"The string {index} runs past its table.");
                }

                strings[index] = Encoding.UTF8.GetString(text, at, lengths[index]);
                at += lengths[index];
            }

            return at == byteCount ? strings : throw new InvalidDataException("The string table has unused bytes.");
        }

        private T[] Values<T>(string name) where T : unmanaged
        {
            var column = table[name];
            int size = System.Runtime.InteropServices.Marshal.SizeOf<T>();
            if (column.ElementSize != size)
            {
                throw new InvalidDataException($"The column {name} holds {column.ElementSize}-byte values.");
            }

            byte[] bytes = inflated[name];
            T[] values = new T[column.Count];
            if (column.Encoding == C3ColumnEncoding.Raw)
            {
                Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
                return values;
            }

            C3ColumnFilters.Unshuffle(bytes, values);
            if (column.Encoding == C3ColumnEncoding.Delta) C3ColumnFilters.Undelta(values, column.Parameter);
            return values;
        }
    }

    // Tables of [C3SnapshotRow] rows in a manifest and a column per field,
    // by name: the world file's and a snapshot's.
    internal static class C3RowTables
    {
        // Entity indices and catalog numbers climb; other values shuffle.
        public static C3ColumnEncoding Encoding(C3SnapshotFieldKind kind) =>
            kind is C3SnapshotFieldKind.Entity or C3SnapshotFieldKind.Definition or C3SnapshotFieldKind.Research or
                C3SnapshotFieldKind.Country or C3SnapshotFieldKind.Text
                ? C3ColumnEncoding.Delta
                : C3ColumnEncoding.Shuffle;

        // Tables in one blob: the manifest, then each column in its order.
        public static byte[] Pack(IReadOnlyList<C3SnapshotTable> tables)
        {
            C3ColumnWriter columns = new();
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            Write(writer, columns, tables, C3SnapshotFormat.Build.Current, "");
            // Only the enums these tables use: a small blob carries no others.
            HashSet<string?> used = new(tables.SelectMany(table => C3SnapshotTables.Layout(table.Id).Fields)
                .Select(field => field.Enum));
            C3EnumTable.Write(writer, C3SnapshotLayouts.Enums.Where(pair => used.Contains(pair.Key)));
            foreach ((string _, byte[] bytes) in columns.Encode("", writer)) writer.Write(bytes);
            writer.Flush();
            return stream.ToArray();
        }

        // A packed blob's tables. `rows` bounds a table's row count by name.
        public static C3SnapshotReader Unpack(byte[] bytes, Func<string, long> rows)
        {
            using BinaryReader reader = new(new MemoryStream(bytes, writable: false));
            try
            {
                C3SnapshotTable[] tables = Read(reader, C3SnapshotFormat.Build.Current, (_, name) => rows(name), 16);
                Dictionary<string, C3EnumRemap> remaps = C3EnumTable.Remaps(C3EnumTable.Read(reader), C3SnapshotLayouts.Enums);
                C3ColumnReader columns = new(reader);
                Expect(columns, tables, "");
                columns.Load(reader);
                Load(columns, tables, "", remaps);
                return new C3SnapshotReader("", tables, Array.Empty<string>(), null, null);
            }
            catch (EndOfStreamException exception)
            {
                throw new InvalidDataException("Truncated packed tables.", exception);
            }
        }

        // A table's field column: root, then section, table and field by name.
        public static string Entry(string root, C3SnapshotTable table, string field) =>
            root + (table.Section.Length == 0 ? "" : table.Section + "/") + table.Name + "/" + field + ".bin";

        // The manifest's tables (each one's section, name, row id and row
        // count, then its fields by name, kind and count), their columns into
        // `columns`.
        public static void Write(BinaryWriter manifest, C3ColumnWriter columns, IReadOnlyList<C3SnapshotTable> tables,
            IReadOnlyDictionary<string, C3SnapshotLayout> current, string root)
        {
            manifest.Write(tables.Count);
            foreach (C3SnapshotTable table in tables)
            {
                byte[] rows = table.Rows ?? throw new InvalidOperationException("A decoded table is not encoded again.");
                int size = table.Count == 0 ? 0 : rows.Length / table.Count;
                C3SnapshotField[] fields = current.TryGetValue(table.Id, out C3SnapshotLayout layout)
                    ? layout.Fields
                    : throw new InvalidOperationException($"{table.Id} has no snapshot layout; run C3/Snapshot/Regenerate Layouts.");
                C3SnapshotTables.WriteName(manifest, table.Section);
                C3SnapshotTables.WriteName(manifest, table.Name);
                C3SnapshotTables.WriteName(manifest, table.Id);
                manifest.Write(table.Count);
                manifest.Write(fields.Length);
                foreach (C3SnapshotField field in fields)
                {
                    C3SnapshotTables.WriteName(manifest, field.Name);
                    manifest.Write((byte)field.Kind);
                    manifest.Write(field.Count);
                    byte[] values = new byte[checked(table.Count * field.Size)];
                    if (table.Count != 0) C3ColumnFilters.Split(rows, size, field.Offset, field.Size, values);
                    bool delta = field.Name == table.Delta;
                    columns.Values(Entry(root, table, field.Name), values, field.ValueSize,
                        delta ? C3ColumnEncoding.Delta : Encoding(field.Kind), delta ? table.Stride : 1);
                }
            }
        }

        // The manifest's tables, each checked against this build's row:
        // `rows` bounds a table's row count by its section and name.
        public static C3SnapshotTable[] Read(BinaryReader manifest, IReadOnlyDictionary<string, C3SnapshotLayout> current,
            Func<string, string, long> rows, int maximumTables)
        {
            C3SnapshotTable[] tables = new C3SnapshotTable[C3SnapshotTables.Bounded(manifest.ReadInt32(), 0, maximumTables, "tables")];
            HashSet<(string, string)> names = new();
            for (int index = 0; index < tables.Length; index++)
            {
                string section = C3SnapshotTables.ReadName(manifest);
                string name = C3SnapshotTables.ReadName(manifest);
                string id = C3SnapshotTables.ReadName(manifest);
                int count = C3SnapshotTables.Bounded(manifest.ReadInt32(), 0, rows(section, name), $"{name} rows");
                var fields = C3SnapshotTables.ReadFields(manifest, $"{name} fields");
                if (!names.Add((section, name))) throw new InvalidDataException($"The file repeats the {section} {name} table.");
                if (!current.TryGetValue(id, out C3SnapshotLayout target))
                    throw new InvalidDataException($"This build has no {id} rows for the {section} {name} table.");
                C3SnapshotLayout layout = C3SnapshotTables.FileLayout(target, fields);
                if (layout.NeedsConversionTo(target))
                    throw new InvalidDataException($"This build cannot read the {section} {name} table; its row changed.");
                tables[index] = new C3SnapshotTable(section, name, id, count, layout);
            }

            return tables;
        }

        public static void Expect(C3ColumnReader columns, IEnumerable<C3SnapshotTable> tables, string root)
        {
            foreach (C3SnapshotTable table in tables)
            {
                foreach (C3SnapshotField field in table.File!.Fields)
                    columns.Expect(Entry(root, table, field.Name), field.ValueSize, (long)table.Count * field.Count);
            }
        }

        // Each table's field values, as this build numbers their enums.
        public static void Load(C3ColumnReader columns, IEnumerable<C3SnapshotTable> tables, string root,
            IReadOnlyDictionary<string, C3EnumRemap> remaps)
        {
            foreach (C3SnapshotTable table in tables)
            {
                table.Values = Array.ConvertAll(table.File!.Fields,
                    field => C3SnapshotTables.Remapped(columns.Values(Entry(root, table, field.Name)), field, remaps));
            }
        }
    }
}
