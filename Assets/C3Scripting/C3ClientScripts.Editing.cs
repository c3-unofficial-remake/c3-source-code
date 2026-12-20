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

        // In the map editor, runs the world's simulation, so orders and
        // combat go on, or holds it as Edit holds it; a runtime that ran it
        // holds it again as it ends.
        [C3ScriptFunction("editing.simulate")]
        private void Simulate(bool running)
        {
            Staged("editing.simulate");
            OfflineMatch match = Edited ?? throw new C3LuaException("client.editing.simulate: this match is no map editor's.");
            Simulate(match, running);
        }

        // Runs the editor's simulation, as a scenario's map applied to it plays.
        internal void Simulate(OfflineMatch match, bool running = true)
        {
            match.SetEditing(!running);
            match.Client.Editing.Tools = !running;
            simulating = running ? match : null;
        }

        // The map editor's match this client is, if it is one.
        private OfflineMatch? Edited => UnityEngine.Object.FindFirstObjectByType<C3Presentation.C3UIHost>()?.Session.MapEditor.Match is { } edited &&
            edited.Client == client ? edited : null;

        private OfflineMatch? simulating;

        // Leaves a simulation this runtime ran running past its end (the
        // editor bar's Resume after an error).
        internal void KeepSimulation() => simulating = null;

        // Holds a simulation this runtime ran (Simulate).
        private void HoldSimulation()
        {
            if (simulating is { State: C3MatchState.Active } match)
            {
                match.SetEditing(true);
                match.Client.Editing.Tools = true;
            }
            simulating = null;
        }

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
