// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Entities;

namespace C3World
{
    // A player's match result. The original keeps
    // victorystate none, win and lose and bleave for a player that
    // surrendered; Surrendered is the original's lose with bleave.
    public enum C3PlayerResult : byte { Playing, Defeated, Surrendered, Victorious }

    public readonly struct C3PlayerResultEntry : IEquatable<C3PlayerResultEntry>
    {
        public C3PlayerResultEntry(PlayerSlotId slot, C3PlayerResult result)
        {
            if (!slot.IsValid) throw new ArgumentOutOfRangeException(nameof(slot));
            if (!Enum.IsDefined(typeof(C3PlayerResult), result)) throw new ArgumentOutOfRangeException(nameof(result));
            Slot = slot;
            Result = result;
        }

        public PlayerSlotId Slot { get; }
        public C3PlayerResult Result { get; }

        public bool Equals(C3PlayerResultEntry other) => Slot == other.Slot && Result == other.Result;
        public override bool Equals(object? obj) => obj is C3PlayerResultEntry other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Slot, Result);
    }

    public static class C3PlayerResults
    {
        // The result of a slot; a slot that takes no part (neutral, the
        // mercenaries) plays on.
        public static C3PlayerResult Of(IReadOnlyList<C3PlayerResultEntry> results, PlayerSlotId slot)
        {
            foreach (C3PlayerResultEntry entry in results)
            {
                if (entry.Slot == slot) return entry.Result;
            }

            return C3PlayerResult.Playing;
        }

        // A set that controls nothing any more: every slot was defeated or
        // surrendered. Winners play on after the result (Continue).
        public static bool AllLost(IReadOnlyList<C3PlayerResultEntry> results, C3ControlSet slots)
        {
            if (slots.IsEmpty) return false;
            uint lost = 0;
            foreach (C3PlayerResultEntry entry in results)
            {
                if (entry.Result is C3PlayerResult.Defeated or C3PlayerResult.Surrendered && slots.Contains(entry.Slot))
                    lost |= C3ControlSet.Bit(entry.Slot.Value);
            }

            return lost == slots.Mask;
        }
    }

    // Server, on every player ledger but the mercenaries'. Written only by
    // C3MatchResultSystem.
    public struct C3PlayerMatchState : IComponentData
    {
        public C3PlayerResult Result;
        // The original's !bexists or bleave: out of the last-team check, and
        // the player's objects die in passes.
        public bool Out;
        // The original's bleave: the player surrendered. Its passes run at the
        // existence check's alive cadence.
        public bool Left;
        public ulong NextCheckTick;
        public ulong OutTickPlusOne;
    }

    // Server: match control enables it when the ledger's player surrenders;
    // C3MatchResultSystem consumes it on its next tick.
    public struct C3SurrenderRequest : IComponentData, IEnableableComponent
    {
    }

    // Server singleton: the world runs the original's existence check, which
    // the original skips while a scenario is active. Generated worlds
    // (Custom Game, LAN rooms) have it; map files are the original's
    // missions and do not.
    public struct C3EliminationRule : IComponentData
    {
        public bool AnyUnitKeepsAlive;
        // The rules' time limit (C3MatchRules.TimeLimitEndTick); zero
        // without one.
        public C3VictoryRule Victory;
        public ulong TimeLimitEndTick;
    }

    // Server, on every player ledger: the original's chances, out of the
    // 32768 of its random roll, that one state pass of a unit starves it in
    // a famine or turns a mercenary in a mutiny. World genesis sets them
    // from the match's Shortages rule and the rules' odds
    // (C3RuleCatalog.ShortageOdds).
    public struct C3ShortageOdds : IComponentData
    {
        public ushort Famine;
        public ushort Mutiny;
    }

    // The reserved mercenary player, past the last player slot: mercenaries
    // that mutiny go over to it. Every world has it as a participant
    // without a team, so it is everyone's enemy, in the colour past the
    // players'. It takes no part in match results and no player controls
    // it. Its slot and colour are ours, past the 16 players the original's
    // 12 grew to; its nation is the rules' mercenary nation.
    public static class C3MercenaryPlayer
    {
        public const string Name = "mercenaries";
        public static readonly PlayerSlotId Slot = new(21);
        public const byte Color = 16;

        public static bool Is(WorldParticipant participant) => participant.SlotId == Slot;

        public static IReadOnlyList<WorldParticipant> With(C3RuleCatalog rules, IReadOnlyList<WorldParticipant> participants)
        {
            List<WorldParticipant> result = new(participants.Count + 1);
            foreach (WorldParticipant participant in participants)
            {
                if (participant.SlotId == Slot)
                    throw new ArgumentException($"Slot {Slot} is reserved for the mercenaries.", nameof(participants));
                result.Add(participant);
            }

            // The mercenary-only country (C3MatchSetup) and its neutral colour past the 16 player colours.
            result.Add(new WorldParticipant(Slot, Name, rules.MercenaryNation, team: 0, color: Color));
            return result;
        }
    }
}
