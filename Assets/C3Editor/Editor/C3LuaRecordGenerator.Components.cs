// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using C3Catalogs;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Editor
{
    // The components the script runtimes read (C3ScriptComponent): a typed
    // read a component, server.components.<Name>(id), a write where one
    // opts in, whether an enableable one is enabled
    // (server.components.enabled.<Name>(id)), and their Luau records.
    internal static partial class C3LuaRecordGenerator
    {
        private sealed class ScriptComponent
        {
            public Type Type = null!;
            public string Name = string.Empty;
            public bool Buffer;
            public bool Server;
            public bool Client;
            public bool Writable;
            public bool Enableable;
        }

        private static List<ScriptComponent> ScriptComponents()
        {
            Assembly catalogs = typeof(C3ScriptComponentAttribute).Assembly;
            string catalogsName = catalogs.GetName().Name;
            List<ScriptComponent> components = new();
            foreach (Type type in AppDomain.CurrentDomain.GetAssemblies()
                         .Where(assembly => assembly == catalogs || assembly.GetReferencedAssemblies().Any(name => name.Name == catalogsName))
                         .SelectMany(assembly => assembly.GetTypes())
                         .Where(type => type.IsDefined(typeof(C3ScriptComponentAttribute), false))
                         .OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                var marked = type.GetCustomAttribute<C3ScriptComponentAttribute>()!;
                bool buffer = typeof(IBufferElementData).IsAssignableFrom(type);
                if (!type.IsValueType || !buffer && !typeof(IComponentData).IsAssignableFrom(type) || !UnsafeUtility.IsUnmanaged(type))
                    throw new InvalidOperationException($"{type.Name}: a script component is an unmanaged IComponentData or IBufferElementData struct.");
                if (marked.Writable && (buffer || !marked.Server))
                    throw new InvalidOperationException($"{type.Name}: only a server component, not a buffer, is writable.");
                foreach ((MemberInfo Member, Type Type) field in ComponentMembers(type)) ComponentType(field, marked.Writable);
                components.Add(new ScriptComponent
                {
                    Type = type, Name = EnumTable(type), Buffer = buffer, Server = marked.Server, Client = marked.Client,
                    Writable = marked.Writable, Enableable = typeof(IEnableableComponent).IsAssignableFrom(type)
                });
            }

            foreach (IGrouping<string, Type> same in components.Select(component => component.Type)
                         .Concat(components.SelectMany(component => Nested(component.Type)))
                         .Distinct().GroupBy(EnumTable).Where(group => group.Count() > 1))
                throw new InvalidOperationException($"Two script components or the records they hold are named {same.Key}.");
            return components;
        }

        // A record's members: its public fields, or a readonly struct's
        // public properties (an immutable value such as a revision).
        private static (MemberInfo Member, Type Type)[] ComponentMembers(Type type) =>
            type.IsDefined(typeof(IsReadOnlyAttribute), false) && Fields(type).Length == 0
                ? type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.GetIndexParameters().Length == 0)
                    .OrderBy(property => property.MetadataToken).Select(property => ((MemberInfo)property, property.PropertyType)).ToArray()
                : Fields(type).Select(field => ((MemberInfo)field, field.FieldType)).ToArray();

        private static IEnumerable<ScriptComponent> ComponentsOf(List<ScriptComponent> components, string global) =>
            components.Where(component => global == "server" ? component.Server : global == "client" && component.Client);

        // What a component's field crosses as: b a boolean, n a number, e an
        // enum's number, p a ground point, v a vector, i an entity's ID, r
        // a nested record of the game's own struct.
        private static char ComponentType((MemberInfo Member, Type Type) field, bool writable)
        {
            Type type = field.Type;
            string where = $"{field.Member.DeclaringType!.Name}.{field.Member.Name}";
            char kind = field.Member.IsDefined(typeof(FixedBufferAttribute)) ? '?'
                : type == typeof(bool) ? 'b'
                : IsNumber(type) ? 'n'
                : type.IsEnum ? 'e'
                : type == typeof(float2) ? 'p'
                : type == typeof(float3) ? 'v'
                : type == typeof(Entity) ? 'i'
                : type.IsValueType && type.Namespace?.StartsWith("C3", StringComparison.Ordinal) == true && ComponentMembers(type).Length > 0 ? 'r'
                : '?';
            if (kind == '?') throw new InvalidOperationException($"{where}: {type} does not cross to a script (C3ScriptComponent).");
            if (kind == 'r')
                foreach ((MemberInfo Member, Type Type) held in ComponentMembers(type)) ComponentType(held, writable);
            if (writable && kind is 'v' or 'i' or 'r')
                throw new InvalidOperationException($"{where}: a writable component holds numbers, booleans, enums and points only.");
            return kind;
        }

        // The game's structs a component's fields hold, deepest first.
        private static IEnumerable<Type> Nested(Type type)
        {
            foreach ((MemberInfo Member, Type Type) field in ComponentMembers(type))
            {
                if (ComponentType(field, false) != 'r') continue;
                foreach (Type inner in Nested(field.Type)) yield return inner;
                yield return field.Type;
            }
        }

        private static IEnumerable<Type> ComponentRecords(IEnumerable<ScriptComponent> components) =>
            components.SelectMany(component => Nested(component.Type).Append(component.Type)).Distinct();

        // A global's enum tables: its own, then those its components' fields
        // reach, so a script names their members.
        private static Type[] GlobalEnums(Type[] own, List<ScriptComponent> components, string global) =>
            own.Concat(ComponentRecords(ComponentsOf(components, global)).SelectMany(ComponentMembers).Select(field => field.Type)
                .Where(type => type.IsEnum && !own.Contains(type)).Distinct().OrderBy(type => type.Name, StringComparer.Ordinal)).ToArray();

        // The component reads and writes in a scripts class's Bind: Seen
        // finds the object, Entities is its world.
        private static string ComponentBindings(List<ScriptComponent> components, string global)
        {
            StringBuilder code = new();
            const string entity = "Unity.Entities.Entity";
            foreach (ScriptComponent component in ComponentsOf(components, global))
            {
                string name = Name(component.Type), call = $"{global}.components.{component.Name}";
                code.Append($"            binder.Function(\"{call}\", stack =>\n            {{\n");
                code.Append($"                {entity} entity = Seen(C3ScriptArgument.Number(stack, 1, \"{call}\"));\n");
                code.Append("                Unity.Entities.EntityManager entities = Entities;\n");
                code.Append($"                if (entity == {entity}.Null || !entities.{(component.Buffer ? "HasBuffer" : "HasComponent")}<{name}>(entity)) C3Luau.PushNil(stack);\n");
                if (component.Buffer)
                {
                    code.Append("                else\n                {\n");
                    code.Append($"                    Unity.Entities.DynamicBuffer<{name}> buffer = entities.GetBuffer<{name}>(entity, isReadOnly: true);\n");
                    code.Append("                    C3Luau.CheckStack(stack, 4);\n                    C3Luau.CreateTable(stack, buffer.Length, 0);\n");
                    code.Append("                    for (int index = 0; index < buffer.Length; index++)\n                    {\n");
                    code.Append("                        C3ScriptComponents.Push(stack, buffer[index], entities);\n");
                    code.Append("                        C3Luau.SetIndex(stack, -2, index + 1);\n                    }\n                }\n");
                }
                else code.Append($"                else C3ScriptComponents.Push(stack, entities.GetComponentData<{name}>(entity), entities);\n");
                code.Append("                return 1;\n            });\n");
                if (component.Enableable)
                {
                    string enabled = $"{global}.components.enabled.{component.Name}";
                    code.Append($"            binder.Function(\"{enabled}\", stack =>\n            {{\n");
                    code.Append($"                {entity} entity = Seen(C3ScriptArgument.Number(stack, 1, \"{enabled}\"));\n");
                    code.Append("                Unity.Entities.EntityManager entities = Entities;\n");
                    code.Append($"                if (entity == {entity}.Null || !entities.HasComponent<{name}>(entity)) C3Luau.PushNil(stack);\n");
                    code.Append($"                else C3Luau.PushBoolean(stack, entities.IsComponentEnabled<{name}>(entity) ? 1 : 0);\n");
                    code.Append("                return 1;\n            });\n");
                }
                if (!component.Writable || global != "server") continue;
                string write = $"{global}.components.write.{component.Name}";
                code.Append($"            binder.Function(\"{write}\", stack =>\n            {{\n");
                code.Append($"                double id = C3ScriptArgument.Number(stack, 1, \"{write}\");\n");
                code.Append($"                {entity} entity = Seen(id);\n");
                code.Append("                Unity.Entities.EntityManager entities = Entities;\n");
                code.Append($"                if (entity == {entity}.Null || !entities.HasComponent<{name}>(entity))\n");
                code.Append($"                    throw new C3LuaException($\"{write}: object {{id}} has no {component.Name}.\");\n");
                code.Append($"                {name} value = entities.GetComponentData<{name}>(entity);\n");
                code.Append($"                C3ScriptComponents.Read(stack, 2, ref value, \"{write}\");\n");
                code.Append("                entities.SetComponentData(entity, value);\n                return 0;\n            });\n");
            }
            return code.ToString();
        }

        // C3ScriptComponents: each component's and nested record's Push, and
        // a writable one's Read of the fields given.
        private static string ComponentsCode(List<ScriptComponent> components)
        {
            List<Type> records = ComponentRecords(components).ToList();
            StringBuilder code = new("\n    // The components scripts read (C3ScriptComponent), pushed as their records.\n");
            code.Append("    internal static class C3ScriptComponents\n    {\n");
            foreach (string key in records.SelectMany(ComponentMembers).Select(field => MemberKey(field.Member)).Distinct().OrderBy(key => key, StringComparer.Ordinal))
                code.Append($"        private static readonly IntPtr K_{key} = C3Luau.Key(\"{key}\");\n");
            code.Append("\n        // An entity as its world entity ID, 0 for none.\n");
            code.Append("        private static double Id(Unity.Entities.EntityManager entities, Unity.Entities.Entity entity) =>\n");
            code.Append("            entity != Unity.Entities.Entity.Null && entities.Exists(entity) && entities.HasComponent<C3World.WorldEntityIdentity>(entity)\n");
            code.Append("                ? entities.GetComponentData<C3World.WorldEntityIdentity>(entity).Id.Value\n                : 0;\n");
            foreach (Type record in records)
            {
                (MemberInfo Member, Type Type)[] fields = ComponentMembers(record);
                code.Append($"\n        public static void Push(IntPtr stack, in {Name(record)} value, Unity.Entities.EntityManager entities)\n        {{\n");
                code.Append($"            C3Luau.CheckStack(stack, 8);\n            C3Luau.CreateTable(stack, 0, {fields.Length});\n");
                foreach ((MemberInfo Member, Type Type) field in fields)
                {
                    string value = "value." + field.Member.Name;
                    code.Append("            " + ComponentType(field, false) switch
                    {
                        'b' => $"C3Luau.PushBoolean(stack, {value} ? 1 : 0);",
                        'n' => $"C3Luau.PushNumber(stack, {value});",
                        'e' => $"C3Luau.PushNumber(stack, (double){value});",
                        'p' => $"C3Luau.PushPoint(stack, {value});",
                        'v' => $"C3Luau.PushVector(stack, {value});",
                        'i' => $"C3Luau.PushNumber(stack, Id(entities, {value}));",
                        _ => $"Push(stack, {value}, entities);"
                    } + "\n");
                    code.Append($"            C3Luau.SetField(stack, -2, K_{MemberKey(field.Member)});\n");
                }
                code.Append("        }\n");
            }

            foreach (ScriptComponent component in components.Where(component => component.Writable))
            {
                (MemberInfo Member, Type Type)[] fields = ComponentMembers(component.Type);
                string name = Name(component.Type);
                code.Append($"\n        private static readonly System.Collections.Generic.IReadOnlyList<string> F_{component.Name} = new[] {{ {string.Join(", ", fields.Select(field => $"\"{MemberKey(field.Member)}\""))} }};\n");
                code.Append("\n        // The fields given replace the component's; the rest stay.\n");
                code.Append($"        public static void Read(IntPtr stack, int index, ref {name} value, string call)\n        {{\n");
                code.Append("            if (C3Luau.Type(stack, index) != C3Luau.Table) throw new C3LuaException($\"{call} takes a table of fields.\");\n");
                code.Append($"            C3Luau.CheckStack(stack, 4);\n            C3Luau.CheckFields(stack, index, call, F_{component.Name});\n");
                foreach ((MemberInfo Member, Type Type) field in fields)
                {
                    string target = "value." + field.Member.Name, shown = $"{component.Name}.{MemberKey(field.Member)}";
                    code.Append($"            C3Luau.GetField(stack, index, K_{MemberKey(field.Member)});\n");
                    code.Append("            if (C3Luau.Type(stack, -1) != C3Luau.Nil) " + ComponentType(field, true) switch
                    {
                        'b' => $"{target} = C3Luau.ReadFlag(stack, \"{shown}\");",
                        'p' => $"{target} = C3Luau.ReadPoint(stack, \"{shown}\");",
                        _ => $"{target} = ({Name(field.Type)})C3Luau.ReadNumber(stack, \"{shown}\");"
                    } + "\n");
                    code.Append("            C3Luau.SetTop(stack, -2);\n");
                }
                code.Append("        }\n");
            }
            return code.Append("    }\n").ToString();
        }

        private static string ComponentLuauType((MemberInfo Member, Type Type) field) => ComponentType(field, false) switch
        {
            'b' => "boolean",
            'p' or 'v' => "vector",
            'r' => EnumTable(field.Type),
            'e' => field.Type.IsDefined(typeof(FlagsAttribute), false) ? "number" : EnumTable(field.Type),
            _ => "number"
        };

        // A module's component records, then the writable ones' fields.
        private static void ComponentTypes(StringBuilder luau, List<ScriptComponent> components, string global, List<string> exported)
        {
            List<ScriptComponent> own = ComponentsOf(components, global).ToList();
            foreach (Type record in ComponentRecords(own))
            {
                string name = EnumTable(record);
                exported.Add(name);
                luau.Append($"\nexport type {name} = {{\n");
                foreach ((MemberInfo Member, Type Type) field in ComponentMembers(record)) luau.Append($"   {LuauKey(MemberKey(field.Member))}: {ComponentLuauType(field)},\n");
                luau.Append("}\n");
            }

            foreach (ScriptComponent component in own.Where(component => component.Writable && global == "server"))
            {
                string name = component.Name + "Fields";
                exported.Add(name);
                luau.Append($"\n-- The fields server.components.write.{component.Name} sets; the rest stay.\n");
                luau.Append($"export type {name} = {{\n");
                foreach ((MemberInfo Member, Type Type) field in ComponentMembers(component.Type)) luau.Append($"   {LuauKey(MemberKey(field.Member))}: {ComponentLuauType(field)}?,\n");
                luau.Append("}\n");
            }
        }

        // A module's components table: a read a component, and the writes.
        private static SortedDictionary<string, object>? ComponentTree(List<ScriptComponent> components, string global)
        {
            List<ScriptComponent> own = ComponentsOf(components, global).ToList();
            if (own.Count == 0) return null;
            SortedDictionary<string, object> tree = new(StringComparer.Ordinal);
            foreach (ScriptComponent component in own)
                tree[component.Name] = component.Buffer ? $"(id: number) -> {{ {component.Name} }}?" : $"(id: number) -> {component.Name}?";
            SortedDictionary<string, object> writes = new(StringComparer.Ordinal);
            foreach (ScriptComponent component in own.Where(component => component.Writable && global == "server"))
                writes[component.Name] = $"(id: number, fields: {component.Name}Fields) -> ()";
            if (writes.Count > 0) tree["write"] = writes;
            SortedDictionary<string, object> enabled = new(StringComparer.Ordinal);
            foreach (ScriptComponent component in own.Where(component => component.Enableable))
                enabled[component.Name] = "(id: number) -> boolean?";
            if (enabled.Count > 0) tree["enabled"] = enabled;
            return tree;
        }
    }
}
