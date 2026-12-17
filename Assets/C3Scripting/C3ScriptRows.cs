// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Runtime.InteropServices;
using C3Lua;

namespace C3Scripting
{
    // A row set an engine call answers: rows of an
    // unmanaged [C3LuaRecord(Row = true)] struct in one Luau buffer, read
    // through the package's generated accessors. The set keeps its buffer
    // and its table across answers, the buffer grown by doubling, so a
    // steady answer makes no managed or Luau object.
    internal interface IC3ScriptRows
    {
        void Push(IntPtr stack);
    }

    internal sealed class C3ScriptRows<T> : IC3ScriptRows where T : unmanaged
    {
        private static readonly IntPtr BufferKey = C3Luau.Key("buffer"), CountKey = C3Luau.Key("count");

        private T[] rows = new T[16];
        // The table and buffer the state holds for this set, once pushed.
        private int table, buffer;
        private int capacity;

        public int Count { get; private set; }

        public void Clear() => Count = 0;

        public void Add(in T row)
        {
            if (Count == rows.Length) Array.Resize(ref rows, rows.Length * 2);
            rows[Count++] = row;
        }

        // Pushes the set's table: { buffer, count } over these rows.
        public void Push(IntPtr stack)
        {
            C3Luau.CheckStack(stack, 3);
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(rows, 0, Count));
            if (table == 0)
            {
                C3Luau.CreateTable(stack, 0, 2);
                table = C3Luau.Reference(stack, -1);
                C3Luau.SetTop(stack, -2);
            }
            C3Luau.PushReference(stack, table);
            if (buffer == 0 || bytes.Length > capacity)
            {
                if (buffer != 0) C3Luau.Release(stack, buffer);
                capacity = Math.Max(capacity * 2, Math.Max(bytes.Length, 64));
                C3Luau.NewBuffer(stack, capacity);
                buffer = C3Luau.Reference(stack, -1);
                C3Luau.SetField(stack, -2, BufferKey);
            }
            C3Luau.PushReference(stack, buffer);
            bytes.CopyTo(C3Luau.BufferBytes(stack, -1));
            C3Luau.SetTop(stack, -2);
            C3Luau.PushNumber(stack, Count);
            C3Luau.SetField(stack, -2, CountKey);
        }
    }
}
