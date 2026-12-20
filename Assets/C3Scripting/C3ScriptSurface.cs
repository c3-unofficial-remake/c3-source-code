// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Lua;

namespace C3Scripting
{
    // What a script host hands its scripts, declared once in C#: each engine function is a method marked with
    // its Luau name. The generator (C3LuaRecordGenerator) writes the
    // bindings (C3ScriptBindings.g.cs) and the types (host/gen/host.d.luau).
    // A method that returns a Task suspends the calling script until it
    // ends; its result, or its exception's message raised there, resumes it.

    // The @engine module a class's functions go in: server.
    [AttributeUsage(AttributeTargets.Class)]
    internal sealed class C3ScriptGlobalAttribute : Attribute
    {
        public C3ScriptGlobalAttribute(string name) => Name = name;

        public string Name { get; }
        // Enums whose members the scripts read by name, under <global>.enums.
        public Type[] Enums { get; set; } = Array.Empty<Type>();
    }

    // A function of the class's global, by its path there ("sets.query").
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class C3ScriptFunctionAttribute : Attribute
    {
        public C3ScriptFunctionAttribute(string name) => Name = name;

        public string Name { get; }
        // The kind of object it answers (a C3ScriptObject), for its type.
        public string? Returns { get; set; }
    }

    // A method of an object kind (set:count()): its first parameter is the
    // object's handle (long).
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class C3ScriptMethodAttribute : Attribute
    {
        public C3ScriptMethodAttribute(string kind, string name) => (Kind, Name) = (kind, name);

        public string Kind { get; }
        public string Name { get; }
        public string? Returns { get; set; }
    }

    // An object a function answers: a userdata of its kind holding its
    // handle, whose methods are its kind's, shared by every object of the
    // kind. Once the script drops it, the collector hands its handle back to
    // the kind's release (C3ScriptHost.Releases).
    internal sealed class C3ScriptObject
    {
        public C3ScriptObject(string kind, long handle) => (Kind, Handle) = (kind, handle);

        public string Kind { get; }
        public long Handle { get; }
    }

    // A set a function takes: its handle.
    internal readonly struct C3ScriptHandle
    {
        // The object kind it takes.
        public const string Kind = "Set";

        public C3ScriptHandle(long value) => Value = value;

        public long Value { get; }
    }

    // How the generated bindings read a function's arguments: nil reads as
    // the default, another type than declared is the script's error.
    internal static class C3ScriptArgument
    {
        public static string? Text(IntPtr stack, int index, string call) => C3Luau.Type(stack, index) switch
        {
            C3Luau.Nil => null,
            C3Luau.String => C3Luau.Text(stack, index),
            _ => throw new C3LuaException($"{call} takes a string as its argument {index}.")
        };

        public static double Number(IntPtr stack, int index, string call) => C3Luau.Type(stack, index) switch
        {
            C3Luau.Nil => 0,
            C3Luau.Number => C3Luau.ToNumber(stack, index),
            _ => throw new C3LuaException($"{call} takes a number as its argument {index}.")
        };

        public static double? Nullable(IntPtr stack, int index, string call) =>
            C3Luau.Type(stack, index) == C3Luau.Nil ? null : Number(stack, index, call);

        public static bool Flag(IntPtr stack, int index, string call) => C3Luau.Type(stack, index) switch
        {
            C3Luau.Nil => false,
            C3Luau.Boolean => C3Luau.ToBoolean(stack, index) != 0,
            _ => throw new C3LuaException($"{call} takes a boolean as its argument {index}.")
        };

        public static Unity.Mathematics.float2 Point(IntPtr stack, int index, string call) =>
            C3Luau.Point(stack, index) ?? throw new C3LuaException($"{call} takes a vector as its argument {index}.");
    }
}
