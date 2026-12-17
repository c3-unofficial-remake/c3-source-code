// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Text;

namespace C3World
{
    // The types whose codecs C3WireCodecGenerator writes, by storage id: the
    // name a recorded layout table holds them under. An id keeps its type
    // while fields are only added or removed.
    internal static class C3WireTypes
    {
        public static readonly IReadOnlyList<(string Id, Type Type)> Registered = new (string, Type)[]
        {
            ("replicated-combat-state", typeof(C3ReplicatedCombatState)),
            ("replicated-ownership-state", typeof(C3ReplicatedOwnershipState)),
            ("replicated-unit-activity-step", typeof(C3ReplicatedUnitActivityStep)),
            ("replicated-unit-cargo-step", typeof(C3ReplicatedUnitCargoStep)),
            ("replicated-projectile-state", typeof(C3ReplicatedProjectileState)),
            ("replicated-event", typeof(C3ReplicatedEvent)),
            ("replicated-entity-baseline", typeof(C3ReplicatedEntityBaseline)),
            ("replicated-construction-state", typeof(C3ReplicatedConstructionState)),
            ("replicated-surface-resource-state", typeof(C3ReplicatedSurfaceResourceState)),
            ("replicated-field-growth-state", typeof(C3ReplicatedFieldGrowthState)),
            ("replicated-navigation-obstacle-state", typeof(C3ReplicatedNavigationObstacleState)),
            ("movement-key", typeof(C3MovementKey)),
            ("replicated-locomotion", typeof(C3ReplicatedLocomotion)),
            ("economy-state", typeof(C3EconomyState)),
            ("statistics-state", typeof(C3StatisticsState)),
            (C3PlayerViewSample.StorageId, typeof(C3PlayerViewSample)),
            ("resource-state", typeof(C3ResourceState)),
            ("player-scores", typeof(C3PlayerScoresState)),
            ("market-rates", typeof(C3MarketRatesState)),
            ("diplomacy", typeof(C3DiplomacyState)),
            ("snapshot-begin", typeof(C3SnapshotBeginHeader)),
            ("snapshot-batch", typeof(C3SnapshotBatchHeader)),
            ("snapshot-end", typeof(C3SnapshotEndHeader)),
            ("frame-header", typeof(C3FrameHeader))
        };

        // Ids an older build recorded for a type that took a new id since,
        // each with the conversion its records read through (Legacy).
        public static readonly IReadOnlyList<C3WireLegacy> Legacies = Array.Empty<C3WireLegacy>();

        public static Type? TypeOf(string id)
        {
            foreach ((string registered, Type type) in Registered)
                if (registered == id) return type;
            return null;
        }

        internal static C3WireLegacy Legacy<T>(string id, C3WireConvert<T> convert) =>
            new(id, typeof(T), convert);
    }

    internal enum C3WireValueKind : byte
    {
        Bool,
        U8,
        I8,
        U16,
        I16,
        U32,
        I32,
        U64,
        I64,
        F32
    }

    internal enum C3WireRole : byte
    {
        Value,
        // A mask byte the codec makes.
        Mask,
        // The codec's mask argument, as a varint.
        Argument,
        // A varint count, then the rows.
        Rows
    }

    // When a field is on the wire: a condition on an earlier field of the
    // same layout. Field -1 is none.
    internal readonly struct C3WireCondition : IEquatable<C3WireCondition>
    {
        public static readonly C3WireCondition None = new(-1, C3WireWhen.NonZero, 0);

        public C3WireCondition(int field, C3WireWhen when, ulong value)
        {
            Field = field;
            When = when;
            Value = value;
        }

        public int Field { get; }
        public C3WireWhen When { get; }
        public ulong Value { get; }

        public bool Holds(ulong mask) => When switch
        {
            C3WireWhen.NonZero => mask != 0,
            C3WireWhen.AnyBit => (mask & Value) != 0,
            C3WireWhen.NoBit => (mask & Value) == 0,
            C3WireWhen.Equal => mask == Value,
            _ => mask != Value
        };

        public bool Equals(C3WireCondition other) => Field == other.Field && When == other.When && Value == other.Value;
        public override bool Equals(object? obj) => obj is C3WireCondition other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Field, When, Value);

        public override string ToString() => Field < 0 ? "-" : $"#{Field} {When} {Value}";
    }

    // One item of a type's wire layout, in the order its codec writes it.
    internal sealed class C3WireField : IEquatable<C3WireField>
    {
        public const int NoBase = -1;
        public const int FrameBase = -2;
        public const int PreviousBase = -3;

        public C3WireField(string name, C3WireRole role, C3WireValueKind kind, int count, C3WireEncoding encoding,
            C3WireQuantization quantization, C3WireCondition exact, C3WireCondition[] when, int deltaBase,
            bool zeroIsNone, int maximumRows = 0, C3WireLayout? rows = null, string? enumId = null,
            double defaultValue = 0)
        {
            Name = name;
            Role = role;
            Kind = kind;
            Count = count;
            Encoding = encoding;
            Quantization = quantization;
            Exact = exact;
            When = when;
            DeltaBase = deltaBase;
            ZeroIsNone = zeroIsNone;
            MaximumRows = maximumRows;
            Rows = rows;
            Enum = enumId;
            Default = defaultValue;
        }

        // The field's path through nested structs, such as State.Position.
        public string Name { get; }
        public C3WireRole Role { get; }
        public C3WireValueKind Kind { get; }
        // Components: 3 for a float3, 4 for a quaternion.
        public int Count { get; }
        public C3WireEncoding Encoding { get; }
        public C3WireQuantization Quantization { get; }
        // Full precision when it holds.
        public C3WireCondition Exact { get; }
        // Every condition holds when the field is on the wire.
        public C3WireCondition[] When { get; }
        public int DeltaBase { get; }
        public bool ZeroIsNone { get; }
        public int MaximumRows { get; }
        public C3WireLayout? Rows { get; }
        // The enum its values are members of (C3EnumTable), or null.
        public string? Enum { get; }
        // What a record that lacks the field reads it as (C3StoredDefault);
        // this build's alone, never in a layout table.
        public double Default { get; }

        public bool Equals(C3WireField? other) =>
            other != null && Name == other.Name && Role == other.Role && Kind == other.Kind && Count == other.Count &&
            Encoding == other.Encoding && Quantization == other.Quantization && Exact.Equals(other.Exact) &&
            When.AsSpan().SequenceEqual(other.When) && DeltaBase == other.DeltaBase &&
            ZeroIsNone == other.ZeroIsNone && MaximumRows == other.MaximumRows && Equals(Rows, other.Rows) &&
            Enum == other.Enum;

        public override bool Equals(object? obj) => Equals(obj as C3WireField);
        public override int GetHashCode() => HashCode.Combine(Name, Role, Kind, Count, Encoding);

        public override string ToString()
        {
            StringBuilder text = new($"{Name} {Role} {Kind}");
            if (Count != 1) text.Append('[').Append(Count).Append(']');
            text.Append(' ').Append(Encoding);
            if (Quantization != C3WireQuantization.None) text.Append(' ').Append(Quantization);
            if (Exact.Field >= 0) text.Append(" exact ").Append(Exact);
            foreach (C3WireCondition condition in When) text.Append(" when ").Append(condition);
            if (DeltaBase != NoBase) text.Append(" delta ").Append(DeltaBase).Append(ZeroIsNone ? "+1" : "");
            if (Rows != null) text.Append(" rows<=").Append(MaximumRows).Append(" (").Append(Rows).Append(')');
            return text.ToString();
        }
    }

    internal sealed class C3WireLayout : IEquatable<C3WireLayout>
    {
        public C3WireLayout(C3WireField[] fields) => Fields = fields;

        public C3WireField[] Fields { get; }

        public bool Equals(C3WireLayout? other) =>
            other != null && Fields.Length == other.Fields.Length &&
            Fields.AsSpan().SequenceEqual(other.Fields);

        public override bool Equals(object? obj) => Equals(obj as C3WireLayout);
        public override int GetHashCode() => Fields.Length;

        public override string ToString() => string.Join("; ", (IEnumerable<C3WireField>)Fields);

        // Whether records of this layout read into current field by name
        // need more than defaults for added fields and widened integers: a
        // field of the same name changed its count, whether it is a list, or
        // its kind otherwise.
        public bool NeedsConversionTo(C3WireLayout current)
        {
            foreach (C3WireField field in Fields)
            {
                if (field.Role is C3WireRole.Mask or C3WireRole.Argument) continue;
                foreach (C3WireField now in current.Fields)
                    if (now.Name == field.Name && now.Role is not (C3WireRole.Mask or C3WireRole.Argument) &&
                        !SameKind(field, now))
                        return true;
            }

            return false;
        }

        public static bool SameKind(C3WireField older, C3WireField current) =>
            older.Role == current.Role && older.Count == current.Count &&
            (older.Kind == current.Kind || older.Count == 1 && Widens(older.Kind, current.Kind)) &&
            (older.Rows == null || !older.Rows.NeedsConversionTo(current.Rows!));

        // An integer into one that holds its every value: a read value
        // carries an integer whole, sign-extended (C3WireValue).
        private static bool Widens(C3WireValueKind from, C3WireValueKind to) =>
            Integer(from) is { } older && Integer(to) is { } now && C3SnapshotLayout.Widens(older, now);

        private static C3SnapshotFieldKind? Integer(C3WireValueKind kind) => kind switch
        {
            C3WireValueKind.U8 => C3SnapshotFieldKind.U8,
            C3WireValueKind.I8 => C3SnapshotFieldKind.I8,
            C3WireValueKind.U16 => C3SnapshotFieldKind.U16,
            C3WireValueKind.I16 => C3SnapshotFieldKind.I16,
            C3WireValueKind.U32 => C3SnapshotFieldKind.U32,
            C3WireValueKind.I32 => C3SnapshotFieldKind.I32,
            C3WireValueKind.U64 => C3SnapshotFieldKind.U64,
            C3WireValueKind.I64 => C3SnapshotFieldKind.I64,
            _ => null
        };
    }
}
