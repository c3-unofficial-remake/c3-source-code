// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Bot;
using C3Gameplay;
using C3Lua;
using C3Replication;
using C3World;

namespace C3Scripting
{
    internal sealed partial class C3ClientScripts
    {
        // The player's combat and squad commands, as its panel gives them: a
        // combat command guards, captures, stops, fills or disbands squads or
        // sets a stance; nil for another kind.
        private static PlayerCommandSubmissionResult? Submit(PlayerCommandGateway commands, Command command,
            Func<ulong[], WorldEntityId[]> ids)
        {
            if (command.Combat is { } combat)
            {
                WorldEntityId[] members = ids(combat.UnitIds);
                WorldEntityId target = combat.TargetId == 0 ? default : new WorldEntityId(combat.TargetId);
                bool append = combat.Queue != C3OrderQueueMode.Replace;
                return combat.Kind switch
                {
                    C3CombatEntityCommandKind.Guard => commands.GuardEntities(members, target, append),
                    C3CombatEntityCommandKind.Capture => commands.CaptureEntities(members, target),
                    C3CombatEntityCommandKind.Stop => commands.StopUnits(members),
                    C3CombatEntityCommandKind.FillSquad => commands.FillSquads(members),
                    C3CombatEntityCommandKind.DisbandSquad => commands.DisbandSquads(members),
                    C3CombatEntityCommandKind.HoldPosition or C3CombatEntityCommandKind.ReleasePosition or
                        C3CombatEntityCommandKind.EnableAttack or C3CombatEntityCommandKind.DisableAttack or
                        C3CombatEntityCommandKind.CancelGuard => commands.SetCombatStance(members, combat.Kind),
                    _ => throw new C3LuaException($"client.submit takes no {combat.Kind} combat command.")
                };
            }
            if (command.CreateSquad is { } squad)
                return commands.CreateSquad(new WorldEntityId(squad.OfficerId), squad.Formation, Definition(squad.Troop));
            return null;
        }

        private static C3NationUnitId Definition(string name) => C3BotNames.TryParse(name, out C3NationUnitId id)
            ? id
            : throw new C3LuaException($"client.submit: \"{name}\" is no country/object name.");

        // The player's board, research and market commands, as its panels and
        // a right click on a moored ferry give them; nil for another kind.
        private PlayerCommandSubmissionResult? SubmitShips(PlayerCommandGateway commands, Command command,
            Func<ulong[], WorldEntityId[]> ids)
        {
            if (command.Board is { } board)
                return commands.BoardTransport(ids(board.UnitIds), new WorldEntityId(board.Ferry),
                    board.Queue != C3OrderQueueMode.Replace);
            if (command.Research != null)
            {
                var research = (C3ResearchCommand)C3BotService.Record(command, C3WorldCatalogAccess.Get(Entities));
                return commands.SubmitResearch(commands.OwnerOf(research.Hosts[0]), research.Hosts, research.Research, research.Kind);
            }
            if (command.MarketTrade != null)
                return commands.SubmitMarketTrade(Client.PrimarySlot,
                    (C3MarketTradeCommand)C3BotService.Record(command, C3WorldCatalogAccess.Get(Entities)));
            return null;
        }
    }
}
