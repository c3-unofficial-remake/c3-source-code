// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Lua
{
    // A type that crosses to Lua as a table of its public fields, named in
    // snake case. C3LuaRecordGenerator writes its Push and its Luau type;
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    internal sealed class C3LuaRecordAttribute : Attribute
    {
        // The type comes from Lua in bulk: instead of Push and Read, the
        // generator writes a reader of packed columns (C3LuaColumns) and
        // the type's entry in the schema Lua packs against.
        public bool Columns { get; set; }
        // A packed data record also handed to another script runtime.
        public bool Push { get; set; }

        // C# takes the type back from Lua: the generator writes its Read,
        // and that of every record its fields hold.
        public bool Read { get; set; }

        // A blittable struct of numbers, booleans and enums the host copies
        // into a Luau buffer as rows of its own layout: the generator writes
        // the accessors a script reads a row set with, and its Luau type.
        public bool Row { get; set; }

        // The SDK APIs, apart by spaces, whose scripts are
        // handed the type: their types hold it and every record it holds. A
        // row set is the bot API's. A bot reads a Columns record whole, as
        // its <Name>View type.
        public string? Sdk { get; set; }
    }

    // An enum a bot API row carries in a field of plain bytes: the enum
    // tables hold it beside the row sets', so a script names its members.
    [AttributeUsage(AttributeTargets.Enum)]
    internal sealed class C3LuaEnumAttribute : Attribute
    {
    }

    // The field's name in Lua where it is not the snake case of its own.
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    internal sealed class C3LuaFieldAttribute : Attribute
    {
        public C3LuaFieldAttribute(string name) => Name = name;

        public string Name { get; }
    }
}
