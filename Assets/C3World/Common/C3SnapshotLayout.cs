// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace C3World
{
    // What one primitive field of a saved type is in a world snapshot,
    // written as its number: values are pinned, a new kind goes last.
    internal enum C3SnapshotFieldKind : byte
    {
        U8 = 0,
        I8 = 1,
        U16 = 2,
        I16 = 3,
        U32 = 4,
        I32 = 5,
        U64 = 6,
        I64 = 7,
        F32 = 8,
        F64 = 9,
        // Saved as the i32 snapshot index of the entity.
        Entity = 10,
        // Numbers of the match catalog (C3MatchCatalog), u32 plus one, 0 for
        // none: a C3NationUnitIndex, C3ResearchIndex or
        // C3NationIndex.
        Definition = 11,
        Research = 12,
        Country = 13,
        // A string of the snapshot's string table (C3SnapshotText).
        Text = 14,
    }

    internal readonly struct C3SnapshotField : IEquatable<C3SnapshotField>
    {
        public C3SnapshotField(string name, int offset, C3SnapshotFieldKind kind, int count, string? enumId = null,
            double defaultValue = 0)
        {
            Name = name;
            Offset = offset;
            Kind = kind;
            Count = count;
            Enum = enumId;
            Default = defaultValue;
        }

        // The field's path through nested structs, such as TargetPoint.x.
        public string Name { get; }
        public int Offset { get; }
        public C3SnapshotFieldKind Kind { get; }
        // Elements of a fixed buffer, 1 otherwise.
        public int Count { get; }
        // The enum its values are members of (C3EnumTable), or null.
        public string? Enum { get; }
        // What a file that lacks the field reads it as (C3StoredDefault); this
        // build's alone, never stored.
        public double Default { get; }

        // One value's bytes in the file; an Entity's index is the first half
        // of the Entity in memory.
        public int ValueSize => Kind switch
        {
            C3SnapshotFieldKind.U8 or C3SnapshotFieldKind.I8 => 1,
            C3SnapshotFieldKind.U16 or C3SnapshotFieldKind.I16 => 2,
            C3SnapshotFieldKind.U64 or C3SnapshotFieldKind.I64 or C3SnapshotFieldKind.F64 => 8,
            _ => 4
        };

        // The field's bytes in a row, in the file.
        public int Size => ValueSize * Count;

        public bool Equals(C3SnapshotField other) =>
            Name == other.Name && Offset == other.Offset && Kind == other.Kind && Count == other.Count &&
            Enum == other.Enum;

        public override bool Equals(object? obj) => obj is C3SnapshotField other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Name, Offset, Kind, Count);

        public override string ToString() =>
            Count == 1 ? $"{Name} {Kind}@{Offset}" : $"{Name} {Kind}[{Count}]@{Offset}";
    }

    // A stored enum's members by stored name (C3StoredName) and number, as one
    // build numbers them: files keep the tables their layouts use, and a
    // reader remaps a file's numbers to its own by member name.
    internal sealed class C3EnumTable : IEquatable<C3EnumTable>
    {
        private const int MaximumEnums = 1024;
        private const int MaximumMembers = 1 << 16;

        public C3EnumTable((string Name, long Value)[] members, (string Removed, string Member)[]? replaced = null,
            bool flags = false)
        {
            Members = members;
            Replaced = replaced ?? Array.Empty<(string, string)>();
            Flags = flags;
        }

        public (string Name, long Value)[] Members { get; }
        // A [Flags] set: its single-bit members remap bit by bit.
        public bool Flags { get; }
        // Removed members and the member their stored values now read as.
        public (string Removed, string Member)[] Replaced { get; }

        // Files hold members alone.
        public bool Equals(C3EnumTable? other) =>
            other != null && Flags == other.Flags && Members.AsSpan().SequenceEqual(other.Members);
        public override bool Equals(object? obj) => Equals(obj as C3EnumTable);
        public override int GetHashCode() => Members.Length;

        // Each enum a file holds that this build numbers otherwise, and how its
        // numbers read here.
        public static Dictionary<string, C3EnumRemap> Remaps(IReadOnlyDictionary<string, C3EnumTable> file,
            IReadOnlyDictionary<string, C3EnumTable> current)
        {
            Dictionary<string, C3EnumRemap> remaps = new(StringComparer.Ordinal);
            foreach ((string id, C3EnumTable stored) in file)
            {
                if (!current.TryGetValue(id, out C3EnumTable now) || now.Equals(stored)) continue;
                Dictionary<long, long> values = new();
                Dictionary<long, string> gone = new();
                foreach ((string name, long value) in stored.Members)
                {
                    // A set's composite and empty members are its bits'.
                    if (now.Flags && (value <= 0 || (value & (value - 1)) != 0)) continue;
                    string target = name;
                    foreach ((string removed, string member) in now.Replaced)
                        if (removed == name) target = member;
                    bool found = false;
                    foreach ((string member, long number) in now.Members)
                    {
                        if (member != target) continue;
                        values[value] = number;
                        found = true;
                    }

                    if (!found) gone[value] = name;
                }

                remaps.Add(id, new C3EnumRemap(id, values, gone, now.Flags));
            }

            return remaps;
        }

        public static void Write(BinaryWriter writer, IEnumerable<KeyValuePair<string, C3EnumTable>> tables)
        {
            List<KeyValuePair<string, C3EnumTable>> list = new(tables);
            writer.Write(list.Count);
            foreach ((string id, C3EnumTable table) in list)
            {
                writer.Write(id);
                writer.Write(table.Flags);
                writer.Write(table.Members.Length);
                foreach ((string name, long value) in table.Members)
                {
                    writer.Write(name);
                    writer.Write(value);
                }
            }
        }

        public static Dictionary<string, C3EnumTable> Read(BinaryReader reader)
        {
            int count = reader.ReadInt32();
            if (count is < 0 or > MaximumEnums) throw new InvalidDataException($"The file holds {count} enum tables.");
            Dictionary<string, C3EnumTable> tables = new(StringComparer.Ordinal);
            for (int index = 0; index < count; index++)
            {
                string id = reader.ReadString();
                bool flags = reader.ReadBoolean();
                int members = reader.ReadInt32();
                if (members is < 0 or > MaximumMembers) throw new InvalidDataException($"The file's {id} has {members} members.");
                var values = new (string, long)[members];
                for (int at = 0; at < members; at++) values[at] = (reader.ReadString(), reader.ReadInt64());
                if (!tables.TryAdd(id, new C3EnumTable(values, null, flags)))
                    throw new InvalidDataException($"The file holds the {id} enum twice.");
            }

            return tables;
        }
    }

    // A file's numbers of one enum as this build's. A number of no member
    // stays as it is; one of a member this build no longer has is refused. A
    // [Flags] set remaps each of its bits so.
    internal sealed class C3EnumRemap
    {
        private readonly string id;
        private readonly Dictionary<long, long> values;
        private readonly Dictionary<long, string> gone;
        private readonly bool flags;

        public C3EnumRemap(string id, Dictionary<long, long> values, Dictionary<long, string> gone, bool flags = false)
        {
            this.id = id;
            this.values = values;
            this.gone = gone;
            this.flags = flags;
        }

        public long Value(long stored)
        {
            if (!flags) return One(stored);
            long result = 0;
            for (int bit = 0; bit < 64; bit++)
            {
                long mask = 1L << bit;
                if ((stored & mask) != 0) result |= One(mask);
            }

            return result;
        }

        private long One(long stored) =>
            values.TryGetValue(stored, out long value) ? value
            : gone.TryGetValue(stored, out string name)
                ? throw new InvalidDataException($"The file stores {id}.{name}, which this build no longer has.")
                : stored;

        // A column of little-endian values of `size` bytes, a copy remapped.
        public byte[] Apply(byte[] column, int size, bool signed)
        {
            byte[] copy = (byte[])column.Clone();
            for (int at = 0; at + size <= copy.Length; at += size)
            {
                ulong raw = 0;
                for (int b = 0; b < size; b++) raw |= (ulong)copy[at + b] << (8 * b);
                int shift = 64 - 8 * size;
                long stored = signed ? (long)(raw << shift) >> shift : (long)raw;
                ulong value = (ulong)Value(stored);
                for (int b = 0; b < size; b++) copy[at + b] = (byte)(value >> (8 * b));
            }

            return copy;
        }

        public static bool Signed(C3SnapshotFieldKind kind) =>
            kind is C3SnapshotFieldKind.I8 or C3SnapshotFieldKind.I16 or C3SnapshotFieldKind.I32 or C3SnapshotFieldKind.I64;
    }

    // A saved type's fields in a snapshot file version, generated into
    // C3SnapshotLayouts by C3SnapshotLayoutGenerator. Buffer and enableable
    // are part of it: either changes the file as a field does.
    internal sealed class C3SnapshotLayout : IEquatable<C3SnapshotLayout>
    {
        public C3SnapshotLayout(bool buffer, bool enableable, C3SnapshotField[] fields)
        {
            Buffer = buffer;
            Enableable = enableable;
            Fields = fields;
        }

        public bool Buffer { get; }
        public bool Enableable { get; }
        public C3SnapshotField[] Fields { get; }

        public bool Equals(C3SnapshotLayout? other) =>
            other != null && Buffer == other.Buffer && Enableable == other.Enableable &&
            Fields.AsSpan().SequenceEqual(other.Fields);

        public override bool Equals(object? obj) => Equals(obj as C3SnapshotLayout);

        public override int GetHashCode() => HashCode.Combine(Buffer, Enableable, Fields.Length);

        // Whether rows of this layout read into `current` field by name need
        // more than defaults for added fields and lossless widening: a field
        // of the same name changed its count or its kind otherwise, or the
        // type its category.
        public bool NeedsConversionTo(C3SnapshotLayout current)
        {
            if (Buffer != current.Buffer || Enableable != current.Enableable) return true;
            foreach (C3SnapshotField field in Fields)
            {
                foreach (C3SnapshotField now in current.Fields)
                {
                    if (now.Name == field.Name && (now.Count != field.Count || !Widens(field.Kind, now.Kind))) return true;
                }
            }

            return false;
        }

        // Whether every value of one kind is a value of the other: an integer
        // into a wider one of its sign or a wider signed one, into a float
        // that holds it exactly, or a float into a double.
        public static bool Widens(C3SnapshotFieldKind from, C3SnapshotFieldKind to)
        {
            if (from == to) return true;
            int bits = Bits(from);
            return to switch
            {
                C3SnapshotFieldKind.F64 => from == C3SnapshotFieldKind.F32 || bits is > 0 and <= 32,
                C3SnapshotFieldKind.F32 => bits is > 0 and <= 16,
                _ when bits == 0 || Bits(to) == 0 => false,
                _ => Signed(to) ? Bits(to) > bits : !Signed(from) && Bits(to) > bits
            };
        }

        // An integer kind's bits, 0 for any other.
        private static int Bits(C3SnapshotFieldKind kind) => kind switch
        {
            C3SnapshotFieldKind.U8 or C3SnapshotFieldKind.I8 => 8,
            C3SnapshotFieldKind.U16 or C3SnapshotFieldKind.I16 => 16,
            C3SnapshotFieldKind.U32 or C3SnapshotFieldKind.I32 => 32,
            C3SnapshotFieldKind.U64 or C3SnapshotFieldKind.I64 => 64,
            _ => 0
        };

        private static bool Signed(C3SnapshotFieldKind kind) => C3EnumRemap.Signed(kind);

        public override string ToString()
        {
            StringBuilder text = new(Buffer ? "buffer" : "component");
            if (Enableable) text.Append(", enableable");
            foreach (C3SnapshotField field in Fields) text.Append("; ").Append(field);
            return text.ToString();
        }
    }

    // The world snapshot version a build writes, the oldest it reads, and
    // its layouts. Encode and decode take one, so a test can stand in an
    // older build's.
    internal sealed class C3SnapshotFormat
    {
        // The format version each checkpoint's manifest records, the only
        // snapshot version, and the oldest this build reads.
        public const int BuildVersion = 8;
        public const int OldestVersion = 8;

        public static readonly C3SnapshotFormat Build = new(BuildVersion, OldestVersion, C3SnapshotLayouts.Current);

        public C3SnapshotFormat(int version, int minimum, IReadOnlyDictionary<string, C3SnapshotLayout> current)
        {
            Version = version;
            Minimum = minimum;
            Current = current;
        }

        public int Version { get; }
        public int Minimum { get; }
        public IReadOnlyDictionary<string, C3SnapshotLayout> Current { get; }

        public bool Readable(int version) => version >= Minimum && version <= Version;
    }
}
