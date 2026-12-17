// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Bot;
using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Mathematics;

namespace C3Scripting
{
    internal sealed partial class C3ClientScripts
    {
        // Asks the server, as the cheats' players window does, to let the
        // player control the side in that slot; false where the match takes
        // no cheats from it.
        [C3ScriptFunction("editing.control")]
        private bool Control(int slot) => Client.Editing.ControlSide(new PlayerSlotId((uint)slot));

        // Asks the server, as the cheats' palette does, to place the
        // "country/object" definition finished at the point for the side the
        // player controls, turned to the facing (degrees, the placement's own
        // when left out); false where the match takes no cheats from it.
        [C3ScriptFunction("editing.place")]
        private bool Place(string definition, float2 point, float? facing)
        {
            if (!C3BotNames.TryParse(definition, out C3NationUnitId id))
                throw new C3LuaException($"client.editing.place: \"{definition}\" is no country/object name.");
            return facing is { } turn ? Client.Editing.Place(id, point, turn) : Client.Editing.Place(id, point);
        }
    }
}
