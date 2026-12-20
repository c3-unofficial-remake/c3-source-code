// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;

namespace C3World
{
    public static class C3RecordedPlayerCommandDecoder
    {
        public static C3PlayerOrderIntent Decode(this C3RecordedPlayerCommand record, C3WorldCatalogs catalogs)
        {
            try { return Read(record, catalogs); }
            catch (ArgumentOutOfRangeException) { throw new C3WireFormatException("A recorded order identity is outside its valid range."); }
        }

        private static C3PlayerOrderIntent Read(C3RecordedPlayerCommand record, C3WorldCatalogs catalogs)
        {
            C3WireReader reader = new(record.EncodedCommand.Span);
            reader.ReadVarUInt64();
            PlayerSlotId? slot = record.Kind is C3PlayerCommandKind.Construct or C3PlayerCommandKind.Production or
                C3PlayerCommandKind.Research or C3PlayerCommandKind.MarketTrade or C3PlayerCommandKind.ResourceTransfer
                    ? new PlayerSlotId(C3CountryCommand.ReadTargetSlot(ref reader)) : null;
            switch (record.Kind)
            {
                case C3PlayerCommandKind.Move:
                    return new C3PlayerOrderIntent<C3MoveFormationCommand>(record.RequestId, slot, C3MoveFormationCommandCodec.Unmarshal(ref reader));
                case C3PlayerCommandKind.Attack:
                    return new C3PlayerOrderIntent<C3AttackEntitiesCommand>(record.RequestId, slot, C3AttackEntitiesCommandCodec.Unmarshal(ref reader));
                case C3PlayerCommandKind.Combat:
                    return new C3PlayerOrderIntent<C3CombatEntitiesCommand>(record.RequestId, slot, C3CombatEntitiesCommandCodec.Unmarshal(ref reader));
                case C3PlayerCommandKind.Gather:
                    return new C3PlayerOrderIntent<C3GatherEntitiesCommand>(record.RequestId, slot, C3GatherEntitiesCommandCodec.Unmarshal(ref reader));
                case C3PlayerCommandKind.Delete:
                    return new C3PlayerOrderIntent<C3DeleteEntitiesCommand>(record.RequestId, slot, C3DeleteEntitiesCommandCodec.Unmarshal(ref reader));
                case C3PlayerCommandKind.Construct:
                    return new C3PlayerOrderIntent<C3ConstructBuildingCommand>(record.RequestId, slot, C3ConstructBuildingCommandCodec.Unmarshal(ref reader, catalogs));
                case C3PlayerCommandKind.Production:
                    return new C3PlayerOrderIntent<C3ProductionCommand>(record.RequestId, slot, C3ProductionCommandCodec.Unmarshal(ref reader, catalogs));
                case C3PlayerCommandKind.Research:
                    return new C3PlayerOrderIntent<C3ResearchCommand>(record.RequestId, slot, C3ResearchCommandCodec.Unmarshal(ref reader, catalogs));
                case C3PlayerCommandKind.MarketTrade:
                    return new C3PlayerOrderIntent<C3MarketTradeCommand>(record.RequestId, slot, C3MarketCodec.UnmarshalTrade(ref reader));
                case C3PlayerCommandKind.ResourceTransfer:
                    return new C3PlayerOrderIntent<C3ResourceTransferCommand>(record.RequestId, slot, C3ResourceTransferCodec.Read(ref reader));
                case C3PlayerCommandKind.CancelConstruction:
                {
                    WorldEntityId host = new(reader.ReadVarUInt64());
                    reader.EnsureComplete();
                    if (!host.IsValid) throw new C3WireFormatException("The cancellation host is invalid.");
                    return new C3PlayerOrderIntent<C3CancelConstructionOrder>(record.RequestId, slot, new C3CancelConstructionOrder(host));
                }
                case C3PlayerCommandKind.CreateSquad:
                {
                    WorldEntityId officer = new(reader.ReadVarUInt64());
                    int formation = reader.ReadInt32();
                    C3NationUnitId troop = C3CatalogWire.ReadObject(ref reader, catalogs);
                    WorldEntityId[] members = C3SquadMembersCodec.Read(ref reader);
                    reader.EnsureComplete();
                    if (!officer.IsValid || formation <= 0) throw new C3WireFormatException("The squad creation is invalid.");
                    return new C3PlayerOrderIntent<C3CreateSquadOrder>(record.RequestId, slot,
                        new C3CreateSquadOrder(officer, formation, troop, members));
                }
                default: throw new C3WireFormatException("The recorded command kind is invalid.");
            }
        }
    }
}

