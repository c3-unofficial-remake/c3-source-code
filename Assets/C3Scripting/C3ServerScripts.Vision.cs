// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Lua;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Scripting
{
    internal sealed partial class C3ServerScripts
    {
        private int Team(int slot, string call)
        {
            C3VisionSystem vision = Server.World.GetExistingSystemManaged<C3VisionSystem>()
                ?? throw new C3LuaException($"{call}: this match has no vision.");
            int team = vision.TeamOf((uint)slot);
            return team >= 0 ? team : throw new C3LuaException($"{call}: no slot {slot}.");
        }

        // Whether the slot's fog group sees the point now, as its fog shows it.
        [C3ScriptFunction("vision.visible")]
        private bool Visible(int slot, float2 point)
        {
            int team = Team(slot, "server.vision.visible");
            return Server.World.GetExistingSystemManaged<C3VisionSystem>().IsVisible(team, point);
        }

        // Whether the slot's fog group sees the object with that ID now: its
        // own, or where its fog shows it; anything unowned.
        [C3ScriptFunction("vision.sees")]
        private bool Sees(int slot, double id)
        {
            int team = Team(slot, "server.vision.sees");
            Entity entity = Standing(id);
            if (entity == Entity.Null) throw new C3LuaException($"server.vision.sees: no object {id}.");
            return Server.World.GetExistingSystemManaged<C3VisionSystem>().IsVisible(team, entity);
        }
    }
}
