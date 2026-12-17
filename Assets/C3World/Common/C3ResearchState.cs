// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using Unity.Entities;

namespace C3World
{
    public enum C3ResearchCommandKind : byte { Start = 1, Cancel = 2 }

    public readonly struct C3ResearchCommand
    {
        public C3ResearchCommand(WorldEntityId host, C3ResearchId research, C3ResearchCommandKind kind)
            : this(new[] { host }, research, kind) { }

        // Each host in order, as one command per host: an individual upgrade
        // starts on every selected host the player can still pay for.
        public C3ResearchCommand(WorldEntityId[] hosts, C3ResearchId research, C3ResearchCommandKind kind)
        {
            Hosts = hosts;
            Research = research;
            Kind = kind;
        }
        public WorldEntityId[] Hosts { get; }
        public C3ResearchId Research { get; }
        public C3ResearchCommandKind Kind { get; }
    }

    // Lives on the host, including completed individual levels. Production keeps
    // its own queue and stops advancing while this work item is present.
    [C3Catalogs.C3ScriptComponent]
    public struct C3ResearchHostState : IComponentData
    {
        public int IndividualLevel;
        // Individual upgrades of this host: summed attack pause percents and
        // added transport capacity.
        public int AttackRatePercent;
        public int AddedTransport;
        public C3ResearchIndex Research;
        public uint PaidByPlayerSlot;
        // The spending statistic a cancel takes back: the host may stop
        // being a mine while it researches.
        public C3ResourceStatistic PaidCategory;
        public ulong StartedTick;
        public ulong FinishTick;
        public bool IsWorking => Research.IsResolved;

        // The original multiplies the weapon pause by 1 + the summed percents.
        public readonly float AttackRate => 1 + AttackRatePercent / 100f;
    }

    public struct C3ResearchWorking : IComponentData, IEnableableComponent { }

    internal static class C3ResearchCommandCodec
    {
        public static void Marshal(C3ResearchCommand command, C3WorldCatalogs catalogs, ref C3WireWriter writer)
        {
            writer.WriteVarUInt32(checked((uint)command.Hosts.Length));
            foreach (WorldEntityId host in command.Hosts) writer.WriteVarUInt64(host.Value);
            C3CatalogWire.WriteResearch(ref writer, catalogs, command.Research);
            writer.WriteByte((byte)command.Kind);
        }

        internal static C3ResearchCommand Unmarshal(ref C3WireReader reader, C3WorldCatalogs catalogs)
        {
            uint count = reader.ReadVarUInt32();
            if (count == 0 || count > C3MatchRules.MaximumWorldObjects || count > reader.RemainingBytes)
                throw new C3WireFormatException("Invalid research host count.");
            var hosts = new WorldEntityId[count];
            for (int index = 0; index < hosts.Length; index++)
            {
                hosts[index] = new WorldEntityId(reader.ReadVarUInt64());
                if (!hosts[index].IsValid) throw new C3WireFormatException("Invalid research command.");
            }
            C3ResearchId research = C3CatalogWire.ReadResearch(ref reader, catalogs);
            byte kind = reader.ReadByte();
            reader.EnsureComplete();
            if (kind is not (1 or 2))
                throw new C3WireFormatException("Invalid research command.");
            return new C3ResearchCommand(hosts, research, (C3ResearchCommandKind)kind);
        }
    }
}
