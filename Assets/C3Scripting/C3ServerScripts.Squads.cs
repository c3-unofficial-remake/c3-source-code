// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Lua;
using Unity.Entities;

namespace C3Scripting
{
    // What a squad member's squad stands at beyond its component
    // (server.components.SquadRuntime): the hold out of 255 now, as the
    // squad's progress bar counts it, and whether the squad is aggressive.
    [C3LuaRecord]
    internal sealed class C3ScriptSquadStatus
    {
        public int Hold;
        public bool Aggressive;
    }

    internal sealed partial class C3ServerScripts
    {
        // The squad state of the living object with that ID, nil for none
        // such or one in no squad.
        [C3ScriptFunction("squads.status")]
        private C3ScriptSquadStatus? Status(double id)
        {
            Entity entity = Find(id);
            if (entity == Entity.Null || !Entities.HasComponent<C3SquadRuntime>(entity)) return null;
            C3SquadRuntime squad = Entities.GetComponentData<C3SquadRuntime>(entity);
            if (squad.SquadId == 0) return null;
            C3SquadSystem? squads = Server.World.GetExistingSystemManaged<C3SquadSystem>();
            return new C3ScriptSquadStatus
            {
                Hold = squad.HoldProgress(Clock.Tick),
                Aggressive = squads != null && squads.Squads.IsCreated &&
                    squads.Squads.TryGetValue(squad.SquadId, out C3SquadSystem.SquadStatus status) && status.Aggressive
            };
        }
    }
}
