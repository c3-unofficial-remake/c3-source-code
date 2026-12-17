// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using C3Bot;
using C3Lua;

namespace C3Scripting
{
    // A bot that plays a slot: the slot, its "package/type", how many turns
    // it thought and how many of them failed.
    [C3LuaRecord]
    internal sealed class C3ScriptBotSeat
    {
        public int Slot;
        public string Bot = string.Empty;
        public int Thinks;
        public int Failed;
    }

    internal sealed partial class C3ServerScripts
    {
        private C3BotSystem Bots => Server.World.GetExistingSystemManaged<C3BotSystem>()
            ?? throw new C3LuaException("This match seats no bots.");

        // The slot is played by an installed bot type ("<bot>/<difficulty>")
        // from the next turn on, in place of the bot that played it.
        [C3ScriptFunction("bots.seat")]
        private void SeatBot(int slot, string bot)
        {
            int separator = bot.IndexOf('/');
            string id = separator > 0 ? bot[..separator] : bot;
            string type = separator > 0 ? bot[(separator + 1)..] : string.Empty;
            C3BotAddon package = Server.Options.Install?.Addons is { } addons
                ? C3BotAddon.Configured(addons).FirstOrDefault(each => each.Id == id)
                    ?? throw new C3LuaException($"server.bots.seat: no bot addon {id} is installed.")
                : throw new C3LuaException("server.bots.seat: this server has no addons.");
            if (type.Length == 0) type = package.Types[0].Id;
            if (!package.Types.Any(each => each.Id == type || each.Id.EndsWith("/" + type, System.StringComparison.Ordinal)))
                throw new C3LuaException($"server.bots.seat: {id} has no bot type {type}.");
            Bots.Seat((uint)slot, package, type);
        }

        // The bots that play, by slot.
        [C3ScriptFunction("bots.seats")]
        private List<C3ScriptBotSeat> Seats()
        {
            var answer = new List<C3ScriptBotSeat>();
            foreach (C3LuaBot bot in Bots.Bots)
                answer.Add(new C3ScriptBotSeat
                {
                    Slot = (int)bot.Slot, Bot = bot.Seat.Package + "/" + bot.Seat.Type, Thinks = bot.Thinks, Failed = bot.FailedThinks
                });
            answer.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            return answer;
        }
    }
}
