// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using C3Lua;
using C3World;

namespace C3Bot
{
    // The gameplay data as a bot reads it, one record a
    // call: read-only tables named as the data API names the fields, a
    // reference as the id of the row it names in the nearest enclosing list
    // of that record, as a layer writes it. c3.luau keeps what it read.
    internal static class C3BotGameplayData
    {
        [C3Runtime.C3ProcessShared("each record type's members as reflection reads them, the same for every world")]
        private static readonly Dictionary<Type, (string Key, Func<object, object?> Get, Type Type)[]> members = new();

        [C3Runtime.C3ProcessShared("each loaded data's top-level rows by id, built once a list")]
        private static readonly ConditionalWeakTable<object, Dictionary<string, Dictionary<string, int>>> ids = new();

        // One field of the data (a boxed C3GameplayData): a list's row by its
        // position from 1 or its id, then its position; the list's length for
        // no key; any other field whole. False for what it lacks.
        public static bool Push(IntPtr stack, object data, string field, object? key)
        {
            foreach ((string name, Func<object, object?> get, Type type) in Members(typeof(C3GameplayData)))
            {
                if (name != field) continue;
                Dictionary<Type, List<IList>> scopes = new();
                Open(data, typeof(C3GameplayData), scopes);
                if (Item(type) is not { } row)
                {
                    Value(stack, get(data), type, scopes);
                    return true;
                }

                IList list = get(data) as IList ?? Array.Empty<object>();
                if (key == null)
                {
                    C3Luau.PushNumber(stack, list.Count);
                    return true;
                }

                int index = key is string id ? Find(data, field, list, row, id) : (int)(double)key - 1;
                if (index < 0 || index >= list.Count) return false;
                Value(stack, list[index], row, scopes);
                C3Luau.PushNumber(stack, index + 1);
                return true;
            }

            return false;
        }

        // A definition rows name by index, as its nation's member and that
        // member's object: { name, index, nation, member, object }.
        public static bool PushDefinition(IntPtr stack, object data, string name, int index)
        {
            C3GameplayData root = (C3GameplayData)data;
            if (!C3BotNames.TryParse(name, out C3Gameplay.C3NationUnitId id)) return false;
            foreach (C3NationDefinition nation in root.Nations)
            {
                if (nation.Id != id.NationSid) continue;
                foreach (C3NationMember member in nation.Members)
                {
                    if (!string.Equals(member.Id, id.ObjectSid.ToString(), StringComparison.OrdinalIgnoreCase)) continue;
                    Dictionary<Type, List<IList>> scopes = new();
                    Open(data, typeof(C3GameplayData), scopes);
                    C3Luau.CheckStack(stack, 4);
                    C3Luau.CreateTable(stack, 0, 5);
                    C3Luau.Push(stack, name);
                    C3Luau.SetField(stack, -2, C3Luau.Key("name"));
                    C3Luau.PushNumber(stack, index);
                    C3Luau.SetField(stack, -2, C3Luau.Key("index"));
                    C3Luau.Push(stack, nation.Id);
                    C3Luau.SetField(stack, -2, C3Luau.Key("nation"));
                    Value(stack, root.Objects[member.Object.Index], typeof(C3ObjectDefinition), scopes);
                    C3Luau.SetField(stack, -2, C3Luau.Key("object"));
                    Open(nation, typeof(C3NationDefinition), scopes);
                    Value(stack, member, typeof(C3NationMember), scopes);
                    C3Luau.SetField(stack, -2, C3Luau.Key("member"));
                    C3Luau.SetReadOnly(stack, -1, 1);
                    return true;
                }
            }

            return false;
        }

        private static int Find(object data, string field, IList list, Type row, string id)
        {
            Dictionary<string, Dictionary<string, int>> lists = ids.GetOrCreateValue(data);
            lock (lists)
            {
                if (!lists.TryGetValue(field, out Dictionary<string, int>? rows))
                {
                    rows = new Dictionary<string, int>(StringComparer.Ordinal);
                    FieldInfo? key = row.GetField("Id");
                    for (int index = 0; key != null && index < list.Count; index++) rows.TryAdd((string)key.GetValue(list[index])!, index);
                    lists.Add(field, rows);
                }

                return rows.TryGetValue(id, out int found) ? found : -1;
            }
        }

        private static void Value(IntPtr stack, object? value, Type type, Dictionary<Type, List<IList>> scopes)
        {
            C3Luau.CheckStack(stack, 4);
            type = Nullable.GetUnderlyingType(type) ?? type;
            Type? item = Item(type);
            if (value == null)
            {
                if (item != null && type.IsArray) C3Luau.CreateTable(stack, 0, 0);
                else if (type == typeof(string)) C3Luau.Push(stack, string.Empty);
                else C3Luau.PushNil(stack);
                return;
            }

            if (type == typeof(bool)) C3Luau.PushBoolean(stack, (bool)value ? 1 : 0);
            else if (type == typeof(string)) C3Luau.Push(stack, (string)value);
            else if (type.IsEnum || type.IsPrimitive) C3Luau.PushNumber(stack, Convert.ToDouble(value));
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(C3Ref<>)) Reference(stack, value, type, scopes);
            else if (item != null)
            {
                IList list = (IList)value;
                C3Luau.CreateTable(stack, list.Count, 0);
                for (int index = 0; index < list.Count; index++)
                {
                    Value(stack, list[index], item, scopes);
                    C3Luau.SetIndex(stack, -2, index + 1);
                }

                C3Luau.SetReadOnly(stack, -1, 1);
            }
            else Record(stack, value, type, scopes);
        }

        private static void Record(IntPtr stack, object value, Type type, Dictionary<Type, List<IList>> scopes)
        {
            (string Key, Func<object, object?> Get, Type Type)[] fields = Members(type);
            List<Type> opened = Open(value, type, scopes);
            C3Luau.CreateTable(stack, 0, fields.Length);
            foreach ((string key, Func<object, object?> get, Type field) in fields)
            {
                Value(stack, get(value), field, scopes);
                C3Luau.SetField(stack, -2, C3Luau.Key(key));
            }

            foreach (Type row in opened) scopes[row].RemoveAt(scopes[row].Count - 1);
            C3Luau.SetReadOnly(stack, -1, 1);
        }

        // A record's lists of rows with an id are in scope for all it holds.
        private static List<Type> Open(object value, Type type, Dictionary<Type, List<IList>> scopes)
        {
            List<Type> opened = new();
            foreach ((_, Func<object, object?> get, Type field) in Members(type))
                if (Item(field) is { } row && row.GetField("Id") != null && get(value) is IList list)
                {
                    if (!scopes.TryGetValue(row, out List<IList>? lists)) scopes.Add(row, lists = new List<IList>());
                    lists.Add(list);
                    opened.Add(row);
                }

            return opened;
        }

        private static void Reference(IntPtr stack, object value, Type type, Dictionary<Type, List<IList>> scopes)
        {
            Type row = type.GetGenericArguments()[0];
            if (!(bool)type.GetProperty("HasValue")!.GetValue(value) || !scopes.TryGetValue(row, out List<IList>? lists) ||
                lists.Count == 0)
            {
                C3Luau.PushNil(stack);
                return;
            }

            int index = (int)type.GetProperty("Index")!.GetValue(value);
            C3Luau.Push(stack, (string)row.GetField("Id")!.GetValue(lists[^1][index]!)!);
        }

        // A list's items: an array's or a read-only list's.
        private static Type? Item(Type type) =>
            type.IsArray ? type.GetElementType()
            : type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ? type.GetGenericArguments()[0]
            : null;

        // A record's public fields, then its settable properties, as the
        // records generator reads them.
        private static (string Key, Func<object, object?> Get, Type Type)[] Members(Type record)
        {
            lock (members)
            {
                if (members.TryGetValue(record, out var found)) return found;
                IEnumerable<(string, Func<object, object?>, Type)> fields = record
                    .GetFields(BindingFlags.Public | BindingFlags.Instance).OrderBy(field => field.MetadataToken)
                    .Select(field => (Key(field), (Func<object, object?>)field.GetValue, field.FieldType));
                IEnumerable<(string, Func<object, object?>, Type)> properties = record
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.GetIndexParameters().Length == 0 && property.SetMethod != null)
                    .OrderBy(property => property.MetadataToken)
                    .Select(property => (Key(property), (Func<object, object?>)property.GetValue, property.PropertyType));
                return members[record] = fields.Concat(properties).ToArray();
            }
        }

        private static string Key(MemberInfo member) => member.GetCustomAttribute<C3LuaFieldAttribute>()?.Name ?? Snake(member.Name);

        // C3LuaRecordGenerator's snake case.
        private static string Snake(string name)
        {
            StringBuilder snake = new();
            for (int index = 0; index < name.Length; index++)
            {
                char character = name[index];
                bool boundary = index > 0 && char.IsUpper(character) &&
                    (!char.IsUpper(name[index - 1]) || (index + 1 < name.Length && char.IsLower(name[index + 1])));
                if (boundary) snake.Append('_');
                snake.Append(char.ToLowerInvariant(character));
            }

            return snake.ToString();
        }
    }
}
