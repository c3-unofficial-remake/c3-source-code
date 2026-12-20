// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Scripting
{
    // What server.editing.place places, as the editor's object tools do: a
    // "country/object" name for a slot's object (slot 1 when left out),
    // a bare name for scenery nobody owns (a tree, a deposit); facing in
    // degrees clockwise from +z; wall, a wall piece's sprite.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptPlacement
    {
        public string Name = string.Empty;
        public int? Slot;
        public float X;
        public float Z;
        public float Facing;
        public int? Wall;
    }

    internal sealed partial class C3ServerScripts
    {
        [C3ScriptFunction("editing.environment")]
        private void EnvironmentAt(float hour, float windX, float windZ, int clouds, int precipitation)
        {
            Edit(new C3WorldEdit
            {
                Hours = hour, HourSet = true, Cycle = false, Wind = new float2(windX, windZ),
                Weather = clouds, Precipitation = precipitation
            }, "server.editing.environment");
        }

        // Places an object now through the editor's object Place edit, which
        // also lays scenery, deposits and wall pieces (a piece joins the
        // slot's walls beside it, which it re-lays); answers its world
        // entity ID.
        [C3ScriptFunction("editing.place")]
        private double Place(C3ScriptPlacement placement)
        {
            string name = placement.Name;
            int separator = name.IndexOf('/');
            string country = separator > 0 ? name[..separator] : string.Empty;
            string sid = separator > 0 ? name[(separator + 1)..] : name;
            if (sid.Length == 0) throw new C3LuaException("server.editing.place takes an object's name.");
            if (country.Length != 0 && C3Rules.ObjectCapacity(Entities) == 0)
                throw new C3LuaException($"server.editing.place: {name} was not placed: {C3ObjectPlacementResult.Capacity}.");
            C3EditedWall? wall = placement.Wall is { } sprite ? new C3EditedWall((byte)sprite) : null;
            var item = new C3EditedObject(country.Length == 0 ? default : new PlayerSlotId((uint)(placement.Slot ?? 1)),
                country, sid, new Unity.Mathematics.float2(placement.X, placement.Z), placement.Facing, wall);
            C3ObjectEditReply reply = Server.Editing.Edit(new C3ObjectEdit(C3ObjectEditKind.Place, new[] { item }), Patched ?? (_ => { }));
            return reply.Applied && reply.Ids.Length > 0
                ? reply.Ids[0]
                : throw new C3LuaException($"server.editing.place: {name} was not placed at {placement.X}, {placement.Z}.");
        }

        // The IDs of every object on the map within radius of the point on
        // the ground, nearest first: units, buildings, scenery and deposits,
        // corpses and ruins until they go.
        [C3ScriptFunction("editing.near")]
        private List<double> Near(float2 at, double radius)
        {
            EntityManager entities = Entities;
            entities.CompleteAllTrackedJobs();
            using EntityQuery placed = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<Unity.Transforms.LocalTransform>());
            using NativeArray<WorldEntityIdentity> ids = placed.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            using NativeArray<Unity.Transforms.LocalTransform> poses = placed.ToComponentDataArray<Unity.Transforms.LocalTransform>(Allocator.Temp);
            var found = new List<(float Distance, double Id)>();
            for (int index = 0; index < ids.Length; index++)
            {
                float distance = math.distance(poses[index].Position.xz, at);
                if (distance <= radius) found.Add((distance, ids[index].Id.Value));
            }
            found.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            return found.ConvertAll(item => item.Id);
        }

        // Takes the object with that ID out of the match, as the editor's
        // delete does: no death, no ruin.
        [C3ScriptFunction("editing.remove")]
        private void Remove(double id)
        {
            if (!Server.Editing.Edit(new C3ObjectEdit(C3ObjectEditKind.Delete, ids: new[] { (ulong)id }), Patched ?? (_ => { })).Applied)
                throw new C3LuaException($"server.editing.remove: no object {id}.");
        }

        // A field (C3ObjectStateField) of the object with that ID as the
        // editor's inspector reads it: its hit points, a site's progress (1
        // once complete), a deposit's or a tree's amount, where it stands
        // (x, z); nil where the object has none or no longer stands. A ruin
        // stands until it goes.
        [C3ScriptFunction("editing.get")]
        private double? Get(double id, C3ObjectStateField field)
        {
            if (!System.Enum.IsDefined(typeof(C3ObjectStateField), field))
                throw new C3LuaException("server.editing.get takes a field of server.enums.ObjectStateField.");
            Entity entity = Standing(id);
            if (entity == Entity.Null) return null;
            // The inspector reads the pose apart from the other fields, which a move edits.
            if (field is C3ObjectStateField.X or C3ObjectStateField.Z)
            {
                if (!Entities.HasComponent<LocalTransform>(entity)) return null;
                LocalTransform pose = Entities.GetComponentData<LocalTransform>(entity);
                return field == C3ObjectStateField.X ? pose.Position.x : pose.Position.z;
            }
            return C3ObjectEditAuthority.Read(Entities, Server.Bootstrap, entity, field);
        }

        // Sets a field (C3ObjectStateField) of the object with that ID, as
        // the editor's inspector does: its hit points, a site's progress, a
        // deposit's amount.
        [C3ScriptFunction("editing.set")]
        private void Set(double id, C3ObjectStateField field, double value)
        {
            if (!Enum.IsDefined(typeof(C3ObjectStateField), field)) throw new C3LuaException("server.editing.set takes a field of server.enums.ObjectStateField.");
            if (!Server.Editing.SetStates(new[] { (ulong)id }, field, (float)value, joins: false, record: false).Applied)
                throw new C3LuaException($"server.editing.set: object {id} took no {field}.");
        }

        // Sets the hit points of the object with that ID now, as the
        // editor's inspector does (from 1 up to its maximum), and first its
        // maximum when given.
        [C3ScriptFunction("editing.health")]
        private void Health(double id, int current, int? maximum)
        {
            EntityManager entities = Entities;
            Entity entity = Living(id, "server.editing.health");
            if (!entities.HasComponent<C3Health>(entity)) throw new C3LuaException($"server.editing.health: object {id} has no health.");
            if (maximum is { } most)
            {
                if (most < 1) throw new C3LuaException("server.editing.health takes a maximum from 1.");
                C3Health health = entities.GetComponentData<C3Health>(entity);
                health.MaximumHitPoints = most;
                health.CurrentHitPoints = Math.Min(health.CurrentHitPoints, most);
                entities.SetComponentData(entity, health);
                if (entities.HasComponent<C3CombatReplication>(entity)) entities.SetComponentEnabled<C3CombatReplication>(entity, true);
                if (entities.HasComponent<C3ConstructionReplication>(entity)) entities.SetComponentEnabled<C3ConstructionReplication>(entity, true);
            }
            Server.Editing.SetStates(new[] { (ulong)id }, C3ObjectStateField.HitPoints, current, joins: false, record: false);
        }

        // Moves the object with that ID to the point at once, as the
        // editor's move does: it keeps its id and state, and stands where
        // placing it there would.
        [C3ScriptFunction("editing.teleport")]
        private void Teleport(double id, float2 to)
        {
            float2 from = Entities.GetComponentData<LocalTransform>(Living(id, "server.editing.teleport")).Position.xz;
            if (!Server.Editing.Edit(new C3ObjectEdit(C3ObjectEditKind.Move, ids: new[] { (ulong)id }, offset: to - from),
                    Patched ?? (_ => { })).Applied)
                throw new C3LuaException($"server.editing.teleport: object {id} did not move to {to}.");
        }
    }
}
