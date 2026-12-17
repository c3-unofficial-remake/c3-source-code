// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Scripting
{
    // @engine/server/entities: plans over what a slot's side sees now (its own
    // and what its fog group's sight covers, as a bot of that slot is let see
    // it), or over every living owned entity authoritatively.
    internal sealed partial class C3ServerScripts
    {
        private readonly C3EntityPlans plans = new();

        // The engine half of @engine/server/entities: compiles a plan's shape
        // (its code without its constants' values) once, a number its runs name.
        [C3ScriptFunction("entities.compile")]
        private int CompilePlan(C3ScriptEntityShape shape) => plans.Compile(shape.Shape, shape.Code);

        // How many entities the plan's view holds that pass the plan.
        [C3ScriptFunction("entities.count")]
        private int CountPlan(C3ScriptEntityPlan plan, C3ScriptHandle? within) =>
            Run(plan, within, "server.entities.count", C3EntityTerminal.Count, default, default, default);

        // The world entity IDs of the entities the plan's view holds that pass
        // the plan, in the query's order.
        [C3ScriptFunction("entities.ids")]
        private List<double> PlanIds(C3ScriptEntityPlan plan, C3ScriptHandle? within)
        {
            using var members = new NativeList<Entity>(Allocator.TempJob);
            using var ids = new NativeList<double>(Allocator.TempJob);
            Run(plan, within, "server.entities.ids", C3EntityTerminal.Members, members, ids, default);
            var answer = new List<double>(ids.Length);
            foreach (double id in ids) answer.Add(id);
            return answer;
        }

        // The one nearest the point on the ground, nil for none.
        [C3ScriptFunction("entities.nearest")]
        private double? NearestPlan(C3ScriptEntityPlan plan, float2 point, C3ScriptHandle? within)
        {
            using var members = new NativeList<Entity>(Allocator.TempJob);
            Run(plan, within, "server.entities.nearest", C3EntityTerminal.Nearest, members, default, default, point);
            return members.Length == 0 ? null : Entities.GetComponentData<WorldEntityIdentity>(members[0]).Id.Value;
        }

        // The plan's groups by its keys, in their keys' order; ids lists
        // each group's members.
        [C3ScriptFunction("entities.groups")]
        private List<C3ScriptEntityGroup> PlanGroups(C3ScriptEntityPlan plan, bool ids, C3ScriptHandle? within)
        {
            using var groups = new C3EntityGroups(ids, Allocator.TempJob);
            int count = Run(plan, within, "server.entities.groups", C3EntityTerminal.Groups, default, default, groups);
            return C3EntityGroups.Answer(groups, count, plans.Keys(plan.Program));
        }

        // The entities the plan's view holds that pass the plan, as a new set.
        [C3ScriptFunction("entities.set", Returns = "Set")]
        private C3ScriptObject PlanSet(C3ScriptEntityPlan plan, C3ScriptHandle? within)
        {
            using var members = new NativeList<Entity>(Allocator.TempJob);
            using var ids = new NativeList<double>(Allocator.TempJob);
            Run(plan, within, "server.entities.set", C3EntityTerminal.Members, members, ids, default);
            return sets!.Of(Entities.World, members.AsArray(), null);
        }

        // Runs the plan over what it starts from: the set it is within, or
        // every entity its view sees.
        private int Run(C3ScriptEntityPlan plan, C3ScriptHandle? within, string call, C3EntityTerminal terminal, NativeList<Entity> members,
            NativeList<double> ids, C3EntityGroups groups, float2 point = default)
        {
            if (plan.Selection) throw new C3LuaException($"{call}: the server has no selection.");
            C3EntityPlanView view = Side(plan, call);
            view.Point = point;
            NativeArray<Entity> source = default;
            if (within is { } set)
            {
                (World world, NativeList<Entity> held) = sets!.Members(set.Value);
                if (world != Entities.World) throw new C3LuaException($"{call}: the server takes a set of the server's.");
                source = held.ToArray(Allocator.TempJob);
            }
            using (source)
            {
                view.Members = source;
                return plans.Run(Entities, living, view, plan.Program, plan.Constants, terminal, members, ids, groups);
            }
        }

        // What the plan's slot's side sees, through the match's vision, or
        // every living owned entity when no slot is given (entities.all).
        private C3EntityPlanView Side(C3ScriptEntityPlan plan, string call)
        {
            Entity subject = plan.Subject is { } id ? Standing(id) : Entity.Null;
            if (plan.Slot is not { } slot)
            {
                return new C3EntityPlanView { Subject = subject };
            }
            C3VisionSystem vision = Server.World.GetExistingSystemManaged<C3VisionSystem>()
                ?? throw new C3LuaException($"{call}: this match has no vision.");
            return new C3EntityPlanView
            {
                Side = true, Slot = (uint)slot, Team = Team(slot, call), Vision = vision.Entries,
                Subject = subject
            };
        }
    }
}
