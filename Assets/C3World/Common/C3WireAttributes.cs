// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3World
{
    // How a replicated field goes on the wire. C3WireCodecGenerator writes
    // each registered type's codec from these (C3WireTypes); the codec writes
    // fields in their declared order.
    public enum C3WireEncoding : byte
    {
        // Bytes and bools as a byte, ints and floats fixed, unsigned
        // integers as varints.
        Default,
        Byte,
        Fixed,
        // Unsigned LEB128; an int goes as its uint and must not be negative.
        Var,
        // Zigzag LEB128, for an int or a long of either sign.
        ZigZag,
        // No bytes of its own: the value lives in the bits of its group's
        // mask, set by the field for a mask the codec makes, read from them
        // for a mask that is a field.
        Packed,
        // Not on the wire; a replica keeps it at its default.
        None
    }

    // A group condition: when the field is on the wire.
    public enum C3WireWhen : byte
    {
        NonZero,
        AnyBit,
        NoBit,
        Equal,
        NotEqual
    }

    public enum C3WireQuantization : byte
    {
        None,
        // Each component in 1/256 m, as a zigzag varint.
        Position,
        // A float3's x and z in 1/256 m; y stays 0.
        Planar,
        // A float2 direction as a fixed uint16 turn.
        Angle,
        // A rotation's yaw as a fixed uint16 turn.
        Yaw
    }

    // Members names fields of the annotated struct field's own type, for a
    // struct this assembly cannot annotate.
    [AttributeUsage(AttributeTargets.Field, AllowMultiple = true)]
    public sealed class C3WireAttribute : Attribute
    {
        public C3WireAttribute(C3WireEncoding encoding) => Encoding = encoding;

        public C3WireEncoding Encoding { get; }
        public string[]? Members { get; set; }
    }

    // The field is on the wire only under a condition on a mask: a field
    // written before it, the codec's mask argument (an enum type), or a
    // byte the codec makes from its group's fields. A mask that names no
    // field is made: before its first field, with each bit set when a field
    // packed in it says so, or else when a field of that bit is not zero.
    // On a struct, the condition is its rows' (C3WireRows).
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Struct, AllowMultiple = true)]
    public sealed class C3WireGroupAttribute : Attribute
    {
        public C3WireGroupAttribute(string mask) : this(mask, C3WireWhen.NonZero, 0)
        {
        }

        public C3WireGroupAttribute(string mask, ulong bits) : this(mask, C3WireWhen.AnyBit, bits)
        {
        }

        public C3WireGroupAttribute(string mask, C3WireWhen when, ulong value)
        {
            Mask = mask;
            When = when;
            Value = value;
        }

        public C3WireGroupAttribute(Type argument, ulong bits) : this(argument.Name, C3WireWhen.AnyBit, bits) =>
            Argument = argument;

        public string Mask { get; }
        public C3WireWhen When { get; }
        public ulong Value { get; }
        // The enum type of a mask the codec takes as an argument.
        public Type? Argument { get; }
        public string[]? Members { get; set; }
    }

    // An unsigned varint as the difference from a base: a field written
    // before it, the previous row or record (Previous), or the frame's tick
    // (Frame), which a field takes when its group leaves it out.
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Struct, AllowMultiple = true)]
    public sealed class C3WireDeltaAttribute : Attribute
    {
        public const string Previous = "<previous>";
        public const string Frame = "<frame>";

        public C3WireDeltaAttribute(string baseField) => Base = baseField;

        public string Base { get; }
        // 0 stays 0 and anything else goes as its difference + 1.
        public bool ZeroIsNone { get; set; }
        public string[]? Members { get; set; }
    }

    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Struct, AllowMultiple = true)]
    public sealed class C3WireQuantizedAttribute : Attribute
    {
        public C3WireQuantizedAttribute(C3WireQuantization quantization) => Quantization = quantization;

        public C3WireQuantization Quantization { get; }
        // At full precision when this mask has ExactBits set.
        public string? Exact { get; set; }
        public ulong ExactBits { get; set; }
        public string[]? Members { get; set; }
    }

    // An array field as a varint count and its rows. On a struct, rows its
    // codec takes beside it (a span to write, a list to read into), after
    // its fields.
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Struct)]
    public sealed class C3WireRowsAttribute : Attribute
    {
        public C3WireRowsAttribute(int maximum) => Maximum = maximum;

        public int Maximum { get; }
        // A struct's rows: their element type and name.
        public Type? Element { get; set; }
        public string Name { get; set; } = "Rows";
    }
}
