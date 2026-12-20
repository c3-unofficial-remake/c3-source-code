// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Lua;
using C3Objects;
using C3Presentation;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3Scripting
{
    // A formation the HUD's formations list shows: its squad, how many
    // soldiers it counts and whether it is selected.
    [C3LuaRecord]
    internal sealed class C3ScriptHudFormation
    {
        public double Id;
        public int Count;
        public bool Selected;
    }

    internal sealed partial class C3ClientScripts
    {
        private C3FormationCommandController Orders => view.Orders() is { } orders
            ? orders
            : throw new C3LuaException("This match takes no orders from a pointer.");

        // Moves the game's virtual mouse onto the ground point, as the screen
        // shows it, with no button held; the game reads it from its next frame.
        [C3ScriptFunction("input.point")]
        private void Point(float2 at)
        {
            Staged("input.point");
            Point(at, string.Empty);
        }

        // The same with the button ("left" or "right") held.
        [C3ScriptFunction("input.point")]
        private void Point(float2 at, string button)
        {
            Staged("input.point");
            if (button is not ("" or "left" or "right")) throw new C3LuaException($"input.point: no button is named {button}.");
            Camera screen = view.Screen() is { } camera && camera != null
                ? camera
                : throw new C3LuaException("This match shows no screen to point at.");
            float height = view.Rig() is { Ground: { } ground } ? ground.Height(at.x, at.y) : 0f;
            Vector2 position = screen.WorldToScreenPoint(new Vector3(at.x, height, at.y));
            Driver().Pointer(position, button == "left", button == "right");
            pressedAt = button.Length > 0 ? position : null;
        }

        // The cells the move preview shows on the ground, while it shows any.
        [C3ScriptFunction("orders.preview")]
        private List<float2> Preview()
        {
            var answer = new List<float2>();
            if (Orders.feedback is { } feedback)
                foreach (Matrix4x4 cell in feedback.ShownCells)
                    answer.Add(new float2(cell.m03, cell.m23));
            return answer;
        }

        // A right click on the minimap where it shows the point: the
        // selection's move there, as the player's.
        [C3ScriptFunction("hud.minimap")]
        private void Minimap(float2 at)
        {
            var terrain = Client.Bootstrap?.Blueprint.Terrain ?? throw new C3LuaException("The match has not arrived yet.");
            Orders.OrderToMinimap(new Vector2(at.x / terrain.Width + 0.5f, at.y / terrain.Height + 0.5f), append: false);
        }

        // The HUD's formations list as it shows now.
        [C3ScriptFunction("hud.formations")]
        private List<C3ScriptHudFormation> Formations()
        {
            UnitControlView shown = Hud;
            Client.World.GetExistingSystemManaged<C3SelectionUiSystem>()?.RefreshFormations();
            var answer = new List<C3ScriptHudFormation>();
            foreach (var formation in shown.Formations)
                answer.Add(new C3ScriptHudFormation { Id = formation.Id, Count = formation.Count, Selected = formation.Selected });
            return answer;
        }

        // The server's answers to this client's squad commands, oldest first:
        // each a C3SquadCreationResult's name.
        [C3ScriptFunction("squads.replies")]
        private List<string> SquadReplies()
        {
            EntityManager entities = Entities;
            var answer = new List<string>();
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3SquadCommandResult>());
            if (query.IsEmptyIgnoreFilter) return answer;
            foreach (C3SquadCommandResult reply in entities.GetBuffer<C3SquadCommandResult>(query.GetSingletonEntity(), isReadOnly: true))
                answer.Add(reply.Result.ToString());
            return answer;
        }
    }
}
