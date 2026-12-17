// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3World
{
    // Slot zero marks an envelope on the ordered state lane. Replays and
    // match files hold the assembled state, without its transport envelope.
    internal sealed class C3StatisticsChunks
    {
        public const int DataBytes = 64 * 1024;
        public const int MaximumStateBytes = C3StatisticsHistory.MaximumBytes +
            C3StatisticsState.MaximumUnits * 20 + C3PlayerStatistics.MaximumUpgrades * 20 + 1024;

        private byte[]? pending;
        private uint owner;
        private uint sequence;
        private int received;

        public static void Write(ref C3WireWriter writer, uint slot, uint sequence, ReadOnlySpan<byte> payload, int offset)
        {
            writer.Clear();
            writer.WriteByte(0);
            writer.WriteVarUInt32(slot);
            writer.WriteVarUInt32(sequence);
            writer.WriteVarUInt32((uint)payload.Length);
            writer.WriteVarUInt32((uint)offset);
            writer.WriteBytes(payload.Slice(offset, Math.Min(DataBytes, payload.Length - offset)));
        }

        public bool Accept(ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> state)
        {
            state = default;
            try
            {
                var reader = new C3WireReader(packet);
                uint slot = reader.ReadVarUInt32();
                if (slot != 0)
                {
                    if (pending != null || slot > C3ControlSet.MaximumSlot || packet.Length > DataBytes)
                        throw Invalid();
                    state = packet;
                    return true;
                }

                slot = reader.ReadVarUInt32();
                uint id = reader.ReadVarUInt32();
                uint size = reader.ReadVarUInt32();
                uint offset = reader.ReadVarUInt32();
                if (slot is 0 or > C3ControlSet.MaximumSlot || size is <= DataBytes or > MaximumStateBytes ||
                    offset >= size || reader.RemainingBytes != Math.Min(DataBytes, (int)(size - offset)))
                    throw Invalid();
                if (offset == 0)
                {
                    if (pending != null) throw Invalid();
                    pending = new byte[size];
                    owner = slot;
                    sequence = id;
                }
                if (pending == null || owner != slot || sequence != id || pending.Length != size || offset != received)
                    throw Invalid();

                int count = reader.RemainingBytes;
                reader.ReadSpan(count).CopyTo(pending.AsSpan(received));
                received += count;
                if (received < pending.Length) return false;
                if (C3StatisticsCodec.Slot(pending) != slot) throw Invalid();
                state = pending;
                Clear();
                return true;
            }
            catch (C3WireFormatException)
            {
                Clear();
                throw;
            }
        }

        public void Clear()
        {
            pending = null;
            received = 0;
        }

        private static C3WireFormatException Invalid() => new("The statistics chunk is invalid or out of order.");
    }
}
