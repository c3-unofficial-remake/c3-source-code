// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;

namespace C3World
{
    public readonly struct C3ResourceTransferCommand
    {
        public C3ResourceTransferCommand(PlayerSlotId recipient, C3ResourceKind resource, int amount)
        {
            Recipient = recipient;
            Resource = resource;
            Amount = amount;
        }

        public PlayerSlotId Recipient { get; }
        public C3ResourceKind Resource { get; }
        public int Amount { get; }
        public bool IsValid => C3CountryCommand.IsValidTargetSlot(Recipient) &&
            Resource is >= C3ResourceKind.Food and <= C3ResourceKind.Coal && Amount >= 0;
    }

    // The match's rule, on the authority state.
    internal struct C3ResourceTransferPolicy : IComponentData
    {
        public C3ResourceTransferRule Rule;
    }

    // The blueprint team of a player, not mutable diplomacy or fog groups.
    internal struct C3ResourceTransferTeam : IComponentData
    {
        public byte Team;
    }

    internal static class C3ResourceTransferCodec
    {
        public static void Marshal(C3ResourceTransferCommand command, ref C3WireWriter writer)
        {
            writer.WriteVarUInt32(command.Recipient.Value);
            writer.WriteByte((byte)command.Resource);
            writer.WriteInt32(command.Amount);
        }

        public static C3ResourceTransferCommand Read(ref C3WireReader reader)
        {
            var command = new C3ResourceTransferCommand(new PlayerSlotId(C3CountryCommand.ReadTargetSlot(ref reader)),
                (C3ResourceKind)reader.ReadByte(), reader.ReadInt32());
            reader.EnsureComplete();
            if (!command.IsValid) throw new C3WireFormatException("Invalid resource transfer.");
            return command;
        }
    }
}
