// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // The ids of the original's log messages. A test asserts them against
    // the export's log_message domain. The text of each is the locale key
    // log.<name>: gui.txt for 1..19, misc.txt for the alarms.
    public enum C3LogMessage : byte
    {
        None,
        Famine,
        TerrainPreventsShot,
        ObstaclePreventsShot,
        NotEnoughResources,
        NotEnoughFarms,
        PopulationLimitReached,
        NoGoldToShoot,
        NoCoalOrIronToShoot,
        NoGold,
        UpgradeDone,
        Captured,
        BuildingDestroyed,
        BuildingBuilt,
        ShipBuilt,
        Custom,
        LowFood,
        LowGold,
        LowAmmunition,
        UnitInfo,
        AlarmAttack,
        AlarmCapture,
        AlarmAttacked,
        AlarmCaptured,
        // Not the original's: its gatherers idle with their load in
        // silence. Its text names the resource, under the locale key
        // ui.gather.nowhere_to_carry.<resource>.
        NowhereToCarry
    }

    // Notice and Warning are the original's two log styles; Error is this
    // project's client-side rejections (commands, speed, lobby).
    public enum C3NotificationKind : byte { Notice, Warning, Error }

    public static class C3LogMessages
    {
        // These are plain white; every other id is a warning that pulses
        // between white and red.
        public static C3NotificationKind Kind(C3LogMessage message) => message is
            C3LogMessage.UpgradeDone or C3LogMessage.BuildingBuilt or C3LogMessage.Custom or C3LogMessage.UnitInfo
            ? C3NotificationKind.Notice
            : C3NotificationKind.Warning;

        // The original's locale names each text 'log.' + its own name for the
        // id, which some of ours spell differently.
        public static string TextKey(C3LogMessage message) => "log." + message switch
        {
            C3LogMessage.ObstaclePreventsShot => "obstaclepreventshot",
            C3LogMessage.NotEnoughResources => "notenoughres",
            C3LogMessage.NoGoldToShoot => "cantshootnogold",
            C3LogMessage.NoCoalOrIronToShoot => "cantshootnocoaloriron",
            C3LogMessage.LowAmmunition => "lowshoot",
            _ => message.ToString().ToLowerInvariant()
        };

        // The callers that pass ballowdublicates=True: upgrades and lost
        // buildings.
        public static bool AllowsDuplicates(C3LogMessage message) =>
            message is C3LogMessage.UpgradeDone or C3LogMessage.BuildingDestroyed;
    }

    public enum C3NotificationSubject : byte
    {
        None,
        // An object definition.
        Object,
        // A research.
        Research,
        ObjectPair,
        ResourcesSent,
        ResourcesReceived,
        // A resource kind.
        Resource
    }

    // Server to every connection that controls the slot a logged fact
    // belongs to. The client composes the text in its own locale.
    public readonly struct C3NotificationMessage
    {
        public C3NotificationMessage(ulong tick, C3LogMessage message)
        {
            Tick = tick;
            Message = message;
            Subject = C3NotificationSubject.None;
            Object = default;
            OtherObject = default;
            Research = default;
            Position = default;
            PlayerSlot = default;
            Resource = default;
            Amount = 0;
            EntityId = 0;
            HasPlace = false;
        }

        public C3NotificationMessage(ulong tick, C3LogMessage message, float3 position) : this(tick, message)
        {
            Position = position;
            HasPlace = true;
        }

        private C3NotificationMessage(in C3NotificationMessage message, ulong entityId, float3 position)
        {
            this = message;
            EntityId = entityId;
            Position = position;
            HasPlace = true;
        }

        // Where the fact happened, and the object there if any, for the
        // feed's jump to it. Only facts about the receiver's own objects carry
        // one, so the place tells nothing the fog hides.
        public C3NotificationMessage WithPlace(ulong entityId, float3 position) => new(this, entityId, position);

        public C3NotificationMessage(ulong tick, C3LogMessage message, C3NationUnitId subject)
            : this(tick, message)
        {
            Subject = C3NotificationSubject.Object;
            Object = subject;
        }

        public C3NotificationMessage(ulong tick, C3LogMessage message, C3ResearchId subject)
            : this(tick, message)
        {
            Subject = C3NotificationSubject.Research;
            Research = subject;
        }

        public C3NotificationMessage(ulong tick, C3LogMessage message, C3NationUnitId subject,
            C3NationUnitId otherObject) : this(tick, message, subject)
        {
            Subject = C3NotificationSubject.ObjectPair;
            OtherObject = otherObject;
        }

        public C3NotificationMessage(ulong tick, C3LogMessage message, C3ResourceKind resource)
            : this(tick, message)
        {
            Subject = C3NotificationSubject.Resource;
            Resource = resource;
        }

        public ulong Tick { get; }
        public C3NotificationMessage(ulong tick, bool sent, PlayerSlotId player, C3ResourceKind resource, int amount)
            : this(tick, C3LogMessage.Custom)
        {
            Subject = sent ? C3NotificationSubject.ResourcesSent : C3NotificationSubject.ResourcesReceived;
            PlayerSlot = player;
            Resource = resource;
            Amount = amount;
        }

        public PlayerSlotId PlayerSlot { get; }
        public C3ResourceKind Resource { get; }
        public int Amount { get; }
        public C3LogMessage Message { get; }
        public C3NotificationSubject Subject { get; }
        public C3NationUnitId Object { get; }
        public C3NationUnitId OtherObject { get; }
        public C3ResearchId Research { get; }
        public bool HasPlace { get; }
        public float3 Position { get; }
        // 0 for a place without an object.
        public ulong EntityId { get; }
    }

    // The subject goes as its catalog position (C3CatalogWire).
    internal static class C3NotificationCodec
    {
        public static void Marshal(in C3NotificationMessage message, C3WorldCatalogs catalogs, ref C3WireWriter writer)
        {
            writer.WriteVarUInt64(message.Tick);
            writer.WriteByte((byte)message.Message);
            writer.WriteByte((byte)message.Subject);
            if (message.Subject is C3NotificationSubject.Object or C3NotificationSubject.ObjectPair)
                C3CatalogWire.WriteObject(ref writer, catalogs, message.Object);
            else if (message.Subject == C3NotificationSubject.Research)
                C3CatalogWire.WriteResearch(ref writer, catalogs, message.Research);
            if (message.Subject == C3NotificationSubject.ObjectPair)
                C3CatalogWire.WriteObject(ref writer, catalogs, message.OtherObject);
            if (message.Subject is C3NotificationSubject.ResourcesSent or C3NotificationSubject.ResourcesReceived)
            {
                writer.WriteVarUInt32(message.PlayerSlot.Value);
                writer.WriteByte((byte)message.Resource);
                writer.WriteInt32(message.Amount);
            }
            if (message.Subject == C3NotificationSubject.Resource)
                writer.WriteByte((byte)message.Resource);
            writer.WriteBoolean(message.HasPlace);
            if (!message.HasPlace) return;
            writer.WriteFloat3(message.Position);
            writer.WriteVarUInt64(message.EntityId);
        }

        public static C3NotificationMessage Unmarshal(ref C3WireReader reader, C3WorldCatalogs catalogs)
        {
            ulong tick = reader.ReadVarUInt64();
            C3LogMessage parsed = reader.ReadEnum<C3LogMessage>("notification message");
            if (parsed == C3LogMessage.None)
                throw new C3WireFormatException("The notification message is unknown.");

            C3NotificationMessage result = (C3NotificationSubject)reader.ReadByte() switch
            {
                C3NotificationSubject.None => new C3NotificationMessage(tick, parsed),
                C3NotificationSubject.Object => new C3NotificationMessage(
                    tick, parsed, C3CatalogWire.ReadObject(ref reader, catalogs)),
                C3NotificationSubject.Research => new C3NotificationMessage(
                    tick, parsed, C3CatalogWire.ReadResearch(ref reader, catalogs)),
                C3NotificationSubject.ObjectPair => new C3NotificationMessage(
                    tick, parsed, C3CatalogWire.ReadObject(ref reader, catalogs),
                    C3CatalogWire.ReadObject(ref reader, catalogs)),
                C3NotificationSubject.ResourcesSent => ReadTransfer(tick, true, parsed, ref reader),
                C3NotificationSubject.ResourcesReceived => ReadTransfer(tick, false, parsed, ref reader),
                C3NotificationSubject.Resource => new C3NotificationMessage(
                    tick, parsed, reader.ReadEnum<C3ResourceKind>("notification resource")),
                _ => throw new C3WireFormatException("The notification subject is invalid.")
            };
            if (reader.ReadBoolean())
            {
                float3 position = reader.ReadFloat3();
                if (!math.all(math.isfinite(position)))
                    throw new C3WireFormatException("The notification place is invalid.");
                result = result.WithPlace(reader.ReadVarUInt64(), position);
            }
            reader.EnsureComplete();
            return result;
        }

        private static C3NotificationMessage ReadTransfer(ulong tick, bool sent, C3LogMessage message, ref C3WireReader reader)
        {
            var player = new PlayerSlotId(C3CountryCommand.ReadTargetSlot(ref reader));
            C3ResourceKind resource = reader.ReadEnum<C3ResourceKind>("notification resource");
            int amount = reader.ReadInt32();
            if (message != C3LogMessage.Custom || amount <= 0)
                throw new C3WireFormatException("The resource transfer notification is invalid.");
            return new C3NotificationMessage(tick, sent, player, resource, amount);
        }
    }

    // The client's received notifications until the HUD shows them, held
    // until the presented view reaches their tick.
    [InternalBufferCapacity(8)]
    public struct C3Notification : IBufferElementData
    {
        public ulong Tick;
        public C3LogMessage Message;
        public C3NotificationSubject Subject;
        public C3NationUnitIndex Object;
        public C3NationUnitIndex OtherObject;
        public C3ResearchIndex Research;
        public float3 Position;
        public PlayerSlotId PlayerSlot;
        public C3ResourceKind Resource;
        public int Amount;
        public bool HasPlace;
        public ulong EntityId;
    }
}
