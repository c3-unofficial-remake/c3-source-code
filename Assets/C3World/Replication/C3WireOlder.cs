// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Mathematics;

namespace C3World
{
    // One field's value as an older layout held it: integers, bools and
    // masks in Bits (signed ones sign-extended), floats in Floats, int
    // vectors and quantized positions in Ints, a list's rows in Rows.
    internal struct C3WireValue
    {
        public ulong Bits;
        public float4 Floats;
        public int4 Ints;
        // Held as an object: Mono fails to lay out a struct with a field of
        // its own array type.
        private object? rows;

        public C3WireValue[][]? Rows
        {
            readonly get => (C3WireValue[][]?)rows;
            set => rows = value;
        }
    }

    // A record read in an older layout, by field name: what a legacy
    // conversion reads (C3WireTypes.Legacy).
    internal sealed class C3WireRecord
    {
        private readonly C3WireLayout layout;
        private readonly C3WireValue[] values;

        public C3WireRecord(C3WireLayout layout, C3WireValue[] values)
        {
            this.layout = layout;
            this.values = values;
        }

        public C3WireValue this[string name] =>
            Index(name) is var index and >= 0 ? values[index] : default;

        private int Index(string name)
        {
            for (int index = 0; index < layout.Fields.Length; index++)
                if (layout.Fields[index].Name == name) return index;
            return -1;
        }
    }

    // Fixes up a value an older record's matching fields were read into.
    internal delegate void C3WireConvert<T>(C3WireRecord older, ref T value);

    // A wire type's layout under an id an older build recorded, read into
    // the type that replaced it.
    internal sealed class C3WireLegacy
    {
        public C3WireLegacy(string id, Type target, Delegate convert)
        {
            Id = id;
            Target = target;
            Convert = convert;
        }

        public string Id { get; }
        public Type Target { get; }
        public Delegate Convert { get; }
    }

    // What one older record decodes to, in the current layout's fields.
    internal readonly struct C3WireRead
    {
        public C3WireRead(C3WireValue[] values, ulong argument, C3WireRecord? older, Delegate? convert)
        {
            Values = values;
            Argument = argument;
            Older = older;
            Convert = convert;
        }

        public C3WireValue[] Values { get; }
        // The codec's mask argument as recorded.
        public ulong Argument { get; }
        public C3WireRecord? Older { get; }
        public Delegate? Convert { get; }

        public void Finish<T>(ref T value)
        {
            if (Convert != null) ((C3WireConvert<T>)Convert)(Older!, ref value);
        }
    }

    // A replay's recorded layouts against this build's: the types whose
    // layout changed, read field by field and matched by name. A field this
    // build added reads as its default; one it dropped is skipped; a widened
    // integer reads whole; a type whose id went reads through its legacy
    // conversion.
    internal sealed class C3WireOlderLayouts : C3WireOlder
    {
        private readonly Dictionary<string, Reading> readings = new(StringComparer.Ordinal);
        private Dictionary<string, C3EnumRemap> remaps = new(StringComparer.Ordinal);

        private C3WireOlderLayouts()
        {
        }

        // Null when every recorded layout and enum is this build's.
        // legacies: a test's, for C3WireTypes.Legacies.
        public static C3WireOlderLayouts? For(C3WireLayoutTable.Recorded recorded,
            IReadOnlyList<C3WireLegacy>? legacies = null) =>
            For(recorded.Layouts, C3WireLayouts.Current, legacies ?? C3WireTypes.Legacies,
                C3EnumTable.Remaps(recorded.Enums, C3WireLayouts.Enums));

        public static C3WireOlderLayouts? For(IReadOnlyDictionary<string, C3WireLayout> recorded) =>
            For(recorded, C3WireLayouts.Current, C3WireTypes.Legacies);

        public static C3WireOlderLayouts? For(IReadOnlyDictionary<string, C3WireLayout> recorded,
            IReadOnlyDictionary<string, C3WireLayout> current, IReadOnlyList<C3WireLegacy> legacies,
            Dictionary<string, C3EnumRemap>? remaps = null)
        {
            C3WireOlderLayouts older = new();
            older.remaps = remaps ?? older.remaps;
            foreach ((string id, C3WireLayout layout) in current)
            {
                if (recorded.TryGetValue(id, out C3WireLayout was))
                {
                    if (was.Equals(layout) && !older.Remaps(layout)) continue;
                    if (was.NeedsConversionTo(layout))
                        throw new InvalidDataException($"The replay's {id} changed incompatibly and has no legacy type.");
                    older.readings[id] = new Reading(was, Map(was, layout, false), null, layout);
                    continue;
                }

                Type? target = C3WireTypes.TypeOf(id);
                C3WireLegacy? legacy = null;
                foreach (C3WireLegacy candidate in legacies)
                    if (candidate.Target == target && recorded.ContainsKey(candidate.Id)) legacy = candidate;
                older.readings[id] = legacy == null
                    ? new Reading(null, Array.Empty<Mapping>(), null, layout)
                    : new Reading(recorded[legacy.Id], Map(recorded[legacy.Id], layout, true), legacy.Convert, layout);
            }

            return older.readings.Count == 0 ? null : older;
        }

        public bool Reads(string id) => readings.ContainsKey(id);

        // previous: the record before, as this build's fields (ToWire), for
        // fields recorded as deltas from it.
        public C3WireRead Read(ref C3WireReader reader, string id, ulong frame, C3WireValue[]? previous)
        {
            Reading reading = readings[id];
            if (reading.Layout == null)
                throw new C3WireFormatException($"The replay recorded no layout of {id}.");
            C3WireValue[] values = new C3WireValue[reading.Layout.Fields.Length];
            ulong argument = 0;
            ReadFields(ref reader, reading.Layout, reading.Current, values, frame, previous, reading.Map, null,
                ref argument);
            C3WireValue[] current = Mapped(values, reading.Map, reading.Current);
            Remap(current, reading.Current);
            // A record with every recorded group stays whole: the groups this
            // build added read as zero, like its added fields.
            ulong recordedGroups = Groups(reading.Layout);
            if (recordedGroups != 0 && argument == recordedGroups) argument = Groups(reading.Current);
            return new C3WireRead(current, argument, reading.Convert != null ? new C3WireRecord(reading.Layout, values) : null,
                reading.Convert);
        }

        // The argument bits a layout's fields are conditioned on.
        private static ulong Groups(C3WireLayout layout)
        {
            ulong groups = 0;
            foreach (C3WireField field in layout.Fields)
            foreach (C3WireCondition condition in field.When)
                if (condition.Field >= 0 && layout.Fields[condition.Field].Role == C3WireRole.Argument)
                    groups |= condition.Value;
            return groups;
        }

        // A record of this layout as its fields' values, masks included;
        // previous is the record before, in the same layout.
        internal static C3WireValue[] ReadRecord(ref C3WireReader reader, C3WireLayout layout, ulong frame,
            C3WireValue[]? previous)
        {
            C3WireValue[] values = new C3WireValue[layout.Fields.Length];
            ulong argument = 0;
            ReadFields(ref reader, layout, layout, values, frame, previous, Identity(layout), null, ref argument);
            return values;
        }

        // Whether a field of the layout holds an enum the file numbers otherwise.
        private bool Remaps(C3WireLayout layout) =>
            Array.Exists(layout.Fields, field =>
                field.Enum != null && remaps.ContainsKey(field.Enum) || field.Rows != null && Remaps(field.Rows));

        private void Remap(C3WireValue[] values, C3WireLayout layout)
        {
            for (int index = 0; index < values.Length; index++)
            {
                C3WireField field = layout.Fields[index];
                if (field.Enum != null && remaps.TryGetValue(field.Enum, out C3EnumRemap remap))
                    values[index].Bits = (ulong)remap.Value((long)values[index].Bits);

                if (field.Rows != null && values[index].Rows is { } rows)
                    foreach (C3WireValue[] row in rows) Remap(row, field.Rows);
            }
        }

        private static Mapping[] Identity(C3WireLayout layout)
        {
            Mapping[] map = new Mapping[layout.Fields.Length];
            for (int index = 0; index < map.Length; index++)
                map[index] = new Mapping(index, layout.Fields[index].Rows is { } rows ? Identity(rows) : null);
            return map;
        }

        // A field the older record lacks takes its default.
        private static C3WireValue[] Mapped(C3WireValue[] values, Mapping[] map, C3WireLayout layout)
        {
            C3WireValue[] current = new C3WireValue[map.Length];
            for (int index = 0; index < map.Length; index++)
            {
                Mapping field = map[index];
                C3WireField now = layout.Fields[index];
                if (field.Older < 0)
                {
                    if (now.Kind == C3WireValueKind.F32) current[index].Floats.x = (float)now.Default;
                    else current[index].Bits = (ulong)(long)now.Default;
                    continue;
                }

                current[index] = values[field.Older];
                if (current[index].Rows is not { } rows || field.Rows == null) continue;
                C3WireValue[][] mapped = new C3WireValue[rows.Length][];
                for (int row = 0; row < rows.Length; row++) mapped[row] = Mapped(rows[row], field.Rows, now.Rows!);
                current[index].Rows = mapped;
            }

            return current;
        }

        // previousRow: the row before, in the older layout, for row deltas.
        // current: this build's layout of the type, whose lists bound the
        // recorded ones: a recorded table may come from anyone.
        private static void ReadFields(ref C3WireReader reader, C3WireLayout layout, C3WireLayout? current,
            C3WireValue[] values, ulong frame,
            C3WireValue[]? previous, Mapping[] map, C3WireValue[]? previousRow, ref ulong argument)
        {
            for (int index = 0; index < layout.Fields.Length; index++)
            {
                C3WireField field = layout.Fields[index];
                bool present = true;
                foreach (C3WireCondition condition in field.When)
                    present &= condition.Holds(values[condition.Field].Bits);
                if (field.Encoding == C3WireEncoding.Packed)
                {
                    // Its group's last condition names its mask and bits.
                    C3WireCondition packing = field.When[^1];
                    ulong bits = values[packing.Field].Bits & packing.Value;
                    int shift = 0;
                    while (shift < 63 && (packing.Value >> shift & 1) == 0) shift++;
                    values[index].Bits = field.Kind == C3WireValueKind.Bool ? bits != 0 ? 1UL : 0UL : bits >> shift;
                    continue;
                }

                if (!present)
                {
                    if (field.DeltaBase == C3WireField.FrameBase) values[index].Bits = frame;
                    continue;
                }

                switch (field.Role)
                {
                    case C3WireRole.Mask:
                        values[index].Bits = reader.ReadByte();
                        continue;
                    case C3WireRole.Argument:
                        values[index].Bits = argument = reader.ReadVarUInt64();
                        continue;
                    case C3WireRole.Rows:
                        uint count = reader.ReadVarUInt32();
                        // A row takes a byte at least (C3WireLayoutTable.Read).
                        if (count > Math.Min(field.MaximumRows, MaximumRows(current, field.Name)) ||
                            count > reader.RemainingBytes)
                            throw new C3WireFormatException($"The recorded {field.Name} is too long.");
                        C3WireValue[][] rows = new C3WireValue[count][];
                        C3WireValue[]? last = null;
                        ulong none = 0;
                        for (int row = 0; row < rows.Length; row++)
                        {
                            rows[row] = new C3WireValue[field.Rows!.Fields.Length];
                            ReadFields(ref reader, field.Rows, null, rows[row], frame, null, Array.Empty<Mapping>(), last,
                                ref none);
                            last = rows[row];
                        }

                        values[index].Rows = rows;
                        continue;
                }

                values[index] = ReadValue(ref reader, field, values, previous, map, previousRow, index);
            }
        }

        // The longest list this build reads under a name: its own field's
        // bound, or the longest of any for a list it no longer has.
        private static int MaximumRows(C3WireLayout? current, string name)
        {
            if (current != null)
            {
                foreach (C3WireField field in current.Fields)
                    if (field.Role == C3WireRole.Rows && field.Name == name) return field.MaximumRows;
            }

            return LongestRows;
        }

        private static readonly int LongestRows = Longest();

        private static int Longest()
        {
            int longest = 0;
            foreach (C3WireLayout layout in C3WireLayouts.Current.Values)
                foreach (C3WireField field in layout.Fields)
                    longest = Math.Max(longest, field.MaximumRows);
            return longest;
        }

        private static C3WireValue ReadValue(ref C3WireReader reader, C3WireField field, C3WireValue[] values,
            C3WireValue[]? previous, Mapping[] map, C3WireValue[]? previousRow, int index)
        {
            C3WireValue value = default;
            bool exact = field.Exact.Field >= 0 && field.Exact.Holds(values[field.Exact.Field].Bits);
            if (field.Quantization != C3WireQuantization.None && !exact)
            {
                switch (field.Quantization)
                {
                    case C3WireQuantization.Angle:
                        value.Floats.xy = C3MovementQuantization.Direction(reader.ReadFixedUInt16());
                        return value;
                    case C3WireQuantization.Yaw:
                        value.Floats = C3MovementQuantization.Rotation(reader.ReadFixedUInt16()).value;
                        return value;
                }

                for (int component = 0; component < field.Count; component++)
                {
                    if (field.Quantization == C3WireQuantization.Planar && component == 1) continue;
                    int quantized = reader.ReadVarInt32();
                    if (field.DeltaBase == C3WireField.PreviousBase && previousRow != null)
                        quantized += previousRow[index].Ints[component];
                    value.Ints[component] = quantized;
                    value.Floats[component] = C3MovementQuantization.Dequantize(quantized);
                }

                return value;
            }

            if (field.Encoding == C3WireEncoding.Var && field.DeltaBase is >= 0 or C3WireField.PreviousBase)
            {
                ulong delta = reader.ReadVarUInt64();
                ulong origin = field.DeltaBase >= 0 ? values[field.DeltaBase].Bits :
                    previousRow != null ? previousRow[index].Bits :
                    previous != null && Current(map, index) is var current and >= 0 ? previous[current].Bits : 0;
                value.Bits = field.ZeroIsNone ? delta == 0 ? 0 : origin + delta - 1 : origin + delta;
                return value;
            }

            switch (field.Encoding)
            {
                case C3WireEncoding.Byte:
                    value.Bits = field.Kind == C3WireValueKind.I8 ? (ulong)(sbyte)reader.ReadByte() : reader.ReadByte();
                    return value;
                case C3WireEncoding.Var:
                    value.Bits = reader.ReadVarUInt64();
                    return value;
                case C3WireEncoding.ZigZag:
                    value.Bits = field.Kind == C3WireValueKind.I64
                        ? (ulong)reader.ReadVarInt64()
                        : (ulong)reader.ReadVarInt32();
                    return value;
            }

            for (int component = 0; component < field.Count; component++)
            {
                switch (field.Kind)
                {
                    case C3WireValueKind.F32:
                        value.Floats[component] = reader.ReadFloat();
                        break;
                    case C3WireValueKind.I32:
                        value.Ints[component] = reader.ReadInt32();
                        value.Bits = (ulong)value.Ints.x;
                        break;
                    case C3WireValueKind.U16:
                    case C3WireValueKind.I16:
                        value.Bits = reader.ReadFixedUInt16();
                        if (field.Kind == C3WireValueKind.I16) value.Bits = (ulong)(short)value.Bits;
                        break;
                    default:
                        value.Bits = reader.ReadFixedUInt32();
                        break;
                }
            }

            return value;
        }

        private static int Current(Mapping[] map, int older)
        {
            for (int index = 0; index < map.Length; index++)
                if (map[index].Older == older) return index;
            return -1;
        }

        // For each of this build's fields, the older field of its name.
        // Lenient (a legacy's) skips a field whose kind changed; otherwise the
        // caller made sure none did.
        private static Mapping[] Map(C3WireLayout older, C3WireLayout current, bool lenient)
        {
            Mapping[] map = new Mapping[current.Fields.Length];
            for (int index = 0; index < map.Length; index++)
            {
                C3WireField field = current.Fields[index];
                map[index] = new Mapping(-1, null);
                if (field.Role is C3WireRole.Mask or C3WireRole.Argument) continue;
                for (int candidate = 0; candidate < older.Fields.Length; candidate++)
                {
                    C3WireField was = older.Fields[candidate];
                    if (was.Name != field.Name || was.Role is C3WireRole.Mask or C3WireRole.Argument) continue;
                    if (!C3WireLayout.SameKind(was, field))
                    {
                        if (lenient) break;
                        throw new InvalidDataException($"The recorded {field.Name} changed its kind.");
                    }

                    map[index] = new Mapping(candidate, field.Rows != null ? Map(was.Rows!, field.Rows, lenient) : null);
                    break;
                }
            }

            return map;
        }

        private readonly struct Mapping
        {
            public Mapping(int older, Mapping[]? rows)
            {
                Older = older;
                Rows = rows;
            }

            public int Older { get; }
            public Mapping[]? Rows { get; }
        }

        private sealed class Reading
        {
            public Reading(C3WireLayout? layout, Mapping[] map, Delegate? convert, C3WireLayout current)
            {
                Layout = layout;
                Map = map;
                Convert = convert;
                Current = current;
            }

            public C3WireLayout? Layout { get; }
            public C3WireLayout Current { get; }
            public Mapping[] Map { get; }
            public Delegate? Convert { get; }
        }
    }

    // A layout table as a replay stores it once, beside its feed: the
    // feed's version (C3ReplayFeed.SectionVersion), then the layouts.
    internal static class C3WireLayoutTable
    {
        public static byte[] Write(IReadOnlyDictionary<string, C3WireLayout> layouts) =>
            Write(C3WireLayouts.Version, layouts);

        // A table as read: its layouts and enums.
        public sealed class Recorded
        {
            public Recorded(Dictionary<string, C3WireLayout> layouts, Dictionary<string, C3EnumTable> enums)
            {
                Layouts = layouts;
                Enums = enums;
            }

            public Dictionary<string, C3WireLayout> Layouts { get; }
            public Dictionary<string, C3EnumTable> Enums { get; }
        }

        public static byte[] Write(int version, IReadOnlyDictionary<string, C3WireLayout> layouts)
        {
            using MemoryStream stream = new();
            using (BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(version);
                writer.Write(layouts.Count);
                foreach ((string id, C3WireLayout layout) in layouts)
                {
                    writer.Write(id);
                    Write(writer, layout);
                }

                C3EnumTable.Write(writer, C3WireLayouts.Enums);
            }

            return stream.ToArray();
        }

        // The feed version a table was written with.
        public static int Version(ReadOnlySpan<byte> bytes) =>
            bytes.Length >= 4 && System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes) is var version and >= 0
                ? version
                : throw new InvalidDataException("The replay's layout table has no version.");

        public static Recorded Read(byte[] bytes)
        {
            try
            {
                using BinaryReader reader = new(new MemoryStream(bytes, writable: false), Encoding.UTF8);
                Version(bytes);
                reader.ReadInt32();
                int count = reader.ReadInt32();
                if (count < 0 || count > 4096) throw new InvalidDataException("The replay's layout table is invalid.");
                Dictionary<string, C3WireLayout> layouts = new(StringComparer.Ordinal);
                for (int index = 0; index < count; index++) layouts[reader.ReadString()] = Read(reader, 0);
                Dictionary<string, C3EnumTable> enums = C3EnumTable.Read(reader);
                if (reader.BaseStream.Position != bytes.Length)
                    throw new InvalidDataException("The replay's layout table has trailing bytes.");
                return new Recorded(layouts, enums);
            }
            catch (EndOfStreamException exception)
            {
                throw new InvalidDataException("The replay's layout table is truncated.", exception);
            }
        }

        private static void Write(BinaryWriter writer, C3WireLayout layout)
        {
            writer.Write(layout.Fields.Length);
            foreach (C3WireField field in layout.Fields)
            {
                writer.Write(field.Name);
                writer.Write((byte)field.Role);
                writer.Write((byte)field.Kind);
                writer.Write((byte)field.Count);
                writer.Write((byte)field.Encoding);
                writer.Write((byte)field.Quantization);
                Write(writer, field.Exact);
                writer.Write(field.When.Length);
                foreach (C3WireCondition condition in field.When) Write(writer, condition);
                writer.Write(field.DeltaBase);
                writer.Write(field.ZeroIsNone);
                writer.Write(field.MaximumRows);
                writer.Write(field.Rows != null);
                if (field.Rows != null) Write(writer, field.Rows);
                writer.Write(field.Enum ?? string.Empty);
            }
        }

        private static void Write(BinaryWriter writer, C3WireCondition condition)
        {
            writer.Write(condition.Field);
            writer.Write((byte)condition.When);
            writer.Write(condition.Value);
        }

        private static C3WireLayout Read(BinaryReader reader, int depth)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > 4096 || depth > 4) throw new InvalidDataException("The replay's layout table is invalid.");
            C3WireField[] fields = new C3WireField[count];
            for (int index = 0; index < count; index++)
            {
                string name = reader.ReadString();
                var role = (C3WireRole)reader.ReadByte();
                var kind = (C3WireValueKind)reader.ReadByte();
                int components = reader.ReadByte();
                var encoding = (C3WireEncoding)reader.ReadByte();
                var quantization = (C3WireQuantization)reader.ReadByte();
                C3WireCondition exact = ReadCondition(reader, index);
                int conditions = reader.ReadInt32();
                if (conditions < 0 || conditions > 16) throw new InvalidDataException("The replay's layout table is invalid.");
                C3WireCondition[] when = new C3WireCondition[conditions];
                for (int condition = 0; condition < conditions; condition++) when[condition] = ReadCondition(reader, index);
                int deltaBase = reader.ReadInt32();
                bool zeroIsNone = reader.ReadBoolean();
                int maximumRows = reader.ReadInt32();
                C3WireLayout? rows = reader.ReadBoolean() ? Read(reader, depth + 1) : null;
                string enumId = reader.ReadString();
                if (rows != null && (depth > 0 || !Array.Exists(rows.Fields, row =>
                        row.Role == C3WireRole.Value && row.Encoding != C3WireEncoding.Packed && row.When.Length == 0)))
                    throw new InvalidDataException("The replay's layout table is invalid.");
                if (!Enum.IsDefined(typeof(C3WireRole), role) || !Enum.IsDefined(typeof(C3WireValueKind), kind) ||
                    !Enum.IsDefined(typeof(C3WireEncoding), encoding) ||
                    !Enum.IsDefined(typeof(C3WireQuantization), quantization) || components is < 1 or > 4 ||
                    deltaBase >= index || deltaBase < C3WireField.PreviousBase || maximumRows < 0 ||
                    role == C3WireRole.Rows != (rows != null) ||
                    encoding == C3WireEncoding.Packed && (when.Length == 0 || when[^1].When != C3WireWhen.AnyBit))
                    throw new InvalidDataException("The replay's layout table is invalid.");
                fields[index] = new C3WireField(name, role, kind, components, encoding, quantization, exact, when,
                    deltaBase, zeroIsNone, maximumRows, rows, enumId.Length == 0 ? null : enumId);
            }

            return new C3WireLayout(fields);
        }

        // A condition refers to an earlier field.
        private static C3WireCondition ReadCondition(BinaryReader reader, int index)
        {
            int field = reader.ReadInt32();
            var when = (C3WireWhen)reader.ReadByte();
            ulong value = reader.ReadUInt64();
            if (field < -1 || field >= index || !Enum.IsDefined(typeof(C3WireWhen), when))
                throw new InvalidDataException("The replay's layout table is invalid.");
            return new C3WireCondition(field, when, value);
        }
    }
}
