// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Lua;
using C3World;
using Unity.Entities;

namespace C3Scripting
{
    // A player of the match as this client's roster shows it: its name, the
    // slots it controls (none for a spectator), whether it hosts and
    // whether it is connected.
    [C3LuaRecord]
    internal sealed class C3ScriptPlayer
    {
        public string Name = string.Empty;
        public List<int> Controls = new();
        public bool Host;
        public bool Connected;
    }

    // A command of this client's the server refused, wholly or in part: the
    // request it answers (client.match.request numbers them), why
    // (C3CommandRejectReason's name) and how many objects it refused.
    [C3LuaRecord]
    internal sealed class C3ScriptRejection
    {
        public double Request;
        public string Reason = string.Empty;
        public int Count;
    }

    internal sealed partial class C3ClientScripts
    {
        // The match's players in roster order.
        [C3ScriptFunction("match.players")]
        private List<C3ScriptPlayer> Players()
        {
            var answer = new List<C3ScriptPlayer>();
            foreach (C3RosterPlayer player in Client.Roster.Players)
            {
                var controls = new List<int>();
                foreach (PlayerSlotId slot in player.Controls.Slots) controls.Add((int)slot.Value);
                answer.Add(new C3ScriptPlayer { Name = player.Name, Controls = controls, Host = player.IsHost, Connected = player.Connected });
            }
            return answer;
        }

        // The number of this client's last command, as its rejection names it.
        [C3ScriptFunction("match.request")]
        private double Request() => Client.Commands.LastRequestId;

        // The commands the server refused this client, oldest first.
        [C3ScriptFunction("rejections")]
        private List<C3ScriptRejection> Rejections()
        {
            EntityManager entities = Entities;
            var answer = new List<C3ScriptRejection>();
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CommandRejection>());
            if (query.IsEmptyIgnoreFilter) return answer;
            foreach (C3CommandRejection rejection in entities.GetBuffer<C3CommandRejection>(query.GetSingletonEntity(), isReadOnly: true))
                answer.Add(new C3ScriptRejection { Request = rejection.RequestId, Reason = rejection.Reason.ToString(), Count = rejection.RejectedCount });
            return answer;
        }
    }
}
