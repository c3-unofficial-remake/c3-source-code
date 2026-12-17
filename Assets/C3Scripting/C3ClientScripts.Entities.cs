// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Lua;
using C3Objects;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Scripting
{
    // A group an entity plan answers: its keys in the plan's order, how many
    // it holds and, when asked, their world entity IDs, lowest first.
    [C3LuaRecord]
    internal sealed class C3ScriptEntityGroup
    {
        public List<double> Keys = new();
        public int Count;
        public List<double>? Ids;
    }

    // An entity plan's shape as @engine/*/entities compiles it: its key, and
    // its code as pairs of opcode (C3EntityOp) and argument, constants by number.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptEntityShape
    {
        public string Shape = "";
        public List<double> Code = new();
    }

    // A compiled plan, the constants a run binds, on the server the slot
    // whose side it sees, the world entity ID of the entity its subject
    // columns read (entities.S), and whether it starts from the player's
    // selection (entities.selection).
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptEntityPlan
    {
        public int Program;
        public List<double> Constants = new();
        public int? Slot;
        public double? Subject;
        public bool Selection;
    }

    internal sealed partial class C3ClientScripts
    {
        private readonly C3EntityPlans plans = new();
        private readonly List<double> answeredIds = new();
        private readonly UnityEngine.Plane[] frustum = new UnityEngine.Plane[6];

        // What a run of the program sees: the player's sight and, for a
        // program that reads it, the camera that shows the match, read once
        // a run.
        private C3EntityPlanView View(C3ScriptEntityPlan plan, float2 point = default) =>
            View(plan.Program, point, plan.Subject is { } id ? Seen(id, out _) : Entity.Null);

        // Runs the plan over what it starts from: the set it is within, the
        // selection, or every entity the player sees.
        private int Run(C3ScriptEntityPlan plan, C3ScriptHandle? within, C3EntityTerminal terminal, NativeList<Entity> members,
            NativeList<double> ids, C3EntityGroups groups, float2 point = default)
        {
            C3EntityPlanView seen = View(plan, point);
            NativeArray<Entity> source = within is { } set ? Own(set.Value).ToArray(Allocator.TempJob) : default;
            using (source)
            {
                seen.Members = source;
                seen.Selection = plan.Selection;
                seen.Selected = chosen;
                return plans.Run(Entities, living, seen, plan.Program, plan.Constants, terminal, members, ids, groups);
            }
        }

        private C3EntityPlanView View(int program, float2 point = default, Entity subject = default)
        {
            var seen = new C3EntityPlanView { Sight = Sight(), Point = point, Subject = subject };
            UnityEngine.Camera? screen = plans.ReadsScreen(program) ? view.Screen() : null;
            if (screen == null) return seen;
            UnityEngine.GeometryUtility.CalculateFrustumPlanes(screen, frustum);
            foreach (UnityEngine.Plane plane in frustum) seen.Frustum.Add(new float4(plane.normal, plane.distance));
            return seen;
        }

        // The engine half of @engine/client/entities: compiles a plan's shape
        // (its code without its constants' values) once, a number its runs name.
        [C3ScriptFunction("entities.compile")]
        private int CompilePlan(C3ScriptEntityShape shape) => plans.Compile(shape.Shape, shape.Code);

        // How many entities the player sees pass the plan; of the set's
        // members alone where the plan is within one.
        [C3ScriptFunction("entities.count")]
        private int CountPlan(C3ScriptEntityPlan plan, C3ScriptHandle? within) =>
            Run(plan, within, C3EntityTerminal.Count, default, default, default);

        // The world entity IDs of the entities the player sees that pass
        // the plan, in a list the runtime keeps across answers.
        [C3ScriptFunction("entities.ids")]
        private List<double> PlanIds(C3ScriptEntityPlan plan, C3ScriptHandle? within)
        {
            using var members = new NativeList<Entity>(Allocator.TempJob);
            using var ids = new NativeList<double>(Allocator.TempJob);
            Run(plan, within, C3EntityTerminal.Members, members, ids, default);
            answeredIds.Clear();
            if (answeredIds.Capacity < ids.Length) answeredIds.Capacity = ids.Length;
            foreach (double id in ids) answeredIds.Add(id);
            return answeredIds;
        }

        // The one nearest the point on the ground, nil for none.
        [C3ScriptFunction("entities.nearest")]
        private double? NearestPlan(C3ScriptEntityPlan plan, float2 point, C3ScriptHandle? within)
        {
            using var members = new NativeList<Entity>(Allocator.TempJob);
            Run(plan, within, C3EntityTerminal.Nearest, members, default, default, point);
            return members.Length == 0 ? null : Entities.GetComponentData<WorldEntityIdentity>(members[0]).Id.Value;
        }

        // The plan's groups by its keys, in their keys' order; ids lists
        // each group's members.
        [C3ScriptFunction("entities.groups")]
        private List<C3ScriptEntityGroup> PlanGroups(C3ScriptEntityPlan plan, bool ids, C3ScriptHandle? within)
        {
            using var groups = new C3EntityGroups(ids, Allocator.TempJob);
            int count = Run(plan, within, C3EntityTerminal.Groups, default, default, groups);
            return C3EntityGroups.Answer(groups, count, plans.Keys(plan.Program));
        }

        // The entities the player sees that pass the plan, as a new set.
        [C3ScriptFunction("entities.set", Returns = "Set")]
        private C3ScriptObject PlanSet(C3ScriptEntityPlan plan, C3ScriptHandle? within)
        {
            using var members = new NativeList<Entity>(Allocator.TempJob);
            using var ids = new NativeList<double>(Allocator.TempJob);
            Run(plan, within, C3EntityTerminal.Members, members, ids, default);
            return sets!.Of(Client.World, members.AsArray(), Sight);
        }
    }
}
