// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace C3Lua
{
    // A script's plain data as JSON and back: strings, finite numbers,
    // booleans and tables of them. A table with elements 1..n is an array,
    // any other an object under string keys.
    internal static class C3LuaJson
    {
        private const int MaximumDepth = 32;

        // The value at an index; a value that is no plain data is the
        // script's error.
        public static JToken Read(IntPtr stack, int index, int depth = 0)
        {
            if (index < 0) index = C3Luau.GetTop(stack) + index + 1;
            switch (C3Luau.Type(stack, index))
            {
                case C3Luau.Nil: return JValue.CreateNull();
                case C3Luau.Boolean: return C3Luau.ToBoolean(stack, index) != 0;
                case C3Luau.String: return C3Luau.Text(stack, index);
                case C3Luau.Number:
                    double number = C3Luau.ToNumber(stack, index);
                    if (!double.IsFinite(number)) throw new C3LuaException("A number that is kept is finite.");
                    if (number == Math.Floor(number) && Math.Abs(number) < 1L << 53) return (long)number;
                    return number;
                case C3Luau.Table:
                    if (depth >= MaximumDepth) throw new C3LuaException("The tables are nested too deep to keep.");
                    C3Luau.CheckStack(stack, 4);
                    int length = C3Luau.Length(stack, index);
                    if (length > 0)
                    {
                        JArray array = new();
                        for (int item = 1; item <= length; item++)
                        {
                            C3Luau.GetIndex(stack, index, item);
                            array.Add(Read(stack, -1, depth + 1));
                            C3Luau.SetTop(stack, -2);
                        }

                        return array;
                    }

                    // By key, so the same table always reads the same.
                    SortedDictionary<string, JToken> fields = new(StringComparer.Ordinal);
                    C3Luau.PushNil(stack);
                    while (C3Luau.Next(stack, index) != 0)
                    {
                        if (C3Luau.Type(stack, -2) != C3Luau.String)
                            throw new C3LuaException("A table that is kept is a list or has string keys.");
                        fields[C3Luau.Text(stack, -2)!] = Read(stack, -1, depth + 1);
                        C3Luau.SetTop(stack, -2);
                    }

                    return JObject.FromObject(fields);
                default:
                    throw new C3LuaException("Only strings, numbers, booleans and tables of them are kept.");
            }
        }

        public static void Push(IntPtr stack, JToken value)
        {
            C3Luau.CheckStack(stack, 4);
            switch (value)
            {
                case JArray array:
                    C3Luau.CreateTable(stack, array.Count, 0);
                    for (int item = 0; item < array.Count; item++)
                    {
                        Push(stack, array[item]);
                        C3Luau.SetIndex(stack, -2, item + 1);
                    }

                    break;
                case JObject fields:
                    C3Luau.CreateTable(stack, 0, fields.Count);
                    foreach (JProperty field in fields.Properties())
                    {
                        C3Luau.Push(stack, field.Name);
                        Push(stack, field.Value);
                        C3Luau.Set(stack, -3);
                    }

                    break;
                default:
                    switch (value.Type)
                    {
                        case JTokenType.Boolean: C3Luau.PushBoolean(stack, (bool)value ? 1 : 0); break;
                        case JTokenType.Integer or JTokenType.Float: C3Luau.PushNumber(stack, (double)value); break;
                        case JTokenType.String: C3Luau.Push(stack, (string)value!); break;
                        default: C3Luau.PushNil(stack); break;
                    }

                    break;
            }
        }
    }
}
