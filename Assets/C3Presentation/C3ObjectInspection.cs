// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Audio;
using C3Gameplay;
using C3Lobby;
using C3MapGenerator;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Lobby;
using C3UI.Screens.Menu;
using C3UI.Screens.Settings;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using C3Bot;
using C3World;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using C3Net;
using C3Replication;

namespace C3Presentation
{
    // What the editor's Inspector shows of the selected objects: their state
    // by kind, and their components' fields read by reflection.
    internal static class C3ObjectInspection
    {
        // A field's growth stages the Inspector sets, by C3FieldVisualStage
        // value: up to ripe with its crop; harvested ones follow from the amount.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly (string Key, string Text)[] FieldStages =
        {
            ("ui.cheats.inspector_stage_resting", "Resting"), ("ui.cheats.inspector_stage_sprouting", "Sprouting"),
            ("ui.cheats.inspector_stage_growing", "Growing"), ("ui.cheats.inspector_stage_ripening", "Ripening"),
            ("ui.cheats.inspector_stage_ripe", "Ripe"), ("ui.cheats.inspector_stage_mature", "Mature")
        };

        // An amount slider's range at least: more than any tree starts with.
        private const float AmountRange = 20000f;

        // The replicas of these ids, by kind, each reading the same across a
        // kind's objects or mixed.
        internal static IReadOnlyList<C3InspectedGroup> Inspected(C3UiText text, C3ClientSession client, IReadOnlyCollection<ulong> ids)
        {
            EntityManager entities = client.World.EntityManager;
            var replication = client.World.GetExistingSystemManaged<C3Replication.C3ClientReplicationReceiveSystem>();
            NamedIdCatalog? catalog = client.Bootstrap?.Catalog;
            var kinds = new SortedDictionary<C3InspectedKind, List<(ulong Id, Entity Entity)>>();
            foreach (ulong id in ids)
            {
                if (replication == null || catalog == null || !replication.TryGetReplicaEntity(id, out Entity entity) ||
                    !entities.HasComponent<WorldEntityType>(entity)) continue;
                C3InspectedKind? kind = entities.GetComponentData<WorldEntityType>(entity).Kind switch
                {
                    WorldObjectKind.Unit => C3InspectedKind.Units,
                    WorldObjectKind.Building => C3InspectedKind.Buildings,
                    WorldObjectKind.Environment => entities.HasComponent<C3ResourceDeposit>(entity)
                        ? C3InspectedKind.Deposits : C3InspectedKind.Scenery,
                    _ => null
                };
                if (kind is not { } found) continue;
                if (!kinds.TryGetValue(found, out var list)) kinds.Add(found, list = new List<(ulong, Entity)>());
                list.Add((id, entity));
            }
            var groups = new List<C3InspectedGroup>();
            foreach ((C3InspectedKind kind, List<(ulong Id, Entity Entity)> objects) in kinds)
            {
                string Same(Func<Entity, string> read)
                {
                    string first = read(objects[0].Entity);
                    return objects.All(each => read(each.Entity) == first) ? first : C3InspectedGroup.Mixed;
                }
                string Sid(Entity entity) => entities.HasComponent<C3NationUnitIndex>(entity)
                    ? C3WorldCatalogAccess.IdOf(entities, entity).ObjectSid.ToString()
                    : catalog!.Content(entities.GetComponentData<WorldContentReference>(entity).Id).Value.Split('/')[^1];
                var readings = new List<(string, string, string)>
                    { ("ui.cheats.inspector_type", "Type", Same(entity => text.UnitName(Sid(entity)))) };
                if (kind is C3InspectedKind.Scenery or C3InspectedKind.Deposits)
                    readings.Add(("ui.cheats.inspector_resource", "Resource", Same(entity =>
                        entities.HasComponent<C3SurfaceResource>(entity)
                            ? UnitControlTooltips.ResourceLabel(text, entities.GetComponentData<C3SurfaceResource>(entity).Kind)
                            : entities.HasComponent<C3ResourceDeposit>(entity)
                                ? UnitControlTooltips.ResourceLabel(text, entities.GetComponentData<C3ResourceDeposit>(entity).Kind switch
                                {
                                    C3ResourceDepositKind.Gold => C3ResourceKind.Gold,
                                    C3ResourceDepositKind.Iron => C3ResourceKind.Iron,
                                    _ => C3ResourceKind.Coal
                                })
                                : C3InspectedGroup.Mixed)));
                // A state where any of them has it: its one value, or null where they differ.
                var fields = new List<C3InspectedField>();
                void Field(C3ObjectStateField field, string key, string text, Func<Entity, float?> read, Func<Entity, float>? maximum,
                    bool percent = false, IReadOnlyList<(string Key, string Text)>? choices = null)
                {
                    float?[] values = objects.Select(each => read(each.Entity)).Where(value => value.HasValue).ToArray();
                    if (values.Length == 0) return;
                    fields.Add(new C3InspectedField(field, key, text, values.All(value => value == values[0]) ? values[0] : null,
                        maximum == null ? null : objects.Max(each => read(each.Entity).HasValue ? maximum(each.Entity) : 0f), percent,
                        choices));
                }
                // The pose: the objects' centre, and their yaw where it turns them.
                fields.Add(new C3InspectedField(C3ObjectStateField.X, "ui.cheats.inspector_x", "X",
                    objects.Average(each => Pose(entities, each.Entity).Position.x), null));
                fields.Add(new C3InspectedField(C3ObjectStateField.Z, "ui.cheats.inspector_z", "Z",
                    objects.Average(each => Pose(entities, each.Entity).Position.y), null));
                if (kind != C3InspectedKind.Buildings)
                    Field(C3ObjectStateField.Yaw, "ui.cheats.inspector_yaw", "Yaw", entity => Pose(entities, entity).Yaw, null);
                if (kind is C3InspectedKind.Units or C3InspectedKind.Buildings)
                    Field(C3ObjectStateField.HitPoints, "ui.cheats.inspector_hp", "Hit points",
                        entity => entities.HasComponent<C3Health>(entity) ? entities.GetComponentData<C3Health>(entity).CurrentHitPoints : null,
                        entity => entities.GetComponentData<C3Health>(entity).MaximumHitPoints);
                if (kind == C3InspectedKind.Buildings)
                {
                    Field(C3ObjectStateField.Progress, "ui.cheats.inspector_construction", "Construction",
                        entity => entities.HasComponent<C3ConstructionSite>(entity) && !entities.HasComponent<C3WallPiece>(entity)
                            ? entities.GetComponentData<C3ConstructionSite>(entity) is { Status: C3ConstructionStatus.Complete } ? 1f
                            : entities.GetComponentData<C3ConstructionSite>(entity).Progress : null,
                        _ => 1f, percent: true);
                    // A mine's level is its owner's record of the host's research.
                    var research = C3WorldCatalogAccess.Get(entities).Research;
                    int Steps(Entity entity) => research.Menu(C3WorldCatalogAccess.IdOf(entities, entity)).Count(id =>
                        research.TryGet(id, out var definition) && definition.Effect is C3ResearchEffect.MineCapacity);
                    Field(C3ObjectStateField.HostLevel, "ui.cheats.inspector_mine_level", "Mine level",
                        entity => entities.HasComponent<C3MineAvailability>(entity) && Steps(entity) != 0
                            ? C3ClientReplicationReceiveSystem.EconomyOf(entities,
                                    entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value)?.Hosts
                                .TryGetValue(objects.First(each => each.Entity == entity).Id, out C3ResearchHostState host) == true
                                ? host.IndividualLevel : 0
                            : null,
                        entity => Steps(entity));
                }
                if (kind == C3InspectedKind.Scenery)
                {
                    Field(C3ObjectStateField.Amount, "ui.cheats.inspector_amount", "Amount",
                        entity => entities.HasComponent<C3SurfaceResource>(entity)
                            ? entities.GetComponentData<C3SurfaceResource>(entity).HitPoints : null,
                        entity => Mathf.Max(AmountRange, entities.GetComponentData<C3SurfaceResource>(entity).HitPoints));
                    // A field's growth: its stage up to ripe, and whether it regrew.
                    Field(C3ObjectStateField.Stage, "ui.cheats.inspector_stage", "Growth stage",
                        entity => entities.HasComponent<C3FieldGrowth>(entity)
                            ? (float)entities.GetComponentData<C3FieldGrowth>(entity).VisualStage : null,
                        _ => (float)C3FieldVisualStage.Mature, choices: FieldStages);
                    Field(C3ObjectStateField.Regrowths, "ui.cheats.inspector_regrowths", "Regrowths used",
                        entity => entities.HasComponent<C3FieldGrowth>(entity)
                            ? entities.GetComponentData<C3FieldGrowth>(entity).RegrowthsUsed : null,
                        _ => 1f);
                }
                string owner = kind is C3InspectedKind.Units or C3InspectedKind.Buildings
                    ? Same(entity => entities.HasComponent<WorldEntityOwner>(entity)
                        ? entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value.ToString(CultureInfo.InvariantCulture)
                        : "")
                    : "";
                groups.Add(new C3InspectedGroup(kind, objects.ConvertAll(each => each.Id),
                    owner == C3InspectedGroup.Mixed ? null : owner, readings, fields,
                    objects.Any(each => entities.HasComponent<C3WallPiece>(each.Entity) && !entities.HasComponent<C3Gate>(each.Entity))));
            }
            return groups;
        }

        // A replica's ground position and gameplay yaw in degrees, 0 to 360,
        // as the editor captures it (C3ObjectEditAuthority).
        internal static (Unity.Mathematics.float2 Position, float Yaw) Pose(EntityManager entities, Entity entity)
        {
            var pose = entities.GetComponentData<Unity.Transforms.LocalTransform>(entity);
            Unity.Mathematics.float3 forward = Unity.Mathematics.math.mul(pose.Rotation, new Unity.Mathematics.float3(0, 0, 1));
            float yaw = Mathf.Round(Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg * 10f) / 10f;
            return (pose.Position.xz, yaw < 0f ? yaw + 360f : yaw);
        }

        // Every component on these objects' replicas, by name, with each
        // field's value the same across those that have it, or mixed. The
        // first object's are described through reflection. Another's raw
        // bytes are compared with the first's; only where they differ are its
        // fields compared, at their offsets, to mark the ones that differ.
        internal static IReadOnlyList<C3InspectedComponent> Components(C3ClientSession client, IReadOnlyCollection<ulong> ids)
        {
            EntityManager entities = client.World.EntityManager;
            var replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            if (replication == null) return Array.Empty<C3InspectedComponent>();
            entities.CompleteAllTrackedJobs();
            var read = new Dictionary<TypeIndex, Seen>();
            var handles = new Dictionary<TypeIndex, DynamicComponentTypeHandle>();
            var archetypes = new Dictionary<EntityArchetype, ComponentType[]>();
            // Each chunk's values of a component, read in place.
            var chunks = new Dictionary<(ArchetypeChunk, TypeIndex), Unity.Collections.NativeArray<byte>>();
            // The server's components of the first object that has a component,
            // which its fields' edits set.
            C3ServerSession? server = client.Editing.Server?.Invoke();
            var served = new Dictionary<ulong, HashSet<Type>>();
            bool Served(ulong id, Type type)
            {
                if (server == null) return false;
                if (!served.TryGetValue(id, out HashSet<Type>? types)) served[id] = types = server.Editing.ComponentsOf(id);
                return types.Contains(type);
            }
            foreach (ulong id in ids)
            {
                if (!replication.TryGetReplicaEntity(id, out Entity entity)) continue;
                EntityStorageInfo storage = entities.GetStorageInfo(entity);
                ArchetypeChunk chunk = storage.Chunk;
                int at = storage.IndexInChunk;
                if (!archetypes.TryGetValue(chunk.Archetype, out ComponentType[]? types))
                {
                    using Unity.Collections.NativeArray<ComponentType> all = chunk.Archetype.GetComponentTypes(Unity.Collections.Allocator.Temp);
                    archetypes[chunk.Archetype] = types = all.ToArray();
                }
                foreach (ComponentType type in types)
                {
                    Type? managed = TypeManager.GetType(type.TypeIndex);
                    if (managed == null || type.IsChunkComponent) continue;
                    bool first = !read.TryGetValue(type.TypeIndex, out Seen? seen);
                    if (first)
                        read[type.TypeIndex] = seen = new Seen
                        {
                            Name = managed.Name,
                            Edits = !type.IsBuffer && !type.IsZeroSized && !type.IsSharedComponent && !type.IsManagedComponent &&
                                !C3ObjectEditAuthority.FixedComponents.Contains(managed) && Served(id, managed)
                                ? managed : null
                        };
                    seen!.Count++;
                    if (type.IsSharedComponent || type.IsManagedComponent) continue;
                    if (!handles.TryGetValue(type.TypeIndex, out DynamicComponentTypeHandle handle))
                        handle = entities.GetDynamicComponentTypeHandle(ComponentType.ReadOnly(type.TypeIndex));
                    if (type.IsBuffer)
                    {
                        int length = chunk.GetUntypedBufferAccessor(ref handle).GetBufferLength(at);
                        if (first)
                        {
                            object buffer = Read(nameof(EntityManager.GetBuffer), managed)(entities, entity);
                            System.Reflection.PropertyInfo item = buffer.GetType().GetProperty("Item")!;
                            Items(seen.Rows, "Length", "Length", Enumerable.Range(0, Math.Min(length, SmallList + 1))
                                .Select(index => item.GetValue(buffer, new object[] { index })).ToList(), length, 0);
                            seen.Length = length;
                            if (length <= SmallList) seen.Bytes = BufferBytesOf(managed)(entities, entity);
                        }
                        // Another's length, and a small list's items' bytes, against the first's.
                        else if (length != seen.Length) seen.Mixed.Add("Length");
                        else if (length <= SmallList && length != 0)
                        {
                            byte[] items = BufferBytesOf(managed)(entities, entity);
                            int size = items.Length / length;
                            for (int index = 0; index < length; index++)
                                if (!items.AsSpan(index * size, size).SequenceEqual(seen.Bytes.AsSpan(index * size, size)))
                                    seen.Mixed.Add("Length/" + index);
                        }
                    }
                    else if (!type.IsZeroSized)
                    {
                        int size = TypeManager.GetTypeInfo(type.TypeIndex).TypeSize;
                        if (!chunks.TryGetValue((chunk, type.TypeIndex), out Unity.Collections.NativeArray<byte> values))
                            chunks[(chunk, type.TypeIndex)] = values =
                                chunk.GetDynamicComponentDataArrayReinterpret<byte>(ref handle, size);
                        ReadOnlySpan<byte> bytes = values.AsReadOnlySpan().Slice(at * size, size);
                        if (first)
                        {
                            seen.Bytes = bytes.ToArray();
                            Fields(seen.Rows, "", Read(nameof(EntityManager.GetComponentData), managed)(entities, entity), 0);
                        }
                        else if (!bytes.SequenceEqual(seen.Bytes))
                            Differ(seen.Mixed, "", managed, seen.Bytes, bytes, 0);
                    }
                    if (type.IsEnableable)
                    {
                        bool enabled = chunk.IsComponentEnabled(ref handle, at);
                        if (first)
                        {
                            seen.Enabled = enabled;
                            seen.Rows.Add(("Enabled", "Enabled", enabled.ToString(), 0));
                        }
                        else if (enabled != seen.Enabled) seen.Mixed.Add("Enabled");
                    }
                    handles[type.TypeIndex] = handle;
                }
            }
            return read.Values.OrderBy(seen => seen.Name, StringComparer.Ordinal).Select(seen => new C3InspectedComponent(seen.Name,
                seen.Count, seen.Edits, seen.Rows.Select(row =>
                {
                    // A number, a bool or an enum of a component the server has edits.
                    Type? leaf = seen.Edits != null && row.Path.StartsWith("/") ? C3ObjectEditAuthority.LeafOf(seen.Edits, row.Path) : null;
                    IReadOnlyList<string>? choices = leaf == typeof(bool) ? new[] { "False", "True" }
                        : leaf is { IsEnum: true } && !leaf.IsDefined(typeof(FlagsAttribute), false) ? Enum.GetNames(leaf) : null;
                    return (row.Field, Mixed(seen.Mixed, row.Path) ? C3InspectedGroup.Mixed : row.Value, row.Depth,
                        leaf != null ? row.Path : null, choices);
                }).ToList())).ToList();

            // A row reads mixed where it, or the list or struct it is in, differs.
            static bool Mixed(HashSet<string> mixed, string path)
            {
                for (string at = path; at.Length != 0; at = at.LastIndexOf('/') is var cut and > 0 ? at[..cut] : "")
                    if (mixed.Contains(at)) return true;
                return false;
            }
        }

        // A component's rows from the first object that has it, its bytes and
        // enabled bit, and the paths where another object differs.
        private sealed class Seen
        {
            public string Name = "";
            // The component type its fields' edits set, or null where they only read.
            public Type? Edits;
            public int Count;
            // Its bytes; a small buffer's items' bytes.
            public byte[]? Bytes;
            public bool Enabled;
            public int Length;
            public readonly List<(string Path, string Field, string Value, int Depth)> Rows = new();
            public readonly HashSet<string> Mixed = new();
        }

        // Marks the fields whose bytes differ between a and b, down the
        // nesting Describe shows: a value that prints itself, a list or a
        // struct past the depth as one.
        private static void Differ(HashSet<string> mixed, string path, Type type, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int depth)
        {
            foreach ((System.Reflection.FieldInfo field, int offset, int size) in LayoutOf(type))
            {
                if (a.Slice(offset, size).SequenceEqual(b.Slice(offset, size))) continue;
                string at = path + "/" + NameOf(field);
                if (depth < NestedDepth && Nests(field.FieldType))
                    Differ(mixed, at, field.FieldType, a.Slice(offset, size), b.Slice(offset, size), depth + 1);
                else mixed.Add(at);
            }
        }

        // A struct's fields with their offsets and sizes, found once per type.
        private static (System.Reflection.FieldInfo Field, int Offset, int Size)[] LayoutOf(Type type)
        {
            if (!FieldLayouts.TryGetValue(type, out var layout))
                FieldLayouts[type] = layout = FieldsOf(type).Select(field => (field,
                    Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(field),
                    field.FieldType.IsPointer ? IntPtr.Size : Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf(field.FieldType)))
                    .ToArray();
            return layout;
        }

        // Whether Describe lists a struct of this type by its fields: one
        // without a ToString of its own, and not a fixed list.
        private static bool Nests(Type type)
        {
            if (Nested.TryGetValue(type, out bool nests)) return nests;
            nests = type.IsValueType && !type.IsPrimitive && !type.IsEnum && !type.IsPointer &&
                type.GetMethod("ToArray", Type.EmptyTypes) == null &&
                Activator.CreateInstance(type) is var value &&
                (value is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : value?.ToString()) is var text &&
                (text == type.ToString() || text == type.FullName);
            return Nested[type] = nests;
        }

        [C3ProcessShared("a reflection cache, a pure function of the type")]
        private static readonly Dictionary<Type, (System.Reflection.FieldInfo, int, int)[]> FieldLayouts = new();

        // A buffer's items as bytes, by a reader made once per element type.
        private static Func<EntityManager, Entity, byte[]> BufferBytesOf(Type type)
        {
            if (!BufferReaders.TryGetValue(type, out Func<EntityManager, Entity, byte[]>? reader))
                BufferReaders[type] = reader = (Func<EntityManager, Entity, byte[]>)typeof(C3ObjectInspection)
                    .GetMethod(nameof(BufferBytes), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .MakeGenericMethod(type).CreateDelegate(typeof(Func<EntityManager, Entity, byte[]>));
            return reader;
        }

        private static byte[] BufferBytes<T>(EntityManager entities, Entity entity) where T : unmanaged, IBufferElementData =>
            entities.GetBuffer<T>(entity, true).AsNativeArray()
                .Reinterpret<byte>(Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<T>()).ToArray();

        [C3ProcessShared("a reflection cache, a pure function of the type")]
        private static readonly Dictionary<Type, Func<EntityManager, Entity, byte[]>> BufferReaders = new();
        [C3ProcessShared("a reflection cache, a pure function of the type")]
        private static readonly Dictionary<Type, bool> Nested = new();

        // An EntityManager generic reader of this component type (GetBuffer
        // read-only), compiled once: a reflection call per read would cost
        // several times as much over a large selection.
        private static Func<EntityManager, Entity, object> Read(string method, Type type)
        {
            if (ComponentReaders.TryGetValue((method, type), out Func<EntityManager, Entity, object>? reader)) return reader;
            System.Reflection.MethodInfo generic = typeof(EntityManager).GetMethods().First(each => each.Name == method &&
                    each.IsGenericMethodDefinition && each.GetParameters().Length == (method == nameof(EntityManager.GetBuffer) ? 2 : 1) &&
                    each.GetParameters()[0].ParameterType == typeof(Entity))
                .MakeGenericMethod(type);
            var entities = System.Linq.Expressions.Expression.Parameter(typeof(EntityManager));
            var entity = System.Linq.Expressions.Expression.Parameter(typeof(Entity));
            System.Linq.Expressions.Expression[] arguments = generic.GetParameters().Length == 2
                ? new System.Linq.Expressions.Expression[] { entity, System.Linq.Expressions.Expression.Constant(true) }
                : new System.Linq.Expressions.Expression[] { entity };
            return ComponentReaders[(method, type)] = System.Linq.Expressions.Expression.Lambda<Func<EntityManager, Entity, object>>(
                System.Linq.Expressions.Expression.Convert(System.Linq.Expressions.Expression.Call(entities, generic, arguments), typeof(object)),
                entities, entity).Compile();
        }

        [C3ProcessShared("a reflection cache, a pure function of the type")]
        private static readonly Dictionary<(string Method, Type Type), Func<EntityManager, Entity, object>> ComponentReaders = new();
        [C3ProcessShared("a reflection cache, a pure function of the type")]
        private static readonly Dictionary<Type, System.Reflection.FieldInfo[]> ComponentFields = new();

        // A list longer than this shows its count alone; a struct this deep, its type.
        private const int SmallList = 8, NestedDepth = 3;

        // A struct's fields, each a row: what prints itself (numbers, enums,
        // math types, entities, strings) on one line; a list by its count
        // and, when small, its items; a nested struct by its own fields.
        private static void Fields(List<(string Path, string Field, string Value, int Depth)> rows, string path, object value, int depth)
        {
            foreach (System.Reflection.FieldInfo field in FieldsOf(value.GetType()))
                Describe(rows, path + "/" + NameOf(field), NameOf(field), field.GetValue(value), depth);
        }

        private static System.Reflection.FieldInfo[] FieldsOf(Type type)
        {
            if (!ComponentFields.TryGetValue(type, out System.Reflection.FieldInfo[]? fields))
                ComponentFields[type] = fields = type.GetFields(System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            return fields;
        }

        // A property's backing field by the property's name.
        private static string NameOf(System.Reflection.FieldInfo field) =>
            field.Name.StartsWith("<") ? field.Name[1..field.Name.IndexOf('>')] : field.Name;

        private static void Describe(List<(string Path, string Field, string Value, int Depth)> rows, string path, string name,
            object? value, int depth)
        {
            Type? type = value?.GetType();
            string text = value is IFormattable formattable
                ? formattable.ToString(null, CultureInfo.InvariantCulture) : value?.ToString() ?? "null";
            // A default ToString prints the type, in one form or the other.
            if (type == null || type.IsPrimitive || type.IsEnum || text != type.ToString() && text != type.FullName)
                rows.Add((path, name, text, depth));
            // A fixed list copies out its items; its untyped enumerator throws.
            else if (type.GetMethod("ToArray", Type.EmptyTypes)?.Invoke(value, null) is Array items)
                Items(rows, path, name, items.Cast<object>().ToList(), items.Length, depth);
            else if (type.IsValueType && depth < NestedDepth)
            {
                rows.Add((path, name, "", depth));
                Fields(rows, path, value!, depth + 1);
            }
            else rows.Add((path, name, Short(type), depth));
        }

        private static void Items(List<(string Path, string Field, string Value, int Depth)> rows, string path, string name,
            IReadOnlyList<object> items, int count, int depth)
        {
            rows.Add((path, name, "[" + count.ToString(CultureInfo.InvariantCulture) + "]", depth));
            if (count > SmallList || depth >= NestedDepth) return;
            for (int index = 0; index < count; index++)
                Describe(rows, path + "/" + index, "[" + index.ToString(CultureInfo.InvariantCulture) + "]", items[index], depth + 1);
        }

        // A type by its name and its arguments', without namespaces or assemblies.
        private static string Short(Type type) => type.IsGenericType
            ? type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", type.GetGenericArguments().Select(Short)) + ">"
            : type.Name;
    }
}
