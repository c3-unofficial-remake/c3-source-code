// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;

namespace C3World
{
    // Recorded in player views, so numbered apart from the network's
    // command packets: additive only.
    public enum C3PlayerCommandKind : byte
    {
        Move = 1,
        Attack = 2,
        Gather = 3,
        Combat = 4,
        Delete = 5,
        CreateSquad = 6,
        Construct = 7,
        CancelConstruction = 8,
        Production = 9,
        Research = 10,
        MarketTrade = 11,
        ResourceTransfer = 12
    }

    public abstract class C3PlayerOrderIntent
    {
        protected C3PlayerOrderIntent(ulong requestId, PlayerSlotId? targetSlot)
        {
            RequestId = requestId;
            TargetSlot = targetSlot;
        }
        public ulong RequestId { get; }
        public PlayerSlotId? TargetSlot { get; }
    }

    // The existing command contracts own the meaning of every field. A typed
    // payload preserves targets, queue modes and formation/economy parameters.
    public sealed class C3PlayerOrderIntent<T> : C3PlayerOrderIntent
    {
        internal C3PlayerOrderIntent(ulong requestId, PlayerSlotId? targetSlot, T command)
            : base(requestId, targetSlot) => Command = command;
        public T Command { get; }
    }

    public readonly struct C3CancelConstructionOrder
    {
        internal C3CancelConstructionOrder(WorldEntityId host) => Host = host;
        public WorldEntityId Host { get; }
    }

    public readonly struct C3CreateSquadOrder
    {
        internal C3CreateSquadOrder(WorldEntityId officer, int formation, C3NationUnitId troop,
            IReadOnlyList<WorldEntityId> members)
        { Officer = officer; FormationDefinitionId = formation; Troop = troop; Members = members; }
        public WorldEntityId Officer { get; }
        public int FormationDefinitionId { get; }
        public C3NationUnitId Troop { get; }
        // The troops and leaders the client recruited; none when the server
        // recruited.
        public IReadOnlyList<WorldEntityId> Members { get; }
    }

    // Lossless authority-received intent. These bytes are inspected with the
    // replay's catalogs; playback never submits them as gameplay commands.
    public sealed class C3RecordedPlayerCommand
    {
        private readonly byte[] payload;
        internal C3RecordedPlayerCommand(C3PlayerCommandKind kind, byte[] payload)
        {
            if (!Enum.IsDefined(typeof(C3PlayerCommandKind), kind))
                throw new C3WireFormatException("The recorded command kind is invalid.");
            C3WireReader reader = new(payload);
            RequestId = reader.ReadVarUInt64();
            if (RequestId == 0 || reader.RemainingBytes == 0)
                throw new C3WireFormatException("The recorded command is invalid.");
            Kind = kind;
            this.payload = payload;
        }
        public C3PlayerCommandKind Kind { get; }
        public ulong RequestId { get; }
        public ReadOnlyMemory<byte> EncodedCommand => payload;

    }
}

