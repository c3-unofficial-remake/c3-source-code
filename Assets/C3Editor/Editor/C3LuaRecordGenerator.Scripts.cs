// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using C3Lua;
using C3Scripting;
using Unity.Collections.LowLevel.Unsafe;

namespace C3Editor
{
    // The script hosts' functions (C3ScriptSurface): each marked method
    // bound straight into its global's table, and their Luau types.
    internal static partial class C3LuaRecordGenerator
    {
        private const string ScriptBindingsPath = "Assets/C3Scripting/C3ScriptBindings.g.cs";
        private const string TestBindingsPath = "Assets/C3Editor/Editor/Director/C3ScriptTestBindings.g.cs";
        // The types-only modules of @engine/..., one a module the hosts serve.
        private const string EnginePath = "builtin/engine/";
        private const string HostRowsPath = "builtin/host/gen/rows.g.luau";

        private static Assembly ScriptAssembly => typeof(C3ScriptHost).Assembly;

        // One function or method: its global, its kind for a method, its Luau
        // name, the method, and the object kind it answers.
        private sealed class ScriptFunction
        {
            public string Global = string.Empty;
            public string? Kind;
            public string Name = string.Empty;
            public MethodInfo Method = null!;
            public string? Returns;

            public bool Waits => Answered(Method.ReturnType) != Method.ReturnType;
            public IEnumerable<ParameterInfo> Parameters => Method.GetParameters()
                .Where(parameter => parameter.ParameterType != typeof(CancellationToken));

            // What a script calls it as, for errors.
            public string Shown => Kind != null ? $"{Kind}:{Name}" : Name == C3ScriptHost.Callable ? Global : $"{Global}.{Name}";
            // The method's first parameter is its object's handle.
            public int First => Kind != null ? 2 : 1;
        }

        private static List<ScriptFunction> ScriptFunctions(IEnumerable<Type> owners)
        {
            List<ScriptFunction> functions = new();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (Type owner in owners.OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                string? global = owner.GetCustomAttribute<C3ScriptGlobalAttribute>()?.Name;
                foreach (MethodInfo method in owner.GetMethods(flags).OrderBy(method => method.MetadataToken))
                {
                    var function = method.GetCustomAttribute<C3ScriptFunctionAttribute>();
                    var kind = method.GetCustomAttribute<C3ScriptMethodAttribute>();
                    if (function == null && kind == null) continue;
                    if (global == null) throw new InvalidOperationException($"{owner.Name}.{method.Name}: its class names no global (C3ScriptGlobal).");
                    if (kind != null && (method.GetParameters().FirstOrDefault()?.ParameterType != typeof(long)))
                        throw new InvalidOperationException($"{owner.Name}.{method.Name}: a method takes its object's handle (long) first.");
                    ParameterInfo[] parameters = method.GetParameters();
                    bool waits = Answered(method.ReturnType) != method.ReturnType;
                    int tokens = parameters.Count(parameter => parameter.ParameterType == typeof(CancellationToken));
                    if (waits ? tokens != 1 || parameters[^1].ParameterType != typeof(CancellationToken) : tokens != 0)
                        throw new InvalidOperationException($"{owner.Name}.{method.Name}: only a waiting function takes a cancellation token, as its last parameter.");
                    functions.Add(new ScriptFunction
                    {
                        Global = global, Kind = kind?.Kind, Name = function?.Name ?? kind!.Name, Method = method,
                        Returns = function?.Returns ?? kind?.Returns
                    });
                }
            }

            // A function may be declared again with more arguments, an
            // overload its call tells apart by how many it is given.
            foreach (var same in functions.GroupBy(function => (function.Global, function.Kind, function.Name)).Where(group => group.Count() > 1))
                if (same.First().Kind != null || same.First().Name == C3ScriptHost.Callable ||
                    same.Select(function => function.Parameters.Count()).Distinct().Count() != same.Count())
                    throw new InvalidOperationException($"{same.First().Shown} is declared twice.");
            return functions;
        }

        // A Task's value type, or the type itself; void for a bare Task.
        private static Type Answered(Type type) =>
            type == typeof(Task) ? typeof(void)
            : type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>) ? type.GetGenericArguments()[0]
            : type;

        private static Type? ScriptRows(Type type) =>
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(C3ScriptRows<>) ? type.GetGenericArguments()[0] : null;

        private static Type? MapValue(Type type) =>
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) && type.GetGenericArguments()[0] == typeof(string)
                ? type.GetGenericArguments()[1]
                : null;

        private static string RowsName(Type row) => row.Name.EndsWith("Row", StringComparison.Ordinal) ? row.Name + "s" : row.Name + "Rows";

        private static IEnumerable<Type> ScriptParameters(ScriptFunction function) =>
            function.Parameters.Skip(function.Kind != null ? 1 : 0).Select(parameter => parameter.ParameterType);

        // The records the functions take or answer, with every record they
        // hold, and the rows their row sets carry. Another assembly's record
        // (the bot API's command) is that API's, typed and checked there.
        private static Type[] ScriptRecords(Type[] records, List<ScriptFunction> functions, Assembly owner)
        {
            HashSet<Type> reached = new();
            void Reach(Type type)
            {
                type = Nullable.GetUnderlyingType(type) ?? Answered(type);
                if (ScriptRows(type) is { } row)
                {
                    if (!IsRow(row)) throw new InvalidOperationException($"{row.Name}: a row set holds rows (Row = true).");
                    reached.Add(row);
                }
                else if (Element(type) is { } element) Reach(element);
                else if (MapValue(type) is { } mapped) Reach(mapped);
                else if (IsRecord(type) && type.Assembly != owner) reached.Add(type);
                else if (IsRecord(type) && reached.Add(type))
                {
                    if (IsColumns(type) || IsRow(type)) throw new InvalidOperationException($"{type.Name}: a script host's records are plain ones.");
                    foreach (FieldInfo field in Fields(type)) Reach(field.FieldType);
                }
                else if (type.IsEnum) { }
            }

            foreach (ScriptFunction function in functions)
            {
                foreach (Type parameter in ScriptParameters(function)) Reach(parameter);
                Reach(function.Method.ReturnType);
            }
            return records.Where(reached.Contains).ToArray();
        }

        // The C# nullable annotation of a reference type: whether it may be
        // null, from its own attribute or its context's; position: the
        // type's among its type's arguments, 1 for a Task's value.
        private static bool MayBeNull(IEnumerable<CustomAttributeData> own, MemberInfo context, int position = 0)
        {
            bool Flag(CustomAttributeTypedArgument argument) => argument.Value switch
            {
                byte flag => flag == 2,
                IReadOnlyList<CustomAttributeTypedArgument> flags => flags.Count > position && (byte)flags[position].Value! == 2,
                _ => false
            };

            foreach (CustomAttributeData attribute in own)
                if (attribute.AttributeType.Name == "NullableAttribute") return Flag(attribute.ConstructorArguments[0]);
            for (MemberInfo? at = context; at != null; at = at.DeclaringType)
                foreach (CustomAttributeData attribute in at.CustomAttributes)
                    if (attribute.AttributeType.Name == "NullableContextAttribute") return Flag(attribute.ConstructorArguments[0]);
            return true;
        }

        // A value's Luau type, nil where C# may give null; returns names an
        // object's kind.
        private static string ScriptName(Type type, bool mayBeNull, string? returns = null)
        {
            if (Nullable.GetUnderlyingType(type) is { } underlying) return ScriptName(underlying, false, returns) + "?";
            type = Answered(type);
            if (type == typeof(void)) return "()";
            if (type == typeof(bool)) return "boolean";
            if (type.IsEnum) return type.IsDefined(typeof(FlagsAttribute), false) ? "number" : EnumTable(type);
            if (IsNumber(type)) return "number";
            if (IsPoint(type)) return "vector";
            if (type == typeof(C3ScriptHandle)) return C3ScriptHandle.Kind;
            if (type == typeof(C3ScriptCallback)) return "() -> ()";
            // Plain data the engine hands a script.
            if (type == typeof(object)) return "any";
            if (type == typeof(C3ScriptObject))
                return (returns ?? throw new InvalidOperationException("A function that answers an object names its kind (Returns).")) +
                    (mayBeNull ? "?" : "");
            if (ScriptRows(type) is { } row) return RowsName(row);
            string optional = !type.IsValueType && mayBeNull ? "?" : "";
            if (type == typeof(string)) return "string" + optional;
            if (IsRecord(type)) return type.Name + optional;
            if (Element(type) is { } element) return $"{{ {ScriptName(element, false)} }}{optional}";
            if (MapValue(type) is { } mapped) return $"{{ [string]: {ScriptName(mapped, false)} }}{optional}";
            throw new InvalidOperationException($"{type} does not cross to a script.");
        }

        // A Luau key: a name, or a string where it is no name.
        private static string LuauKey(string key) =>
            System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Za-z_][A-Za-z0-9_]*$") && !Reserved.Contains(key) ? key : $"[\"{key}\"]";

        private static readonly HashSet<string> Reserved = new()
        {
            "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "if", "in", "local", "nil", "not", "or",
            "repeat", "return", "then", "true", "until", "while"
        };

        // records: the script records of the hosts' own assembly, which only
        // the hosts' types declare; all: every record of the game's
        // assemblies, for the bindings.
        private static IEnumerable<(string Path, string Content)> ScriptFiles(List<ScriptFunction> functions, Type[] reached,
            Type[] records, Type[] all)
        {
            List<ScriptFunction> tests = ScriptFunctions(new[] { typeof(C3ScriptTests) });
            Assembly editor = typeof(C3ScriptTests).Assembly;
            Type[] testRecords = ScriptRecords(Records(editor), tests, editor);
            Type[] plain = reached.Where(record => !IsRow(record)).ToArray();
            Type[] rows = reached.Where(IsRow).OrderBy(row => row.Name, StringComparer.Ordinal).ToArray();
            HashSet<Type> read = Read(all.Where(record => !IsColumns(record) && !IsRow(record)).Concat(testRecords).ToArray());
            List<ScriptComponent> components = ScriptComponents();
            yield return (ScriptBindingsPath, ScriptBindings(functions, plain, read, components));
            // The scenario harness's bindings stay in the Editor with its
            // records, which their own glue pushes before the game's.
            StringBuilder testBindings = ScriptBindingsHeader();
            AppendScriptBindings(testBindings, tests, read, components, TestGlue);
            testBindings.Append("\nnamespace C3Scripting\n{\n");
            AppendGlue(testBindings, TestGlue, testRecords.Where(record => !IsRow(record)).ToArray(), Glue);
            testBindings.Append("}\n");
            yield return (TestBindingsPath, testBindings.ToString());
            foreach ((string path, string content) in EntityPlanFiles(components))
                yield return (path, content);
            Type[] moduleRecords = records.Where(record => !IsRow(record)).Concat(testRecords).ToArray();
            foreach ((string path, string content) in ScriptModules(functions.Concat(tests).ToList(), moduleRecords, read, components))
                yield return (path, content);
            yield return (HostRowsPath, ScriptRowSets(rows));
        }

        // The classes that push what a function answers: the game's, and
        // the scenario harness's, which knows its records too.
        private const string Glue = "C3ScriptGlue", TestGlue = "C3ScriptTestGlue";

        private static StringBuilder ScriptBindingsHeader() =>
            new($"// {Header}\n#nullable enable\nusing System;\nusing C3Lua;\nusing C3Scripting;\n");

        private static void AppendScriptBindings(StringBuilder code, List<ScriptFunction> functions, HashSet<Type> read,
            List<ScriptComponent> components, string glue = Glue)
        {
            foreach (IGrouping<Type, ScriptFunction> owner in functions.GroupBy(function => function.Method.DeclaringType!)
                         .OrderBy(owner => owner.Key.FullName, StringComparer.Ordinal))
            {
                code.Append($"\nnamespace {owner.Key.Namespace}\n{{\n    partial class {owner.Key.Name}\n    {{\n");
                code.Append("        // Binds its functions (C3ScriptFunction, C3ScriptMethod) and enums into its host.\n");
                code.Append("        internal void Bind(C3ScriptHost.Binder binder)\n        {\n");
                foreach (IGrouping<(string?, string), ScriptFunction> named in owner.GroupBy(function => (function.Kind, function.Name)))
                {
                    ScriptFunction first = named.First();
                    string target = first.Kind != null
                        ? $"binder.Method(\"{first.Kind}\", \"{first.Name}\", "
                        : $"binder.Function(\"{first.Global}.{first.Name}\", ";
                    code.Append($"            {target}stack =>\n            {{\n");
                    // Overloads by how many arguments the call gives, the most first.
                    ScriptFunction[] overloads = named.OrderByDescending(function => function.Parameters.Count()).ToArray();
                    foreach (ScriptFunction function in overloads)
                    {
                        ParameterInfo[] parameters = function.Parameters.ToArray();
                        List<string> arguments = new();
                        for (int at = 0; at < parameters.Length; at++)
                        {
                            if (at == 0 && function.Kind != null)
                            {
                                arguments.Add($"host!.Handle(stack, 1, \"{function.Kind}\", \"{function.Shown}\")");
                                continue;
                            }
                            // A group's __call reads its arguments after the group.
                            int index = function.Name == C3ScriptHost.Callable ? at + 2 : at + 1;
                            arguments.Add(ScriptArgument(parameters[at], function, index, read));
                        }
                        if (function.Waits) arguments.Add("token");
                        string invoke = $"{function.Method.Name}({string.Join(", ", arguments)})";
                        if (function == overloads[^1]) code.Append(ScriptAnswer(function, invoke, "                ", glue));
                        else
                        {
                            code.Append($"                if (C3Luau.GetTop(stack) >= {parameters.Length})\n                {{\n");
                            code.Append(ScriptAnswer(function, invoke, "                    ", glue));
                            code.Append("                }\n");
                        }
                    }
                    code.Append("            });\n");
                }
                string global = owner.First().Global;
                code.Append(ComponentBindings(components, global));
                foreach (Type type in GlobalEnums(owner.Key.GetCustomAttribute<C3ScriptGlobalAttribute>()!.Enums, components, global))
                    code.Append($"            binder.Enum(\"{global}.enums.{EnumTable(type)}\", typeof({Name(type)}));\n");
                code.Append("        }\n    }\n}\n");
            }
        }

        private static string ScriptBindings(List<ScriptFunction> functions, Type[] records, HashSet<Type> read,
            List<ScriptComponent> components)
        {
            StringBuilder code = ScriptBindingsHeader();
            AppendScriptBindings(code, functions, read, components);
            code.Append("\nnamespace C3Scripting\n{\n");
            AppendGlue(code, Glue, records, null);
            code.Append(ComponentsCode(components));
            code.Append("}\n");
            return code.ToString();
        }

        // A glue class: Push hands a script any value its functions
        // answer, the records given among them. Another class's glue
        // (fallback) pushes what this one does not know.
        private static void AppendGlue(StringBuilder code, string glue, Type[] records, string? fallback)
        {
            code.Append($"    internal static class {glue}\n    {{\n");
            code.Append("        // A value a script is handed: nil, a boolean, a string, a number, a point, a record, a list\n");
            code.Append("        // of them or a table of them by string.\n");
            code.Append("        public static void Push(IntPtr stack, object? value)\n        {\n            C3Luau.CheckStack(stack, 4);\n");
            code.Append("            switch (value)\n            {\n");
            if (fallback == null)
            {
                code.Append("                case null: C3Luau.PushNil(stack); return;\n");
                code.Append("                case string text: C3Luau.Push(stack, text); return;\n");
                code.Append("                case bool flag: C3Luau.PushBoolean(stack, flag ? 1 : 0); return;\n");
                code.Append("                case Unity.Mathematics.float2 point: C3Luau.PushPoint(stack, point); return;\n");
            }
            foreach (Type record in records)
                code.Append($"                case {Name(record)} record: {RecordsClass(record)}.Push(stack, {(record.IsValueType ? "in " : "")}record); return;\n");
            code.Append("                case System.Collections.IDictionary map:\n");
            code.Append("                    C3Luau.CreateTable(stack, 0, map.Count);\n");
            code.Append("                    foreach (System.Collections.DictionaryEntry entry in map)\n                    {\n");
            code.Append("                        Push(stack, entry.Value);\n                        C3Luau.SetField(stack, -2, C3Luau.Key((string)entry.Key));\n                    }\n\n");
            code.Append("                    return;\n");
            code.Append("                case System.Collections.IList list:\n");
            code.Append("                    C3Luau.CreateTable(stack, list.Count, 0);\n");
            code.Append("                    for (int index = 0; index < list.Count; index++)\n                    {\n");
            code.Append("                        Push(stack, list[index]);\n                        C3Luau.SetIndex(stack, -2, index + 1);\n                    }\n\n");
            code.Append("                    return;\n");
            code.Append(fallback == null
                ? "                default: C3Luau.PushNumber(stack, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)); return;\n"
                : $"                default: {fallback}.Push(stack, value); return;\n");
            code.Append("            }\n        }\n    }\n");
        }

        // The statements that push a function's answer and count it.
        private static string ScriptAnswer(ScriptFunction function, string invoke, string pad, string glue)
        {
            Type returned = function.Method.ReturnType;
            if (returned == typeof(void)) return $"{pad}{invoke};\n{pad}return 0;\n";
            if (returned == typeof(Task)) return $"{pad}return host!.Await(stack, token => {invoke}, \"{function.Shown}\");\n";
            Type value = Answered(returned);
            string push = Pusher(value, "answer", "into", glue);
            return returned != value
                ? $"{pad}return host!.Await(stack, token => {invoke}, (into, answer) => {push}, \"{function.Shown}\");\n"
                : $"{pad}var answer = {invoke};\n{pad}{Pusher(value, "answer", "stack", glue)};\n{pad}return 1;\n";
        }

        private static string Pusher(Type type, string value, string stack, string glue)
        {
            if (type == typeof(C3ScriptObject)) return $"host!.PushObject({stack}, {value})";
            if (ScriptRows(type) is { } row) return $"host!.PushRows({stack}, {value}, \"{RowsName(row)}\")";
            return $"{glue}.Push({stack}, {value})";
        }

        // What reads a function's argument at index.
        private static string ScriptArgument(ParameterInfo parameter, ScriptFunction function, int index, HashSet<Type> read)
        {
            Type type = parameter.ParameterType;
            Type value = Nullable.GetUnderlyingType(type) ?? type;
            string call = function.Shown;
            if (value == typeof(C3ScriptHandle))
                return value == type
                    ? $"new C3ScriptHandle(host!.Handle(stack, {index}, C3ScriptHandle.Kind, \"{call}\"))"
                    : $"(host!.NullableHandle(stack, {index}, C3ScriptHandle.Kind, \"{call}\") is {{ }} handle{index} ? new C3ScriptHandle(handle{index}) : (C3ScriptHandle?)null)";
            if (IsRecord(type))
                return read.Contains(type)
                    ? $"{RecordsClass(type)}.Read{type.Name}(stack, {index})"
                    : throw new InvalidOperationException($"{call}: {type.Name} is no record C# reads (Read = true).");
            if (type == typeof(string))
                return MayBeNull(parameter.CustomAttributes, function.Method)
                    ? $"C3ScriptArgument.Text(stack, {index}, \"{call}\")"
                    : $"C3ScriptArgument.Text(stack, {index}, \"{call}\") ?? string.Empty";
            if (type == typeof(bool)) return $"C3ScriptArgument.Flag(stack, {index}, \"{call}\")";
            if (type == typeof(C3ScriptCallback)) return $"C3ScriptCallback.Read(stack, {index}, \"{call}\")";
            if (IsPoint(type)) return $"C3ScriptArgument.Point(stack, {index}, \"{call}\")";
            if (value.IsEnum)
                return value == type
                    ? $"({Name(type)})(long)C3ScriptArgument.Number(stack, {index}, \"{call}\")"
                    : $"(C3ScriptArgument.Nullable(stack, {index}, \"{call}\") is {{ }} enum{index} ? ({Name(value)})(long)enum{index} : ({Name(value)}?)null)";
            if (IsNumber(value))
                return value == type
                    ? $"({Name(type)})C3ScriptArgument.Number(stack, {index}, \"{call}\")"
                    : $"({Name(value)}?)C3ScriptArgument.Nullable(stack, {index}, \"{call}\")";
            throw new InvalidOperationException($"{call}: a function takes no {type}.");
        }

        // Each module a script requires (@engine/app): its types, the
        // records, row sets and object kinds its functions reach, then its
        // table. A types-only Luau module: the host serves the table itself.
        private static IEnumerable<(string Path, string Content)> ScriptModules(List<ScriptFunction> functions, Type[] records,
            HashSet<Type> read, List<ScriptComponent> components)
        {
            HashSet<Type> pushed = new();
            void Pushes(Type type)
            {
                type = Nullable.GetUnderlyingType(type) ?? Answered(type);
                if (Element(type) is { } element) Pushes(element);
                else if (MapValue(type) is { } mapped) Pushes(mapped);
                else if (IsRecord(type) && pushed.Add(type))
                    foreach (FieldInfo field in Fields(type)) Pushes(field.FieldType);
            }
            foreach (ScriptFunction function in functions) Pushes(function.Method.ReturnType);

            string Signature(ScriptFunction function, string? self)
            {
                IEnumerable<string> parameters = function.Parameters.Skip(function.Kind != null ? 1 : 0)
                    .Select(parameter => $"{parameter.Name}: {ScriptName(parameter.ParameterType, MayBeNull(parameter.CustomAttributes, function.Method))}");
                if (self != null) parameters = parameters.Prepend($"self: {self}");
                Type returned = function.Method.ReturnType;
                string answer = ScriptName(returned, MayBeNull(function.Method.ReturnParameter.CustomAttributes, function.Method,
                    returned.IsGenericType && returned.GetGenericTypeDefinition() == typeof(Task<>) ? 1 : 0), function.Returns);
                return $"({string.Join(", ", parameters)}) -> {answer}";
            }

            List<string> names = functions.Where(function => function.Kind == null).Select(function => function.Global)
                .Append("task").Distinct().OrderBy(name => name, StringComparer.Ordinal).ToList();
            foreach (string module in names)
            {
                List<ScriptFunction> own = functions.Where(function => function.Kind == null && function.Global == module).ToList();
                // What its types reach: records, row sets and object kinds, a kind's methods and fields with it.
                HashSet<Type> reachedRecords = new(), reachedRows = new(), reachedEnums = new();
                SortedSet<string> kinds = new(StringComparer.Ordinal);
                void Reach(Type type, string? kind)
                {
                    type = Nullable.GetUnderlyingType(type) ?? Answered(type);
                    if (type == typeof(C3ScriptObject) && kind != null) Kind(kind);
                    else if (type == typeof(C3ScriptHandle)) Kind(C3ScriptHandle.Kind);
                    else if (type.IsEnum && !type.IsDefined(typeof(FlagsAttribute), false)) reachedEnums.Add(type);
                    else if (ScriptRows(type) is { } row) reachedRows.Add(row);
                    else if (Element(type) is { } element) Reach(element, null);
                    else if (MapValue(type) is { } mapped) Reach(mapped, null);
                    else if (IsRecord(type) && records.Contains(type) && reachedRecords.Add(type))
                        foreach (FieldInfo field in Fields(type)) Reach(field.FieldType, null);
                }
                void Kind(string kind)
                {
                    if (!kinds.Add(kind)) return;
                    foreach (ScriptFunction method in functions.Where(function => function.Kind == kind))
                    {
                        foreach (Type parameter in ScriptParameters(method)) Reach(parameter, null);
                        Reach(method.Method.ReturnType, method.Returns);
                    }
                }
                foreach (ScriptFunction function in own)
                {
                    foreach (Type parameter in ScriptParameters(function)) Reach(parameter, null);
                    Reach(function.Method.ReturnType, function.Returns);
                }

                bool directory = module is "client" or "server";
                string hostType = char.ToUpperInvariant(module[0]) + module[1..];
                Type? owner = own.FirstOrDefault()?.Method.DeclaringType;
                Type[] enums = owner?.GetCustomAttribute<C3ScriptGlobalAttribute>() is { } global && global.Name == module
                    ? GlobalEnums(global.Enums, components, module)
                    : Array.Empty<Type>();
                List<string> exported = new();
                StringBuilder luau = new($"--!strict\n-- {Header}\n");
                luau.Append(directory
                    ? $"-- The exported types of @engine/{module}.\n"
                    : $"-- The types of @engine/{module}: the host serves its table, never this file.\n");
                foreach (Type type in enums)
                {
                    string enumName = EnumTable(type);
                    exported.Add(enumName);
                    luau.Append(type.IsDefined(typeof(FlagsAttribute), false)
                        ? $"\nexport type {enumName} = number\n"
                        : $"\nexport type {enumName} = {{ __enum: \"{enumName}\" }}\n");
                }
                // An enum its types name without the module serving the enum's table: the type alone, structural as everywhere.
                foreach (Type type in reachedEnums.Except(enums).OrderBy(EnumTable, StringComparer.Ordinal))
                {
                    string enumName = EnumTable(type);
                    exported.Add(enumName);
                    luau.Append($"\nexport type {enumName} = {{ __enum: \"{enumName}\" }}\n");
                }
                foreach (Type record in records.Where(reachedRecords.Contains))
                {
                    exported.Add(record.Name);
                    luau.Append($"\nexport type {record.Name} = {{\n");
                    foreach (FieldInfo field in Fields(record))
                    {
                        string type = ScriptName(field.FieldType, MayBeNull(field.CustomAttributes, field));
                        luau.Append(read.Contains(record) && !pushed.Contains(record)
                            ? $"   {LuauKey(Key(field))}: {type.TrimEnd('?')}?,\n"
                            : $"   {LuauKey(Key(field))}: {type},\n");
                    }
                    luau.Append("}\n");
                }
                ComponentTypes(luau, components, module, exported);

                foreach (Type row in reachedRows.OrderBy(row => row.Name, StringComparer.Ordinal))
                {
                    string name = RowsName(row);
                    exported.Add(name);
                    luau.Append($"\n-- A row set (C3ScriptRows): set:field(index), index from 1.\nexport type {name} = {{\n   count: number,\n");
                    foreach ((string key, FieldInfo field, bool point) in RowFields(row))
                    {
                        string rowType = point ? "vector"
                            : field.FieldType == typeof(bool) ? "boolean"
                            : field.FieldType.IsEnum && !field.FieldType.IsDefined(typeof(FlagsAttribute), false) ? EnumTable(field.FieldType)
                            : "number";
                        luau.Append($"   {key}: (self: {name}, index: number) -> {rowType},\n");
                    }
                    luau.Append("}\n");
                }

                foreach (string kind in kinds)
                {
                    exported.Add(kind);
                    luau.Append($"\nexport type {kind} = {{\n");
                    foreach (ScriptFunction method in functions.Where(function => function.Kind == kind)
                                 .OrderBy(method => method.Name, StringComparer.Ordinal))
                        luau.Append($"   {LuauKey(method.Name)}: {Signature(method, kind)},\n");
                    luau.Append("}\n");
                }

                SortedDictionary<string, object> tree = new(StringComparer.Ordinal);
                foreach (ScriptFunction function in own)
                {
                    string[] parts = function.Name.Split('.');
                    SortedDictionary<string, object> at = tree;
                    for (int index = 0; index < parts.Length - 1; index++)
                    {
                        if (!at.TryGetValue(parts[index], out object? next)) at[parts[index]] = next = new SortedDictionary<string, object>(StringComparer.Ordinal);
                        at = (SortedDictionary<string, object>)next;
                    }
                    // An overload's types are an intersection of its signatures.
                    at[parts[^1]] = at.TryGetValue(parts[^1], out object? declared)
                        ? $"({declared}) & ({Signature(function, null)})"
                        : Signature(function, null);
                }
                if (module == "task")
                    foreach ((string name, string type) in C3ScriptHost.Declared) tree[name] = type;
                if (ComponentTree(components, module) is { } readable) tree["components"] = readable;
                if (enums.Length > 0)
                {
                    SortedDictionary<string, object> tables = new(StringComparer.Ordinal);
                    foreach (Type type in enums)
                    {
                        string enumName = EnumTable(type);
                        tables[enumName] = "{ " + string.Join(", ", Enum.GetNames(type).Select(name => $"{name}: {enumName}")) + " }";
                    }
                    tree["enums"] = tables;
                }

                void Write(SortedDictionary<string, object> group, int depth)
                {
                    string pad = new(' ', depth * 3);
                    foreach ((string key, object entry) in group)
                    {
                        if (entry is SortedDictionary<string, object> inner)
                        {
                            luau.Append($"{pad}{LuauKey(key)}: {{\n");
                            Write(inner, depth + 1);
                            luau.Append($"{pad}}},\n");
                        }
                        else luau.Append($"{pad}{LuauKey(key)}: {entry},\n");
                    }
                }

                // A module called as a function (C3ScriptHost.Callable) types its call on its metatable.
                ScriptFunction? called = own.FirstOrDefault(function => function.Name == C3ScriptHost.Callable);
                if (called != null) tree.Remove(C3ScriptHost.Callable);
                if (directory)
                {
                    exported.Add(hostType);
                    luau.Append(called != null ? $"\nexport type {hostType} = typeof(setmetatable({{}} :: {{\n" : $"\nexport type {hostType} = {{\n");
                    Write(tree, 1);
                    luau.Append(called != null
                        ? $"}}, {{}} :: {{ __call: {Signature(called, "any")} }}))\n\nreturn table.freeze({{}})\n"
                        : "}\n\nreturn table.freeze({})\n");
                    yield return ($"{EnginePath}{module}/type.luau", luau.ToString());

                    StringBuilder init = new($"--!strict\n-- {Header}\n");
                    init.Append($"-- The types of @engine/{module}: the host serves its table, never this file.\n\n");
                    init.Append($"local types = require \"@engine/{module}/type\"\n\n");
                    foreach (string name in exported) init.Append($"export type {name} = types.{name}\n");
                    init.Append($"\nlocal {module}: types.{hostType} = nil :: any\n\nreturn {module}\n");
                    yield return ($"{EnginePath}{module}/init.luau", init.ToString());
                }
                else
                {
                    luau.Append(called != null ? $"\nlocal {module}: typeof(setmetatable({{}} :: {{\n" : $"\nlocal {module}: {{\n");
                    Write(tree, 1);
                    luau.Append(called != null
                        ? $"}}, {{}} :: {{ __call: {Signature(called, "any")} }})) = nil :: any\n\nreturn {module}\n"
                        : $"}} = nil :: any\n\nreturn {module}\n");
                    yield return ($"{EnginePath}{module}.luau", luau.ToString());
                }
            }
        }

        // The row sets' accessors: a metatable each, which a row set the
        // engine answers takes.
        private static string ScriptRowSets(Type[] rows)
        {
            StringBuilder luau = new($"--!strict\n-- {Header}\n");
            luau.Append("-- The accessors of the row sets the engine answers (C3ScriptRows), by name: the host gives\n");
            luau.Append("-- each row set its metatable. set:field(index), index from 1.\n\n");
            luau.Append("type Answer = { buffer: buffer, count: number }\n");
            foreach (Type row in rows)
            {
                if (!row.IsValueType || !UnsafeUtility.IsUnmanaged(row))
                    throw new InvalidOperationException($"Row {row.Name} is no unmanaged struct.");
                int stride = UnsafeUtility.SizeOf(row);
                string name = RowsName(row);
                luau.Append($"\nlocal {name} = {{}}\n{name}.__index = {name}\n");
                foreach ((string key, FieldInfo field, bool point) in RowFields(row))
                {
                    int offset = UnsafeUtility.GetFieldOffset(field);
                    if (point)
                    {
                        luau.Append($"function {name}.{key}(self: Answer, index: number): vector\n   local at = (index - 1) * {stride} + {offset}\n");
                        luau.Append("   return vector.create(buffer.readf32(self.buffer, at), 0, buffer.readf32(self.buffer, at + 4))\nend\n");
                        continue;
                    }

                    (string readField, _) = RowRead(field.FieldType);
                    string value = $"buffer.{readField}(self.buffer, (index - 1) * {stride} + {offset})";
                    bool flag = field.FieldType == typeof(bool);
                    luau.Append($"function {name}.{key}(self: Answer, index: number): {(flag ? "boolean" : "number")} return {value}{(flag ? " ~= 0" : "")} end\n");
                }
            }

            luau.Append("\nreturn {\n");
            foreach (Type row in rows) luau.Append($"   {RowsName(row)} = {RowsName(row)},\n");
            return luau.Append("}\n").ToString();
        }
    }
}
