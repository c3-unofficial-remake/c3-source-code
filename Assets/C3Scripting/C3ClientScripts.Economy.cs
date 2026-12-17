// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Lua;
using C3Replication;
using C3World;
using Unity.Entities;

namespace C3Scripting
{
    // A reply of the server's economy to one of the player's commands:
    // its request, why it refused (None when it ran), the placement rule a
    // refused site broke (Valid for none) and the tick it ran at.
    [C3LuaRecord]
    internal sealed class C3ScriptEconomyReply
    {
        public double Request;
        public string Reason = string.Empty;
        public string Placement = string.Empty;
        public double Tick;
    }

    internal sealed partial class C3ClientScripts
    {
        // The market's rates as the player's client last heard them.
        [C3ScriptFunction("economy.market")]
        private C3ScriptMarket Market()
        {
            using EntityQuery query = Entities.CreateEntityQuery(ComponentType.ReadOnly<C3MarketRates>());
            return C3ScriptMarket.Of(query.GetSingleton<C3MarketRates>(), C3WorldCatalogAccess.Get(Entities).Market);
        }

        // The player's shortages and population as its client last heard them.
        [C3ScriptFunction("economy.state")]
        private C3ScriptEconomyState State() => C3ScriptEconomyReads.State(Own("client.economy.state"));

        // Why the player may not produce or build the "country/object"
        // definition now, as its menus show it; nil when it may.
        [C3ScriptFunction("economy.access")]
        private string? Access(string definition) =>
            C3ScriptEconomyReads.Access(Own("client.economy.access"), C3WorldCatalogAccess.Get(Entities), definition,
                "client.economy.access");

        // The "country/research" research's availability to the player:
        // Locked, Available or Completed.
        [C3ScriptFunction("economy.research")]
        private string Research(string research) =>
            C3ScriptEconomyReads.Research(Own("client.economy.research"), C3WorldCatalogAccess.Get(Entities), research,
                "client.economy.research");

        // The "country/object" definition's weapon (from 1) as the player's
        // research and the match rules leave it; nil past its last.
        [C3ScriptFunction("economy.weapon")]
        private C3ScriptWeaponStats? Weapon(string definition, int index) =>
            C3ScriptEconomyReads.Weapon(Own("client.economy.weapon"), C3WorldCatalogAccess.Get(Entities), definition, index,
                "client.economy.weapon");

        // The server economy's replies to the player's commands the client
        // holds, oldest first.
        [C3ScriptFunction("economy.replies")]
        private List<C3ScriptEconomyReply> Replies()
        {
            var answer = new List<C3ScriptEconomyReply>();
            using EntityQuery query = Entities.CreateEntityQuery(ComponentType.ReadOnly<C3EconomyCommandResult>());
            if (query.IsEmptyIgnoreFilter) return answer;
            foreach (C3EconomyCommandResult reply in Entities.GetBuffer<C3EconomyCommandResult>(query.GetSingletonEntity(), true))
                answer.Add(new C3ScriptEconomyReply
                {
                    Request = reply.RequestId, Reason = reply.Reason.ToString(), Placement = reply.Placement.ToString(), Tick = reply.Tick
                });
            return answer;
        }

        private C3PlayerEconomyState Own(string call) =>
            C3ClientReplicationReceiveSystem.LocalEconomyOf(Entities)?.Player ?? throw new C3LuaException($"{call}: no economy has arrived.");
    }
}
