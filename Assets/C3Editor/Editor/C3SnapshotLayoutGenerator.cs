// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using C3World;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using UnityEditor;

namespace C3Editor
{
    // Writes C3SnapshotLayouts.g.cs: the field layout of every type
    // C3WorldSnapshotTypes saves and every section row struct, at the
    // current snapshot file version.
    // Batch: -executeMethod C3Editor.C3SnapshotLayoutGenerator.Generate -quit.
    internal static class C3SnapshotLayoutGenerator
    {
        private const string OutputPath = "Assets/C3World/Common/C3SnapshotLayouts.g.cs";

        [MenuItem("C3/Snapshot/Regenerate Layouts")]
        public static void Generate()
        {
            File.WriteAllText(OutputPath, Source(Current()));
            AssetDatabase.ImportAsset(OutputPath);
            File.WriteAllText(C3LayoutDocs.SavedPath, C3LayoutDocs.SavedSource());
        }

        // The layouts the code declares now, by storage id: the saved and
        // legacy component types, and the section row structs; throws on one
        // a snapshot cannot store field by field.
        public static Dictionary<string, C3SnapshotLayout> Current()
        {
            TypeManager.Initialize();
            Dictionary<string, TypeManager.TypeInfo> infos = new(StringComparer.Ordinal);
            foreach (TypeManager.TypeInfo info in TypeManager.AllTypes)
            {
                if (info.Type != null) infos[info.Type.FullName!] = info;
            }

            Dictionary<string, C3SnapshotLayout> layouts = new(StringComparer.Ordinal);
            List<string> errors = new();
            foreach ((string id, string name) in C3WorldSnapshotTypes.Production.SavedTypes)
            {
                if (!infos.TryGetValue(name, out TypeManager.TypeInfo info))
                {
                    errors.Add($"{name}: no such component type");
                    continue;
                }

                if (Layout(info, errors) is { } layout) layouts.Add(id, layout);
            }

            foreach ((string id, Type type) in RowTypes())
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-z0-9]+(-[a-z0-9]+)*$"))
                    errors.Add($"{type.FullName}: the storage id {id} is not lowercase words joined by dashes");
                else if (layouts.ContainsKey(id)) errors.Add($"{type.FullName}: the storage id {id} is taken");
                else layouts.Add(id, RowLayout(type, errors));
            }

            if (errors.Count > 0)
            {
                throw new InvalidOperationException(
                    "Saved types a snapshot cannot store field by field; move them to Rebuilt or a section " +
                    "(C3WorldSnapshotTypes):\n" + string.Join("\n", errors));
            }

            return layouts;
        }

        // The structs sections store as table rows ([C3SnapshotRow]).
        internal static IEnumerable<(string Id, Type Type)> RowTypes() =>
            TypeCache.GetTypesWithAttribute<C3SnapshotRowAttribute>()
                .Select(type => (type.GetCustomAttribute<C3SnapshotRowAttribute>()!.Id, type))
                .OrderBy(row => row.Item1, StringComparer.Ordinal);

        private static C3SnapshotLayout RowLayout(Type type, List<string> errors)
        {
            List<C3SnapshotField> fields = new();
            if (!type.IsValueType || !UnsafeUtility.IsUnmanaged(type))
                errors.Add($"{type.FullName}: a snapshot row is an unmanaged struct");
            else Walk(type, string.Empty, 0, fields, errors, type.FullName!);
            Distinct(fields, errors, type.FullName!);
            return new C3SnapshotLayout(false, false, fields.ToArray());
        }

        // One component type's layout, as a saved or legacy type stores it.
        public static C3SnapshotLayout Layout(Type type)
        {
            TypeManager.Initialize();
            List<string> errors = new();
            C3SnapshotLayout? layout = Layout(TypeManager.GetTypeInfo(TypeManager.GetTypeIndex(type)), errors);
            return layout != null && errors.Count == 0
                ? layout
                : throw new InvalidOperationException(string.Join("\n", errors));
        }

        // Why a stored file (the golden replay's checkpoint) would not load
        // in this build, or a legacy type does not belong: empty when every
        // id it stores is still here and changed only by added, removed,
        // renamed or widened fields (an incompatible change takes a new id and
        // leaves the old one to a legacy type).
        public static List<string> Problems(
            IReadOnlyDictionary<string, (string Name, C3SnapshotFieldKind Kind, int Count)[]> stored,
            IReadOnlyDictionary<string, C3SnapshotLayout> current, IReadOnlyList<C3SnapshotLegacyType> legacies)
        {
            List<string> problems = new();
            foreach (C3SnapshotLegacyType legacy in legacies)
            {
                if (!typeof(ISystem).IsAssignableFrom(legacy.Migration) ||
                    legacy.Migration.GetCustomAttribute<DisableAutoCreationAttribute>() == null)
                {
                    problems.Add($"{legacy.Migration.FullName} is no [DisableAutoCreation] ISystem.");
                }
            }

            foreach (var (id, fields) in stored)
            {
                if (!current.TryGetValue(id, out C3SnapshotLayout now))
                {
                    problems.Add($"Stored files hold {id}, which this build drops; keep it as a legacy type.");
                }
                else if (C3SnapshotTables.FileLayout(now, fields).NeedsConversionTo(now))
                {
                    problems.Add($"{id} changed incompatibly since the stored file; give the new type a new " +
                        "storage id and register its old class as the legacy type of this one.");
                }
            }

            return problems;
        }

        private static C3SnapshotLayout? Layout(TypeManager.TypeInfo info, List<string> errors)
        {
            string name = info.Type.FullName!;
            bool buffer = info.Category == TypeManager.TypeCategory.BufferData;
            if (!buffer && info.Category != TypeManager.TypeCategory.ComponentData || info.Type.IsClass)
            {
                errors.Add($"{name}: not an unmanaged component or buffer");
                return null;
            }

            List<C3SnapshotField> fields = new();
            if (IndexKind(info.Type) is { } own) fields.Add(new C3SnapshotField("Value", 0, own, 1));
            else if (!info.IsZeroSized) Walk(info.Type, string.Empty, 0, fields, errors, name);
            Distinct(fields, errors, name);
            // Overlapping fields (an explicit layout) would save the same bytes twice.
            for (int index = 1; index < fields.Count; index++)
            {
                C3SnapshotField previous = fields[index - 1];
                if (previous.Offset + Size(previous.Kind) * previous.Count > fields[index].Offset)
                    errors.Add($"{name}.{fields[index].Name}: overlaps {previous.Name}");
            }

            return new C3SnapshotLayout(buffer, TypeManager.IsEnableable(info.TypeIndex), fields.ToArray());
        }

        // A stored name another field has would read that field's values.
        private static void Distinct(List<C3SnapshotField> fields, List<string> errors, string owner)
        {
            foreach (IGrouping<string, C3SnapshotField> same in fields.GroupBy(field => field.Name).Where(group => group.Count() > 1))
                errors.Add($"{owner}.{same.Key}: two fields store this name");
        }

        private static void Walk(Type type, string prefix, int origin, List<C3SnapshotField> fields,
            List<string> errors, string owner)
        {
            var members = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Select(field => (Field: field, Offset: origin + UnsafeUtility.GetFieldOffset(field)))
                .OrderBy(member => member.Offset);
            foreach (var (field, offset) in members)
            {
                string name = prefix + (field.GetCustomAttribute<C3Catalogs.C3StoredNameAttribute>()?.Name ??
                    Clean(field.Name));
                Type fieldType = field.FieldType;
                double? declared = field.GetCustomAttribute<C3Catalogs.C3StoredDefaultAttribute>()?.Value;
                if (declared != null && Kind(fieldType) == null)
                    errors.Add($"{owner}.{name}: a stored default is for a number");
                if (field.GetCustomAttribute<FixedBufferAttribute>() is { } buffer)
                {
                    if (Kind(buffer.ElementType) is { } element)
                        fields.Add(new C3SnapshotField(name, offset, element, buffer.Length));
                    else errors.Add($"{owner}.{name}: fixed buffer of {buffer.ElementType}");
                }
                else if (fieldType.Namespace == "Unity.Collections" && fieldType.IsGenericType &&
                         fieldType.Name.StartsWith("FixedList", StringComparison.Ordinal) &&
                         References(fieldType.GetGenericArguments()[0]))
                {
                    // A fixed list is one run of bytes, which neither the
                    // entity remap nor the catalog check reads into.
                    errors.Add($"{owner}.{name}: a fixed list of entities or catalog indices; make it a buffer");
                }
                else if (fieldType.Namespace == "Unity.Collections" &&
                         fieldType.Name.StartsWith("FixedString", StringComparison.Ordinal))
                {
                    // A saved type names original identifiers by match catalog
                    // number (C3NationUnitIndex, C3ResearchIndex,
                    // C3NationIndex), never by SID.
                    errors.Add($"{owner}.{name}: a fixed string; name the identifier by its match catalog index");
                }
                else if (fieldType.Namespace == "Unity.Collections" &&
                         fieldType.Name.StartsWith("FixedBytes", StringComparison.Ordinal))
                {
                    // A fixed list's bytes are one run, not a field per byte.
                    fields.Add(new C3SnapshotField(name, offset, C3SnapshotFieldKind.U8,
                        UnsafeUtility.SizeOf(fieldType)));
                }
                else if (IndexKind(fieldType) is { } index)
                {
                    fields.Add(new C3SnapshotField(name, offset, index, 1));
                }
                else if (fieldType == typeof(Entity))
                {
                    fields.Add(new C3SnapshotField(name, offset, C3SnapshotFieldKind.Entity, 1));
                }
                else if (Kind(fieldType) is { } kind)
                {
                    fields.Add(new C3SnapshotField(name, offset, kind, 1, EnumId(fieldType), declared ?? 0));
                }
                else if (fieldType.IsValueType && !fieldType.IsPrimitive && !fieldType.IsPointer)
                {
                    Walk(fieldType, name + ".", offset, fields, errors, owner);
                }
                else
                {
                    errors.Add($"{owner}.{name}: {fieldType} is no primitive, enum, Entity or plain struct");
                }
            }
        }

        // Whether a value of the type holds an entity or a catalog index.
        private static bool References(Type type) =>
            type == typeof(Entity) || IndexKind(type) != null ||
            type.IsValueType && !type.IsPrimitive && !type.IsEnum &&
            type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(field => References(field.FieldType));

        private static C3SnapshotFieldKind? IndexKind(Type type) =>
            type == typeof(C3Gameplay.C3NationUnitIndex) ? C3SnapshotFieldKind.Definition
            : type == typeof(C3Gameplay.C3ResearchIndex) ? C3SnapshotFieldKind.Research
            : type == typeof(C3Gameplay.C3NationIndex) ? C3SnapshotFieldKind.Country
            : type == typeof(C3SnapshotText) ? C3SnapshotFieldKind.Text
            : null;

        private static C3SnapshotFieldKind? Kind(Type type)
        {
            if (type.IsEnum) type = Enum.GetUnderlyingType(type);
            return Type.GetTypeCode(type) switch
            {
                TypeCode.Boolean or TypeCode.Byte => C3SnapshotFieldKind.U8,
                TypeCode.SByte => C3SnapshotFieldKind.I8,
                TypeCode.UInt16 or TypeCode.Char => C3SnapshotFieldKind.U16,
                TypeCode.Int16 => C3SnapshotFieldKind.I16,
                TypeCode.UInt32 => C3SnapshotFieldKind.U32,
                TypeCode.Int32 => C3SnapshotFieldKind.I32,
                TypeCode.UInt64 => C3SnapshotFieldKind.U64,
                TypeCode.Int64 => C3SnapshotFieldKind.I64,
                TypeCode.Single => C3SnapshotFieldKind.F32,
                TypeCode.Double => C3SnapshotFieldKind.F64,
                _ => null
            };
        }

        // An enum files store by member name; a [Flags] set by each bit's.
        internal static string? EnumId(Type type) => type.IsEnum ? type.FullName : null;

        // Every enum the layouts name, by id, as this build numbers it.
        internal static SortedDictionary<string, C3EnumTable> Enums(IEnumerable<string?> ids)
        {
            Dictionary<string, Type> byName = new(StringComparer.Ordinal);
            foreach (Type type in TypeCache.GetTypesDerivedFrom<Enum>())
                if (type.FullName != null) byName.TryAdd(type.FullName, type);
            SortedDictionary<string, C3EnumTable> tables = new(StringComparer.Ordinal);
            foreach (string? id in ids)
            {
                if (id == null || tables.ContainsKey(id)) continue;
                List<(string, long)> members = new();
                List<(string, string)> replaced = new();
                foreach (FieldInfo member in byName[id].GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    C3Catalogs.C3StoredNameAttribute? stored = member.GetCustomAttribute<C3Catalogs.C3StoredNameAttribute>();
                    string name = stored?.Name ?? member.Name;
                    members.Add((name, Convert.ToInt64(member.GetRawConstantValue(), CultureInfo.InvariantCulture)));
                    foreach (string removed in stored?.Replaces ?? Array.Empty<string>()) replaced.Add((removed, name));
                }

                tables.Add(id, new C3EnumTable(members.ToArray(), replaced.ToArray(),
                    byName[id].GetCustomAttribute<FlagsAttribute>() != null));
            }

            return tables;
        }

        internal static void AppendEnums(StringBuilder text, SortedDictionary<string, C3EnumTable> tables)
        {
            text.Append("        // Every enum the layouts name, by id: its members by stored name.\n");
            text.Append("        public static readonly IReadOnlyDictionary<string, C3EnumTable> Enums =\n");
            text.Append("            new Dictionary<string, C3EnumTable>(StringComparer.Ordinal)\n            {\n");
            int index = 0;
            foreach ((string id, C3EnumTable table) in tables)
            {
                text.Append("                [\"").Append(id).Append("\"] = new(new (string, long)[] { ")
                    .Append(string.Join(", ", table.Members.Select(member =>
                        $"(\"{member.Name}\", {member.Value.ToString(CultureInfo.InvariantCulture)})")))
                    .Append(" }");
                if (table.Replaced.Length != 0 || table.Flags)
                {
                    text.Append(", new (string, string)[] { ")
                        .Append(string.Join(", ", table.Replaced.Select(pair => $"(\"{pair.Removed}\", \"{pair.Member}\")")))
                        .Append(" }");
                    if (table.Flags) text.Append(", true");
                }

                text.Append(')').Append(++index < tables.Count ? ",\n" : "\n");
            }

            text.Append("            };\n");
        }

        // In memory: an Entity is its index and version.
        private static int Size(C3SnapshotFieldKind kind) => kind switch
        {
            C3SnapshotFieldKind.U8 or C3SnapshotFieldKind.I8 => 1,
            C3SnapshotFieldKind.U16 or C3SnapshotFieldKind.I16 => 2,
            C3SnapshotFieldKind.U32 or C3SnapshotFieldKind.I32 or C3SnapshotFieldKind.F32 or
                C3SnapshotFieldKind.Definition or C3SnapshotFieldKind.Research or C3SnapshotFieldKind.Country or
                C3SnapshotFieldKind.Text => 4,
            _ => 8
        };

        // An auto-property's backing field reads as the property.
        private static string Clean(string name) =>
            name.StartsWith("<", StringComparison.Ordinal) && name.IndexOf('>') is var end and > 1
                ? name.Substring(1, end - 1)
                : name;

        private static string Source(IReadOnlyDictionary<string, C3SnapshotLayout> layouts)
        {
            Dictionary<string, string> rows = new(StringComparer.Ordinal);
            foreach ((string id, Type type) in RowTypes()) rows.TryAdd(id, type.FullName!);
            StringBuilder text = new();
            text.Append("// Generated by C3/Snapshot/Regenerate Layouts (C3SnapshotLayoutGenerator); do not edit.\n");
            text.Append("using System;\nusing System.Collections.Generic;\nusing static C3World.C3SnapshotFieldKind;\n\n");
            text.Append("namespace C3World\n{\n    internal static class C3SnapshotLayouts\n    {\n");
            text.Append("        // Every saved type's layout by storage id.\n");
            text.Append("        public static readonly IReadOnlyDictionary<string, C3SnapshotLayout> Current =\n");
            text.Append("            new Dictionary<string, C3SnapshotLayout>(StringComparer.Ordinal)\n            {\n");
            bool firstType = true;
            foreach (var (id, layout) in layouts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!firstType) text.Append(",\n");
                firstType = false;
                if ((C3WorldSnapshotTypes.Production.TypeOf(id) ?? rows.GetValueOrDefault(id)) is { } type)
                    text.Append("                // ").Append(type).Append('\n');
                text.Append("                [\"").Append(id).Append("\"] = new(")
                    .Append(layout.Buffer ? "true" : "false").Append(", ")
                    .Append(layout.Enableable ? "true" : "false").Append(", new C3SnapshotField[]\n");
                text.Append("                {\n");
                for (int index = 0; index < layout.Fields.Length; index++)
                {
                    C3SnapshotField field = layout.Fields[index];
                    text.Append("                    new(\"").Append(field.Name).Append("\", ")
                        .Append(field.Offset.ToString(CultureInfo.InvariantCulture)).Append(", ")
                        .Append(field.Kind).Append(", ")
                        .Append(field.Count.ToString(CultureInfo.InvariantCulture))
                        .Append(field.Enum == null ? "" : ", \"" + field.Enum + "\"")
                        .Append(field.Default == 0 ? "" : ", defaultValue: " + field.Default.ToString("R", CultureInfo.InvariantCulture))
                        .Append(')')
                        .Append(index + 1 < layout.Fields.Length ? ",\n" : "\n");
                }

                text.Append("                })");
            }

            text.Append("\n            };\n\n");
            AppendEnums(text, Enums(layouts.Values
                .SelectMany(layout => layout.Fields).Select(field => field.Enum)));
            text.Append("    }\n}\n");
            return text.ToString();
        }
    }
}
