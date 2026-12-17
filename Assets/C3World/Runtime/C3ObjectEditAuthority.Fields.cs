// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // The Inspector's edits of a component's plain field, a number, a bool
    // or an enum, found through reflection by its path ("/Field/Nested"): in
    // place, undone by the values it replaced, as the state edits are. The
    // replicas see it through the object's replication marks, all set.
    internal sealed partial class C3ObjectEditAuthority
    {
        // What makes an object what it is: not set field by field.
        // Enumerable.Contains keeps the set's lookup.
        internal static readonly IReadOnlyCollection<Type> FixedComponents = new HashSet<Type>
        {
            typeof(WorldEntityIdentity), typeof(WorldEntityType), typeof(WorldContentReference), typeof(WorldEntityOwner),
            typeof(C3NationUnitIndex)
        };

        public C3ObjectEditReply SetFields(EntityManager entities, ulong[] ids, Type component, string path, string value)
        {
            entities.CompleteAllTrackedJobs();
            joinable = null;
            var replaced = SetFields(entities, ids.Select(id => (id, component, path, value)).ToArray());
            if (replaced.Length == 0) return Reply(false, Array.Empty<ulong>(), history);
            Push(new Entry(Nothing, Array.Empty<ulong>(), ids, ids, fields: replaced));
            return Reply(true, ids, history);
        }

        // Sets each object's field to its value; returns the values those it changed had.
        private static (ulong Id, Type Component, string Path, string Value)[] SetFields(EntityManager entities,
            IReadOnlyList<(ulong Id, Type Component, string Path, string Value)> fields)
        {
            if (fields.Count == 0) return Array.Empty<(ulong, Type, string, string)>();
            Dictionary<ulong, Entity> found = Find(entities, fields.Select(field => field.Id));
            var before = new List<(ulong, Type, string, string)>();
            foreach ((ulong id, Type component, string path, string value) in fields)
            {
                if (!found.TryGetValue(id, out Entity entity) || FixedComponents.Contains(component) ||
                    !entities.HasComponent(entity, ComponentType.ReadWrite(component)) ||
                    LeafOf(component, path) is not { } leaf || Parse(leaf, value) is not { } parsed) continue;
                object box = Generic(nameof(EntityManager.GetComponentData), component, 1).Invoke(entities, new object[] { entity });
                string[] names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                string old = Text(At(box, names));
                if (old == Text(parsed)) continue;
                // A gate opens and closes as its buttons do: its door cells follow.
                if (component == typeof(C3Gate))
                {
                    C3WallAuthority.SetGateOpen(entities, entity, (bool)parsed, 0);
                    before.Add((id, component, path, old));
                    continue;
                }
                With(box, names, 0, parsed);
                Generic(nameof(EntityManager.SetComponentData), component, 2).Invoke(entities, new[] { entity, box });
                using (NativeArray<ComponentType> types = entities.GetComponentTypes(entity))
                    foreach (ComponentType type in types)
                        if (type.IsEnableable && TypeManager.GetType(type.TypeIndex)?.Name.EndsWith("Replication") == true)
                            entities.SetComponentEnabled(entity, type, true);
                before.Add((id, component, path, old));
            }
            return before.ToArray();
        }

        // The server's component types on the object with this id.
        internal static HashSet<Type> ComponentsOf(EntityManager entities, ulong id)
        {
            var types = new HashSet<Type>();
            if (!Find(entities, new[] { id }).TryGetValue(id, out Entity entity)) return types;
            using NativeArray<ComponentType> all = entities.GetComponentTypes(entity);
            foreach (ComponentType type in all)
                if (TypeManager.GetType(type.TypeIndex) is { } managed) types.Add(managed);
            return types;
        }

        // The type at the path when the Inspector edits it: a number, a bool or an enum.
        internal static Type? LeafOf(Type component, string path)
        {
            Type type = component;
            foreach (string name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (FieldOf(type, name) is { } field) type = field.FieldType;
                else return null;
            return type.IsEnum || type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr) && type != typeof(char)
                ? type : null;
        }

        private static Dictionary<ulong, Entity> Find(EntityManager entities, IEnumerable<ulong> ids)
        {
            var wanted = new HashSet<ulong>(ids);
            var found = new Dictionary<ulong, Entity>();
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>());
            using NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp);
            using NativeArray<WorldEntityIdentity> identities = query.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            for (int index = 0; index < all.Length; index++)
                if (wanted.Contains(identities[index].Id.Value)) found[identities[index].Id.Value] = all[index];
            return found;
        }

        // A property's backing field answers to the property's name.
        private static FieldInfo? FieldOf(Type type, string name) =>
            type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(field => field.Name == name || field.Name == "<" + name + ">k__BackingField");

        private static object? At(object box, string[] names)
        {
            object? value = box;
            foreach (string name in names) value = FieldOf(value!.GetType(), name)!.GetValue(value);
            return value;
        }

        // Sets the field in the boxed struct, each nested struct boxed and set back in turn.
        private static void With(object box, string[] names, int at, object value)
        {
            FieldInfo field = FieldOf(box.GetType(), names[at])!;
            if (at == names.Length - 1) field.SetValue(box, value);
            else
            {
                object inner = field.GetValue(box)!;
                With(inner, names, at + 1, value);
                field.SetValue(box, inner);
            }
        }

        private static string Text(object? value) => value is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture) : value?.ToString() ?? "";

        // The text as a value of the type, or null where it is not one: the
        // Inspector's box takes any text, and what is not a value sets nothing.
        private static object? Parse(Type type, string text)
        {
            text = text.Trim();
            if (type.IsEnum) return Enum.TryParse(type, text, true, out object? value) ? value : null;
            if (type == typeof(bool)) return bool.TryParse(text, out bool flag) ? flag : null;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)) return null;
            if (type == typeof(float) || type == typeof(double)) return Convert.ChangeType(number, type, CultureInfo.InvariantCulture);
            // A whole number in the type's range, or nothing.
            if (number != Math.Floor(number)) return null;
            try { return Convert.ChangeType(number, type, CultureInfo.InvariantCulture); }
            catch (OverflowException) { return null; }
        }

        private static MethodInfo Generic(string method, Type type, int parameters) => typeof(EntityManager).GetMethods()
            .First(each => each.Name == method && each.IsGenericMethodDefinition && each.GetParameters().Length == parameters &&
                each.GetParameters()[0].ParameterType == typeof(Entity))
            .MakeGenericMethod(type);
    }
}
