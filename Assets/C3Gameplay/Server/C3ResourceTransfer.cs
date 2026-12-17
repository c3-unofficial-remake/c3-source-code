// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3World;
using Unity.Entities;

namespace C3Gameplay
{
    internal struct C3ScheduledResourceTransfer : IComponentData
    {
        public uint Sender;
        public uint Recipient;
        public C3ResourceKind Resource;
        public int Amount;
    }

    internal static class C3ResourceTransfer
    {
        public static bool Enqueue(EntityManager entities, uint sender, C3ResourceTransferCommand command,
            ulong tick, ref C3AuthorityCommandSequence sequence, C3ReplyAddress reply)
        {
            if (!command.IsValid || sequence.Next == ulong.MaxValue) return false;
            C3ScheduledCommands.Enqueue(
                entities,
                tick,
                ref sequence,
                C3AuthorityCommandKind.ResourceTransfer,
                new C3ScheduledResourceTransfer
                {
                    Sender = sender, Recipient = command.Recipient.Value, Resource = command.Resource,
                    Amount = command.Amount
                }, reply: reply);
            return true;
        }

        public static C3EconomyBlockReason Apply(EntityManager entities, C3ScheduledResourceTransfer command, ulong tick)
        {
            if (command.Sender == command.Recipient ||
                !C3EconomyAuthority.TryGetPlayer(entities, command.Sender, out Entity sender, out var senderEconomy) ||
                !C3EconomyAuthority.TryGetPlayer(entities, command.Recipient, out Entity recipient, out var recipientEconomy))
                return C3EconomyBlockReason.Disabled;
            if (entities.HasComponent<C3PlayerMatchState>(sender) &&
                entities.GetComponentData<C3PlayerMatchState>(sender).Out)
                return C3EconomyBlockReason.Disabled;
            // The mercenaries keep a ledger but are no match player.
            if (!entities.HasComponent<C3PlayerMatchState>(recipient)) return C3EconomyBlockReason.Disabled;
            using (EntityQuery policies = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ResourceTransferPolicy>()))
            {
                byte team = entities.GetComponentData<C3ResourceTransferTeam>(sender).Team;
                bool allowed = policies.GetSingleton<C3ResourceTransferPolicy>().Rule switch
                {
                    C3ResourceTransferRule.Disabled => false,
                    C3ResourceTransferRule.Allies =>
                        team != 0 && entities.GetComponentData<C3ResourceTransferTeam>(recipient).Team == team,
                    C3ResourceTransferRule.Everyone => true,
                    _ => throw new ArgumentOutOfRangeException(nameof(command))
                };
                if (!allowed) return C3EconomyBlockReason.Disabled;
            }
            var debit = entities.GetComponentData<C3PlayerResourceLedger>(sender);
            var credit = entities.GetComponentData<C3PlayerResourceLedger>(recipient);
            int amount = Math.Max(0, Math.Min(command.Amount, debit.Available(command.Resource)));
            if (amount == 0) return C3EconomyBlockReason.None;
            if ((long)credit.Available(command.Resource) + amount > int.MaxValue)
                return C3EconomyBlockReason.ResourceCapacity;
            debit.DebitUpTo(command.Resource, amount);
            credit.Credit(command.Resource, amount);
            senderEconomy.Statistics.ChangeResource(C3ResourceStatistic.Sent, command.Resource, amount);
            recipientEconomy.Statistics.ChangeResource(C3ResourceStatistic.Received, command.Resource, amount);
            entities.SetComponentData(sender, debit);
            entities.SetComponentData(recipient, credit);
            C3EconomyAuthority.MarkResourcesDirty(entities, sender, tick);
            C3EconomyAuthority.MarkResourcesDirty(entities, recipient, tick);
            C3GameplayEventQueueCommands.Emit(entities, new C3GameplayEvent
            {
                Tick = tick, Kind = C3GameplayEventKind.ResourcesTransferred,
                OwnerSlot = command.Sender, OtherSlot = command.Recipient,
                Resource = command.Resource, Amount = amount
            });
            return C3EconomyBlockReason.None;
        }
    }
}
