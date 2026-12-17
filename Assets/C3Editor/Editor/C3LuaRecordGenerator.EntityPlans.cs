// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;

namespace C3Editor
{
    // Generated columnar readers for [C3ScriptComponent] structs
    // (C3EntityPlanColumns.g.cs) and host-scoped Luau entity-plan modules
    // (@engine/client/entities, @engine/server/entities).
    internal static partial class C3LuaRecordGenerator
    {
        private const string EntityPlanColumnsPath = "Assets/C3Scripting/C3EntityPlanColumns.g.cs";

        private sealed class EntityFieldSpec
        {
            public string EnumName = string.Empty;
            public ScriptComponent Component = null!;
            public string Access = string.Empty;
            public char Kind;
            public Type ValueType = null!;
        }

        private static List<EntityFieldSpec> CollectEntityFields(List<ScriptComponent> components)
        {
            List<EntityFieldSpec> fields = new();
            foreach (ScriptComponent component in components)
            {
                if (component.Buffer) continue;
                Walk(component, component.Type, component.Name, "");
            }
            return fields;

            void Walk(ScriptComponent component, Type type, string prefix, string access)
            {
                foreach ((MemberInfo member, Type memberType) in ComponentMembers(type))
                {
                    char kind = ComponentType((member, memberType), false);
                    string memberAccess = string.IsNullOrEmpty(access) ? member.Name : $"{access}.{member.Name}";
                    string enumPrefix = $"{prefix}_{member.Name}";
                    switch (kind)
                    {
                        case 'r':
                            Walk(component, memberType, enumPrefix, memberAccess);
                            break;
                        case 'p':
                            fields.Add(new EntityFieldSpec
                            {
                                EnumName = enumPrefix + "_X", Component = component, Access = memberAccess + ".x",
                                Kind = 'n', ValueType = typeof(float)
                            });
                            fields.Add(new EntityFieldSpec
                            {
                                EnumName = enumPrefix + "_Z", Component = component, Access = memberAccess + ".y",
                                Kind = 'n', ValueType = typeof(float)
                            });
                            break;
                        case 'v':
                            fields.Add(new EntityFieldSpec
                            {
                                EnumName = enumPrefix + "_X", Component = component, Access = memberAccess + ".x",
                                Kind = 'n', ValueType = typeof(float)
                            });
                            fields.Add(new EntityFieldSpec
                            {
                                EnumName = enumPrefix + "_Y", Component = component, Access = memberAccess + ".y",
                                Kind = 'n', ValueType = typeof(float)
                            });
                            fields.Add(new EntityFieldSpec
                            {
                                EnumName = enumPrefix + "_Z", Component = component, Access = memberAccess + ".z",
                                Kind = 'n', ValueType = typeof(float)
                            });
                            break;
                        default:
                            fields.Add(new EntityFieldSpec
                            {
                                EnumName = enumPrefix, Component = component, Access = memberAccess,
                                Kind = kind, ValueType = memberType
                            });
                            break;
                    }
                }
            }
        }

        private static IEnumerable<(string Path, string Content)> EntityPlanFiles(List<ScriptComponent> components)
        {
            List<EntityFieldSpec> fields = CollectEntityFields(components);
            yield return (EntityPlanColumnsPath, EntityPlanColumnsCode(components, fields));
            yield return (EnginePath + "client/entities.luau", EntityPlanModuleLuau("client", components));
            yield return (EnginePath + "server/entities.luau", EntityPlanModuleLuau("server", components));
        }

        private static string EntityPlanColumnsCode(List<ScriptComponent> components, List<EntityFieldSpec> fields)
        {
            StringBuilder code = new($"// {Header}\n#nullable enable\n");
            code.Append("using C3World;\nusing Unity.Collections;\nusing Unity.Entities;\n\nnamespace C3Scripting\n{\n");

            code.Append("    // Script-readable ECS components for entity plans (@engine/*/entities).\n");
            code.Append("    internal enum C3EntityComponent : short\n    {\n");
            foreach (ScriptComponent component in components)
                code.Append($"        {component.Name},\n");
            code.Append("    }\n\n");

            code.Append("    // Scalar leaf fields of script-readable ECS components for entity plans.\n");
            code.Append("    internal enum C3EntityField : short\n    {\n");
            foreach (EntityFieldSpec field in fields)
                code.Append($"        {field.EnumName},\n");
            code.Append("    }\n\n");

            code.Append("    // Burst-accessible chunk handles and readers for every [C3ScriptComponent].\n");
            code.Append("    internal struct C3EntityPlanFields\n    {\n");
            code.Append($"        public const int ComponentCount = {components.Count};\n");
            code.Append($"        public const int FieldCount = {fields.Count};\n\n");
            code.Append("        [ReadOnly] public ComponentLookup<WorldEntityIdentity> EntityIds;\n");
            foreach (ScriptComponent component in components)
            {
                string typeName = Name(component.Type);
                code.Append(component.Buffer
                    ? $"        [ReadOnly] public BufferTypeHandle<{typeName}> B_{component.Name};\n"
                    : $"        [ReadOnly] public ComponentTypeHandle<{typeName}> C_{component.Name};\n");
            }

            code.Append("\n        public static C3EntityPlanFields Create(EntityManager entities, ComponentLookup<WorldEntityIdentity> entityIds) => new C3EntityPlanFields\n        {\n");
            code.Append("            EntityIds = entityIds,\n");
            foreach (ScriptComponent component in components)
            {
                string typeName = Name(component.Type);
                code.Append(component.Buffer
                    ? $"            B_{component.Name} = entities.GetBufferTypeHandle<{typeName}>(true),\n"
                    : $"            C_{component.Name} = entities.GetComponentTypeHandle<{typeName}>(true),\n");
            }
            code.Append("        };\n\n");

            code.Append("        public static bool IsEnableable(C3EntityComponent component) => component switch\n        {\n");
            foreach (ScriptComponent component in components.Where(c => c.Enableable && !c.Buffer))
                code.Append($"            C3EntityComponent.{component.Name} => true,\n");
            code.Append("            _ => false\n        };\n\n");

            code.Append("        public static bool IsBuffer(C3EntityComponent component) => component switch\n        {\n");
            foreach (ScriptComponent component in components.Where(c => c.Buffer))
                code.Append($"            C3EntityComponent.{component.Name} => true,\n");
            code.Append("            _ => false\n        };\n\n");

            code.Append("        private static void Fill(NativeArray<double> into, int count, double value)\n        {\n");
            code.Append("            for (int index = 0; index < count; index++) into[index] = value;\n        }\n\n");

            code.Append("        public void HasComponent(C3EntityComponent component, in ArchetypeChunk chunk, NativeArray<double> into)\n        {\n");
            code.Append("            bool present = component switch\n            {\n");
            foreach (ScriptComponent component in components)
            {
                string handle = (component.Buffer ? "B_" : "C_") + component.Name;
                code.Append($"                C3EntityComponent.{component.Name} => chunk.Has(ref {handle}),\n");
            }
            code.Append("                _ => false\n            };\n");
            code.Append("            Fill(into, chunk.Count, present ? 1 : 0);\n        }\n\n");

            code.Append("        public void EnabledComponent(C3EntityComponent component, in ArchetypeChunk chunk, NativeArray<double> into)\n        {\n");
            code.Append("            int count = chunk.Count;\n");
            code.Append("            switch (component)\n            {\n");
            foreach (ScriptComponent component in components.Where(c => c.Enableable && !c.Buffer))
            {
                string handle = "C_" + component.Name;
                code.Append($"                case C3EntityComponent.{component.Name}:\n");
                code.Append($"                    if (!chunk.Has(ref {handle})) {{ Fill(into, count, 0); return; }}\n");
                code.Append($"                    {{ EnabledMask mask = chunk.GetEnabledMask(ref {handle}); for (int i = 0; i < count; i++) into[i] = mask[i] ? 1 : 0; return; }}\n");
            }
            code.Append("                default:\n                    Fill(into, count, 0);\n                    return;\n            }\n        }\n\n");

            code.Append("        public void BufferCount(C3EntityComponent component, in ArchetypeChunk chunk, NativeArray<double> into)\n        {\n");
            code.Append("            int count = chunk.Count;\n");
            code.Append("            switch (component)\n            {\n");
            foreach (ScriptComponent component in components.Where(c => c.Buffer))
            {
                string handle = "B_" + component.Name;
                code.Append($"                case C3EntityComponent.{component.Name}:\n");
                code.Append($"                    if (!chunk.Has(ref {handle})) {{ Fill(into, count, 0); return; }}\n");
                code.Append($"                    {{ var buffers = chunk.GetBufferAccessor(ref {handle}); for (int i = 0; i < count; i++) into[i] = buffers[i].Length; return; }}\n");
            }
            code.Append("                default:\n                    Fill(into, count, 0);\n                    return;\n            }\n        }\n\n");

            code.Append("        public void LoadField(C3EntityField field, in ArchetypeChunk chunk, NativeArray<double> into)\n        {\n");
            code.Append("            int count = chunk.Count;\n");
            code.Append("            switch (field)\n            {\n");
            foreach (IGrouping<ScriptComponent, EntityFieldSpec> group in fields.GroupBy(f => f.Component))
            {
                string handle = "C_" + group.Key.Name;
                foreach (EntityFieldSpec field in group)
                {
                    code.Append($"                case C3EntityField.{field.EnumName}:\n                {{\n");
                    code.Append($"                    var data = chunk.GetNativeArray(ref {handle});\n");
                    code.Append("                    if (!data.IsCreated) { Fill(into, count, 0); return; }\n");
                    string expr = $"data[i].{field.Access}";
                    string read = field.Kind switch
                    {
                        'b' => $"{expr} ? 1 : 0",
                        'e' => $"(double){expr}",
                        'i' => $"({expr} != Entity.Null && EntityIds.HasComponent({expr}) ? EntityIds[{expr}].Id.Value : 0)",
                        _ => $"(double){expr}"
                    };
                    code.Append($"                    for (int i = 0; i < count; i++) into[i] = {read};\n");
                    code.Append("                    return;\n                }\n");
                }
            }
            code.Append("                default:\n                    Fill(into, count, 0);\n                    return;\n            }\n        }\n");
            code.Append("    }\n}\n");
            return code.ToString();
        }

        private static string EntityPlanModuleLuau(string module, List<ScriptComponent> components)
        {
            List<ScriptComponent> own = ComponentsOf(components, module).ToList();
            bool isClient = module == "client";
            StringBuilder luau = new($"--!strict\n-- {Header}\n");
            luau.Append($"-- {(isClient ? "Client" : "Server")} entity plans: typed columnar queries over\n");
            luau.Append($"-- computed entity columns and {(isClient ? "client" : "server")}-readable [C3ScriptComponent] ECS fields.\n\n");
            luau.Append($"local host = require \"@engine/{module}\"\n");
            luau.Append($"local types = require \"@engine/{module}/type\"\n");
            luau.Append("local plans = require \"@lib/entity_plans\"\n\n");
            luau.Append("export type Expr<T> = plans.Expr<T>\n");
            luau.Append("export type Component = plans.Component\n");
            luau.Append("export type EnableableComponent = plans.EnableableComponent\n");
            luau.Append("export type BufferComponent = plans.BufferComponent\n");
            luau.Append("export type Compiled = plans.Compiled\n");
            luau.Append("export type Group = plans.Group\n");
            luau.Append("export type Grouped = plans.Grouped\n");
            luau.Append("export type Plan = plans.Plan<types.Set>\n\n");

            // Emit field table types for every component exposed on this host.
            void EmitRecordFieldType(string typeName, Type record, string? marker)
            {
                luau.Append($"export type {typeName} = ");
                if (marker != null) luau.Append($"{marker} & ");
                luau.Append("{\n");
                foreach ((MemberInfo member, Type memberType) in ComponentMembers(record))
                {
                    char kind = ComponentType((member, memberType), false);
                    string key = LuauKey(MemberKey(member));
                    string fieldType = kind switch
                    {
                        'b' => "Expr<boolean>",
                        'n' => "Expr<number>",
                        'i' => "Expr<number>",
                        'e' => memberType.IsDefined(typeof(FlagsAttribute), false) ? "Expr<number>" : $"Expr<types.{EnumTable(memberType)}>",
                        'p' => "{ x: Expr<number>, z: Expr<number> }",
                        'v' => "{ x: Expr<number>, y: Expr<number>, z: Expr<number> }",
                        'r' => $"{EnumTable(memberType)}Expr",
                        _ => "Expr<number>"
                    };
                    luau.Append($"   {key}: {fieldType},\n");
                }
                luau.Append("}\n\n");
            }

            // Nested struct Expr types first.
            foreach (Type nested in own.Where(c => !c.Buffer).SelectMany(c => Nested(c.Type)).Distinct())
                EmitRecordFieldType($"{EnumTable(nested)}Expr", nested, null);

            foreach (ScriptComponent component in own)
            {
                if (component.Buffer) continue;
                string marker = component.Enableable ? "EnableableComponent" : "Component";
                EmitRecordFieldType($"{component.Name}Expr", component.Type, marker);
            }

            // Entity type: computed columns + all host-visible ECS components.
            luau.Append("export type Entity = {\n");
            luau.Append("   id: Expr<number>,\n");
            luau.Append("   slot: Expr<number>,\n");
            luau.Append("   definition: Expr<number>,\n");
            luau.Append("   position: { x: Expr<number>, z: Expr<number> },\n");
            luau.Append("   usage: Expr<types.ObjectUsage>,\n");
            luau.Append("   medium: Expr<types.ObjectMedium>,\n");
            luau.Append("   movement: Expr<types.GameplayMovementClassification>,\n");
            luau.Append("   capabilities: Expr<number>,\n");
            luau.Append("   activity: Expr<types.UnitActivityKind>,\n");
            luau.Append("   squad: Expr<number>,\n");
            luau.Append("   own: Expr<boolean>,\n");
            if (isClient)
            {
                luau.Append("   group: Expr<types.SelectionGroup>,\n");
                luau.Append("   on_screen: Expr<boolean>,\n");
            }
            luau.Append("   pickable: Expr<boolean>,\n");
            luau.Append("   queue: Expr<number>,\n");
            luau.Append("   producing: Expr<number>,\n");
            luau.Append("   progress: Expr<number>,\n");
            luau.Append("   collides: Expr<boolean>,\n");
            luau.Append("   free_leader: Expr<boolean>,\n");
            luau.Append("   troop: Expr<boolean>,\n");
            luau.Append("   roster: Expr<number>,\n");
            foreach (ScriptComponent component in own)
            {
                string type = component.Buffer ? "BufferComponent" : $"{component.Name}Expr";
                luau.Append($"   {component.Name}: {type},\n");
            }
            luau.Append("}\n\n");
            luau.Append("local engine = host.entities\n");
            luau.Append("local ops = host.enums.EntityOp\n");
            luau.Append("local cols = host.enums.EntityColumn\n");
            luau.Append("local comps = host.enums.EntityComponent\n");
            luau.Append("local flds = host.enums.EntityField\n");
            luau.Append("local builder = plans.create({\n");
            luau.Append("   ops = ops,\n");
            luau.Append("   compile = engine.compile,\n");
            luau.Append("   count = engine.count,\n");
            luau.Append("   ids = engine.ids,\n");
            luau.Append("   nearest = engine.nearest,\n");
            luau.Append("   groups = engine.groups,\n");
            luau.Append("   set = engine.set,\n");
            luau.Append("})\n\n");

            void EmitRecordRuntime(Type record, string prefix, int indent)
            {
                string pad = new(' ', indent * 3);
                foreach ((MemberInfo member, Type memberType) in ComponentMembers(record))
                {
                    char kind = ComponentType((member, memberType), false);
                    string key = LuauKey(MemberKey(member));
                    string enumPrefix = $"{prefix}_{member.Name}";
                    switch (kind)
                    {
                        case 'r':
                            luau.Append($"{pad}{key} = table.freeze({{\n");
                            EmitRecordRuntime(memberType, enumPrefix, indent + 1);
                            luau.Append($"{pad}}}),\n");
                            break;
                        case 'p':
                            luau.Append($"{pad}{key} = table.freeze({{ x = builder.field(flds.{enumPrefix}_X, subject), z = builder.field(flds.{enumPrefix}_Z, subject) }}),\n");
                            break;
                        case 'v':
                            luau.Append($"{pad}{key} = table.freeze({{ x = builder.field(flds.{enumPrefix}_X, subject), y = builder.field(flds.{enumPrefix}_Y, subject), z = builder.field(flds.{enumPrefix}_Z, subject) }}),\n");
                            break;
                        default:
                            luau.Append($"{pad}{key} = builder.field(flds.{enumPrefix}, subject),\n");
                            break;
                    }
                }
            }

            luau.Append("local function buildEntity(subject: boolean): Entity\n");
            luau.Append("   return table.freeze({\n");
            luau.Append("      id = builder.column(cols.Id, subject),\n");
            luau.Append("      slot = builder.column(cols.Slot, subject),\n");
            luau.Append("      definition = builder.column(cols.Definition, subject),\n");
            luau.Append("      position = table.freeze({ x = builder.column(cols.X, subject), z = builder.column(cols.Z, subject) }),\n");
            luau.Append("      usage = builder.column(cols.Usage, subject),\n");
            luau.Append("      medium = builder.column(cols.Medium, subject),\n");
            luau.Append("      movement = builder.column(cols.Movement, subject),\n");
            luau.Append("      capabilities = builder.column(cols.Capabilities, subject),\n");
            luau.Append("      activity = builder.column(cols.Activity, subject),\n");
            luau.Append("      squad = builder.column(cols.Squad, subject),\n");
            luau.Append("      own = builder.column(cols.Own, subject),\n");
            if (isClient)
            {
                luau.Append("      group = builder.column(cols.Group, subject),\n");
                luau.Append("      on_screen = builder.column(cols.OnScreen, subject),\n");
            }
            luau.Append("      pickable = builder.column(cols.Pickable, subject),\n");
            luau.Append("      queue = builder.column(cols.Queue, subject),\n");
            luau.Append("      producing = builder.column(cols.Producing, subject),\n");
            luau.Append("      progress = builder.column(cols.Progress, subject),\n");
            luau.Append("      collides = builder.column(cols.Collides, subject),\n");
            luau.Append("      free_leader = builder.column(cols.FreeLeader, subject),\n");
            luau.Append("      troop = builder.column(cols.Troop, subject),\n");
            luau.Append("      roster = builder.column(cols.Roster, subject),\n");
            foreach (ScriptComponent component in own)
            {
                if (component.Buffer)
                {
                    luau.Append($"      {component.Name} = builder.component(comps.{component.Name}, subject, {{}}),\n");
                }
                else
                {
                    luau.Append($"      {component.Name} = builder.component(comps.{component.Name}, subject, {{\n");
                    EmitRecordRuntime(component.Type, component.Name, 3);
                    luau.Append("      }),\n");
                }
            }
            luau.Append("   }) :: any\nend\n\n");

            luau.Append("local entity: Entity = buildEntity(false)\n");
            luau.Append("local subject: Entity = buildEntity(true)\n\n");

            luau.Append("local entities = {}\nentities.expr = plans.expr\nentities.entity = entity\nentities.subject = subject\n\n");
            if (isClient)
            {
                luau.Append("-- Every living entity the player sees: its own, and what its fog shows.\n");
                luau.Append("local function seen(): Plan\n   return builder.plan()\nend\n\n");
                luau.Append("entities.seen = seen\n\n");
                luau.Append("-- The set's members the player sees, alone: a run touches only them.\n");
                luau.Append("function entities.from(set: types.Set): Plan\n   return seen():within(set)\nend\n\n");
                luau.Append("-- The player's selection, alone: a run touches only its members.\n");
                luau.Append("function entities.selection(): Plan\n   return builder.plan(nil, true)\nend\n\n");
            }
            else
            {
                luau.Append("-- Every living entity the slot's side sees now: the slot's own, and what its\n");
                luau.Append("-- fog group's sight shows, as a bot of the slot sees it.\n");
                luau.Append("function entities.side(slot: number): Plan\n   return builder.plan(slot)\nend\n\n");
                luau.Append("-- Every living owned entity in the authoritative world, regardless of fog.\n");
                luau.Append("local function all(): Plan\n   return builder.plan()\nend\n\n");
                luau.Append("entities.all = all\n\n");
                luau.Append("-- The set's members alone, regardless of fog: a run touches only them.\n");
                luau.Append("function entities.from(set: types.Set): Plan\n   return all():within(set)\nend\n\n");
            }
            luau.Append("return table.freeze(entities)\n");
            return luau.ToString();
        }
    }
}
