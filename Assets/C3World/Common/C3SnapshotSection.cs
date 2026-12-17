// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace C3World
{
    // The global system version once a server world was materialized or
    // continued: an entity whose chunk has not changed since is as the world
    // file declares it, so a snapshot names it instead of saving it.
    public struct C3WorldSnapshotBaseline : IComponentData
    {
        public uint Version;
    }

    // A server system's own state beyond its world's components, in a world
    // snapshot: named tables of rows. Writing runs
    // between ticks; reading runs on a fresh system, once the entities are
    // restored and before its first update, and replaces whatever the system
    // holds. Entities travel as snapshot indices.
    public interface IC3SnapshotSection
    {
        string SnapshotSection { get; }
        void WriteSnapshot(C3SnapshotWriter writer);
        void ReadSnapshot(C3SnapshotReader reader);
    }

    // A struct a world snapshot stores as table rows: a column per field of
    // its layout, generated into C3SnapshotLayouts under this storage id and
    // read back field by name, as a saved component is.
    [AttributeUsage(AttributeTargets.Struct)]
    public sealed class C3SnapshotRowAttribute : Attribute
    {
        public C3SnapshotRowAttribute(string id) => Id = id;

        public string Id { get; }
    }

    // A string of a world snapshot's string table, plus one: 0 is empty.
    public struct C3SnapshotText
    {
        public int Value;
    }

    internal static class C3SnapshotRow<T> where T : unmanaged
    {
        public static readonly string Id = typeof(T).GetCustomAttribute<C3SnapshotRowAttribute>()?.Id ??
            throw new InvalidOperationException($"{typeof(T).FullName} is no [C3SnapshotRow] struct.");
    }

    // One table of a section: captured rows at this build's layout with
    // entities as snapshot indices, or a decoded file's columns by field.
    internal sealed class C3SnapshotTable
    {
        // A captured table's rows are made when first read, on the worker
        // that encodes them, not on the tick that captured them.
        public C3SnapshotTable(string section, string name, string id, int count, Func<byte[]> rows)
        {
            Section = section;
            Name = name;
            Id = id;
            Count = count;
            this.rows = new Lazy<byte[]>(rows);
        }

        public C3SnapshotTable(string section, string name, string id, int count, C3SnapshotLayout file)
        {
            Section = section;
            Name = name;
            Id = id;
            Count = count;
            File = file;
        }

        public string Section { get; }
        public string Name { get; }
        public string Id { get; }
        public int Count { get; }
        private readonly Lazy<byte[]>? rows;
        public byte[]? Rows => rows?.Value;
        // A decoded table's layout in its file, and each field's values.
        public C3SnapshotLayout? File { get; }
        public byte[][] Values { get; set; } = Array.Empty<byte[]>();
        // The one field whose values go as differences, Stride values back.
        public string? Delta { get; set; }
        public int Stride { get; set; } = 1;
    }

    // A snapshot's strings, each once.
    internal sealed class C3SnapshotStrings
    {
        private readonly Dictionary<string, int> indices = new(StringComparer.Ordinal);

        public List<string> All { get; } = new();

        public C3SnapshotText Add(string value)
        {
            if (value.Length == 0) return default;
            if (!indices.TryGetValue(value, out int index))
            {
                index = All.Count;
                indices.Add(value, index);
                All.Add(value);
            }

            return new C3SnapshotText { Value = index + 1 };
        }
    }

    public sealed unsafe class C3SnapshotWriter
    {
        private readonly string section;
        private readonly NativeParallelHashMap<Entity, int> indices;
        private readonly C3SnapshotStrings strings;
        private readonly List<C3SnapshotTable> tables;

        internal C3SnapshotWriter(string section, NativeParallelHashMap<Entity, int> indices, C3SnapshotStrings strings,
            List<C3SnapshotTable> tables)
        {
            this.section = section;
            this.indices = indices;
            this.strings = strings;
            this.tables = tables;
        }

        // Whether the snapshot holds the entity: entries keyed by one it
        // does not hold are stale and left out. An entity outside the
        // snapshot (destroyed, or the session's) is written as null.
        public bool Holds(Entity entity) => entity != Entity.Null && indices.ContainsKey(entity);

        public C3SnapshotText Text(string value) => strings.Add(value);

        public void Row<T>(string table, T row) where T : unmanaged => Rows(table, new ReadOnlySpan<T>(&row, 1));

        public void Rows<T>(string table, ReadOnlySpan<T> rows) where T : unmanaged => Add(table, rows, false);

        public void Rows<T>(string table, T[] rows) where T : unmanaged => Add<T>(table, rows, false);

        // `delta`: the field whose values go as differences, `stride` back.
        public void Rows<T>(string table, T[] rows, string delta, int stride = 1) where T : unmanaged
        {
            Add<T>(table, rows, false);
            tables[^1].Delta = delta;
            tables[^1].Stride = stride;
        }

        public void Rows<T>(string table, NativeList<T> rows) where T : unmanaged =>
            Add(table, new ReadOnlySpan<T>(rows.GetUnsafeReadOnlyPtr(), rows.Length), false);

        // Sorted by their bytes once entities are snapshot indices: a table
        // read out of a hash map writes the same whatever order its entries
        // hash in, which a restore does not repeat.
        public void SortedRows<T>(string table, T[] rows) where T : unmanaged => Add<T>(table, rows, true);

        private void Add<T>(string table, ReadOnlySpan<T> rows, bool sorted) where T : unmanaged
        {
            string id = C3SnapshotRow<T>.Id;
            foreach (C3SnapshotTable other in tables)
            {
                if (other.Section == section && other.Name == table)
                    throw new InvalidOperationException($"The {section} section writes its {table} table twice.");
            }

            T[] copy = rows.ToArray();
            int[] entities = C3SnapshotTables.EntityOffsets(C3SnapshotTables.Layout(id));
            tables.Add(new C3SnapshotTable(section, table, id, copy.Length, () =>
            {
                fixed (T* data = copy)
                {
                    C3EntityState.RemapRows((byte*)data, copy.Length * sizeof(T), sizeof(T), entities, indices, null);
                }

                if (sorted) SortByBytes(copy);
                return MemoryMarshal.AsBytes(copy.AsSpan()).ToArray();
            }));
        }

        // By their first eight bytes as a big-endian key, which orders as
        // the bytes do, then rows of equal keys by all their bytes.
        private static void SortByBytes<T>(T[] rows) where T : unmanaged
        {
            ulong[] keys = new ulong[rows.Length];
            int prefix = Math.Min(sizeof(ulong), sizeof(T));
            Span<byte> key = stackalloc byte[sizeof(ulong)];
            for (int index = 0; index < rows.Length; index++)
            {
                fixed (T* row = &rows[index]) new ReadOnlySpan<byte>(row, prefix).CopyTo(key);
                keys[index] = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(key);
            }

            Array.Sort(keys, rows);
            if (sizeof(T) <= sizeof(ulong)) return;
            for (int start = 0, end; start < rows.Length; start = end)
            {
                for (end = start + 1; end < rows.Length && keys[end] == keys[start]; end++)
                {
                }

                if (end - start > 1) Array.Sort(rows, start, end - start, ByBytes<T>.Instance);
            }
        }

        private sealed class ByBytes<T> : IComparer<T> where T : unmanaged
        {
            public static readonly ByBytes<T> Instance = new();

            public int Compare(T left, T right) =>
                new ReadOnlySpan<byte>(&left, sizeof(T)).SequenceCompareTo(new ReadOnlySpan<byte>(&right, sizeof(T)));
        }
    }

    // Reads a section's tables: each field by name into this build's row,
    // a field the file lacks as zero and a table it lacks as no rows. A
    // snapshot comes from another machine: catalog numbers and strings are
    // checked before a row is returned.
    public sealed unsafe class C3SnapshotReader
    {
        private readonly string section;
        private readonly IReadOnlyList<C3SnapshotTable> tables;
        private readonly IReadOnlyList<string> strings;
        private readonly Entity[]? entities;
        private readonly C3MatchCatalog? catalog;

        internal C3SnapshotReader(string section, IReadOnlyList<C3SnapshotTable> tables, IReadOnlyList<string> strings,
            Entity[]? entities, C3MatchCatalog? catalog)
        {
            this.section = section;
            this.tables = tables;
            this.strings = strings;
            this.entities = entities;
            this.catalog = catalog;
        }

        public string Text(C3SnapshotText text) =>
            text.Value == 0 ? string.Empty
            : text.Value > 0 && text.Value <= strings.Count ? strings[text.Value - 1]
            : throw new InvalidDataException($"The {section} section names string {text.Value} of {strings.Count}.");

        // The table's only row, or the default without one.
        public T Row<T>(string table) where T : unmanaged
        {
            T[] rows = Rows<T>(table);
            return rows.Length switch
            {
                0 => default,
                1 => rows[0],
                _ => throw new InvalidDataException($"The {section} section's {table} table holds {rows.Length} rows.")
            };
        }

        public void Rows<T>(string table, NativeList<T> list) where T : unmanaged
        {
            T[] rows = Rows<T>(table);
            list.ResizeUninitialized(rows.Length);
            rows.AsSpan().CopyTo(new Span<T>(list.GetUnsafePtr(), rows.Length));
        }

        // A table this section holds, or null.
        private C3SnapshotTable? Find(string table)
        {
            C3SnapshotTable? found = null;
            foreach (C3SnapshotTable each in tables)
            {
                if (each.Section == section && each.Name == table) found = each;
            }

            return found;
        }

        // `expected`: the rows the rest of the file makes the table hold.
        public T[] Rows<T>(string table, long expected) where T : unmanaged
        {
            long count = Find(table)?.Count ?? 0;
            return count == expected
                ? Rows<T>(table)
                : throw new InvalidDataException($"The {section} section's {table} table holds {count} rows, not {expected}.");
        }

        public T[] Rows<T>(string table) where T : unmanaged
        {
            if (Find(table) is not { } found) return Array.Empty<T>();
            string id = C3SnapshotRow<T>.Id;
            if (found.Id != id)
                throw new InvalidDataException($"The {section} section's {table} table holds {found.Id}, not {id}.");
            if ((long)found.Count * sizeof(T) > C3SnapshotTables.MaximumBytes)
                throw new InvalidDataException($"The {section} section's {table} table takes too many bytes.");
            C3SnapshotLayout layout = C3SnapshotTables.Layout(id);
            T[] rows = new T[found.Count];
            Span<byte> data = MemoryMarshal.AsBytes(rows.AsSpan());
            C3SnapshotTables.Join(found, layout, sizeof(T), data);
            C3SnapshotTables.CheckNumbers(data, sizeof(T), layout, catalog, strings.Count,
                $"The {section} section's {table} table");
            if (entities != null)
            {
                fixed (byte* bytes = data)
                {
                    C3EntityState.RemapRows(bytes, data.Length, sizeof(T), C3SnapshotTables.EntityOffsets(layout), default,
                        entities);
                }
            }

            return rows;
        }
    }

    internal static class C3SnapshotTables
    {
        // A row type's layout in this build.
        public static C3SnapshotLayout Layout(string id) =>
            C3SnapshotFormat.Build.Current.TryGetValue(id, out C3SnapshotLayout layout)
                ? layout
                : throw new InvalidOperationException($"{id} has no snapshot layout; run C3/Snapshot/Regenerate Layouts.");

        // Every catalog number and string a row holds (its Definition,
        // Research, Country and Text fields) names an entry or none.
        public static void CheckNumbers(ReadOnlySpan<byte> data, int size, C3SnapshotLayout layout, C3MatchCatalog? catalog,
            int strings, string what)
        {
            foreach (C3SnapshotField field in layout.Fields)
            {
                uint limit = field.Kind switch
                {
                    C3SnapshotFieldKind.Text => (uint)strings,
                    C3SnapshotFieldKind.Definition when catalog != null => (uint)catalog.Definitions.Count,
                    C3SnapshotFieldKind.Research when catalog != null => (uint)catalog.ResearchCount,
                    C3SnapshotFieldKind.Country when catalog != null => (uint)catalog.CountryCount,
                    _ => uint.MaxValue
                };
                if (limit == uint.MaxValue) continue;
                for (long row = 0; row + size <= data.Length; row += size)
                {
                    for (int value = 0; value < field.Count; value++)
                    {
                        int at = checked((int)row + field.Offset + value * 4);
                        if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at, 4)) > limit)
                            throw new InvalidDataException($"{what} names an unknown {field.Kind}.");
                    }
                }
            }
        }

        public static int[] EntityOffsets(C3SnapshotLayout layout)
        {
            List<int> offsets = new();
            foreach (C3SnapshotField field in layout.Fields)
            {
                if (field.Kind == C3SnapshotFieldKind.Entity) offsets.Add(field.Offset);
            }

            return offsets.ToArray();
        }

        // A table's rows at `layout`, `size` bytes each, into `data`: a
        // captured table's as they are, a decoded one's joined by name.
        public static void Join(C3SnapshotTable table, C3SnapshotLayout layout, int size, Span<byte> data)
        {
            if (table.Rows != null)
            {
                if (table.Rows.Length != (long)table.Count * size)
                    throw new InvalidOperationException($"The {table.Name} table is not of {size}-byte rows.");
                table.Rows.CopyTo(data);
                return;
            }

            JoinFields(table.Values, table.File!.Fields, layout, size, data);
        }

        // A file's field columns into rows of this build's layout, field by
        // name: a field the file lacks takes its default, one it alone has is
        // skipped, and one of a narrower kind widens (C3SnapshotLayout.Widens).
        public static void JoinFields(byte[][] values, C3SnapshotField[] file, C3SnapshotLayout layout, int size,
            Span<byte> data)
        {
            foreach (C3SnapshotField now in layout.Fields)
            {
                int at = Array.FindIndex(file, field => field.Name == now.Name);
                if (at < 0)
                {
                    if (now.Default != 0)
                    {
                        for (int row = 0; row + size <= data.Length; row += size)
                        for (int value = 0; value < now.Count; value++)
                            WriteNumber(data.Slice(row + now.Offset + value * now.ValueSize), now.Kind, now.Default);
                    }

                    continue;
                }

                byte[] column = values[at];
                if (file[at].Kind != now.Kind)
                {
                    int count = column.Length / file[at].ValueSize;
                    byte[] widened = new byte[checked(count * now.ValueSize)];
                    for (int value = 0; value < count; value++)
                    {
                        WriteNumber(widened.AsSpan(value * now.ValueSize), now.Kind,
                            ReadNumber(column.AsSpan(value * file[at].ValueSize), file[at].Kind));
                    }

                    column = widened;
                }

                C3ColumnFilters.Join(column, size, now.Offset, now.Size, data);
            }
        }

        // Every value a widening carries fits a double exactly.
        private static double ReadNumber(ReadOnlySpan<byte> bytes, C3SnapshotFieldKind kind) => kind switch
        {
            // A double arm first: the arms' common type would be float.
            C3SnapshotFieldKind.F32 => (double)BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes)),
            C3SnapshotFieldKind.U8 => bytes[0],
            C3SnapshotFieldKind.I8 => (sbyte)bytes[0],
            C3SnapshotFieldKind.U16 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
            C3SnapshotFieldKind.I16 => BinaryPrimitives.ReadInt16LittleEndian(bytes),
            C3SnapshotFieldKind.U32 => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
            C3SnapshotFieldKind.I32 => BinaryPrimitives.ReadInt32LittleEndian(bytes),
            _ => throw new InvalidDataException($"A {kind} field does not widen.")
        };

        private static void WriteNumber(Span<byte> bytes, C3SnapshotFieldKind kind, double value)
        {
            switch (kind)
            {
                case C3SnapshotFieldKind.U8: bytes[0] = (byte)value; break;
                case C3SnapshotFieldKind.I8: bytes[0] = (byte)(sbyte)value; break;
                case C3SnapshotFieldKind.U16: BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value); break;
                case C3SnapshotFieldKind.I16: BinaryPrimitives.WriteInt16LittleEndian(bytes, (short)value); break;
                case C3SnapshotFieldKind.U32: BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)value); break;
                case C3SnapshotFieldKind.I32: BinaryPrimitives.WriteInt32LittleEndian(bytes, (int)value); break;
                case C3SnapshotFieldKind.U64: BinaryPrimitives.WriteUInt64LittleEndian(bytes, (ulong)value); break;
                case C3SnapshotFieldKind.I64: BinaryPrimitives.WriteInt64LittleEndian(bytes, (long)value); break;
                case C3SnapshotFieldKind.F32:
                    BinaryPrimitives.WriteInt32LittleEndian(bytes, BitConverter.SingleToInt32Bits((float)value));
                    break;
                case C3SnapshotFieldKind.F64:
                    BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(value));
                    break;
                default: throw new InvalidDataException($"A {kind} field takes no number.");
            }
        }

        // A field's values as this build numbers its enum.
        public static byte[] Remapped(byte[] values, C3SnapshotField field, IReadOnlyDictionary<string, C3EnumRemap> remaps) =>
            field.Enum != null && remaps.TryGetValue(field.Enum, out C3EnumRemap remap)
                ? remap.Apply(values, field.ValueSize, C3EnumRemap.Signed(field.Kind))
                : values;

        // A type's or table's fields as its manifest names them.
        public static (string Name, C3SnapshotFieldKind Kind, int Count)[] ReadFields(BinaryReader manifest, string what)
        {
            var fields = new (string, C3SnapshotFieldKind, int)[Bounded(manifest.ReadInt32(), 0, MaximumFields, what)];
            for (int at = 0; at < fields.Length; at++)
            {
                string name = ReadName(manifest);
                var kind = (C3SnapshotFieldKind)manifest.ReadByte();
                int count = manifest.ReadInt32();
                if (!Enum.IsDefined(typeof(C3SnapshotFieldKind), kind) || count is < 1 or > 1 << 16)
                    throw new InvalidDataException($"The file's {what} hold {name} badly.");
                fields[at] = (name, kind, count);
            }

            return fields;
        }

        // The file's layout of a type or row, as its manifest describes it:
        // its fields by name, each with this build's enum of that name's field.
        public static C3SnapshotLayout FileLayout(C3SnapshotLayout target,
            (string Name, C3SnapshotFieldKind Kind, int Count)[] fields) =>
            new(target.Buffer, target.Enableable, Array.ConvertAll(fields, field =>
                new C3SnapshotField(field.Name, 0, field.Kind, field.Count,
                    Array.Find(target.Fields, now => now.Name == field.Name).Enum)));

        public static int Bounded(long value, long minimum, long maximum, string what) =>
            value >= minimum && value <= maximum
                ? (int)value
                : throw new InvalidDataException($"The file declares {value} {what}, outside {minimum}..{maximum}.");

        public static void WriteName(BinaryWriter writer, string name)
        {
            CheckName(name);
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(name);
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }

        public static string ReadName(BinaryReader reader)
        {
            int length = reader.ReadUInt16();
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length || length > MaximumNameBytes) throw new InvalidDataException("A file name is torn.");
            string name = System.Text.Encoding.UTF8.GetString(bytes);
            CheckName(name);
            return name;
        }

        private static void CheckName(string name)
        {
            if (System.Text.Encoding.UTF8.GetByteCount(name) > MaximumNameBytes)
                throw new InvalidDataException($"The name {name} is too long.");
            foreach (char character in name)
            {
                if (!(char.IsLetterOrDigit(character) || character is '.' or '+' or '_' or '-'))
                    throw new InvalidDataException($"A name holds '{character}'.");
            }
        }

        // What a file's rows or columns may take in all.
        public const long MaximumBytes = 384L << 20;
        private const int MaximumFields = 4096;
        private const int MaximumNameBytes = 256;
    }
}
