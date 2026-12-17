// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Catalogs;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    // A fishing boat's catch since its last unload. Fraction carries the
    // part of a fish not yet caught (the original's order progress).
    [C3ScriptComponent]
    public struct C3FishingBoat : IComponentData
    {
        public int Load;
        public float Fraction;
        // A full boat whose leg to the port ended short tries again then.
        public ulong RetryTick;
    }

    // A unit that sails (water traversal); fleet systems query only these.
    public struct C3Ship : IComponentData
    {
        // The hull's height on the stock sea.
        public const float Waterline = 0f;
        // The stock sea field's height before applying the material offset.
        public const float SeaLevel = -0.5f;
    }

    public static class C3ShipConstruction
    {
        // A ship under construction at a port is rolled by the rules' ship
        // construction roll, and so is the ship it becomes. The original's
        // roll r turns the bow to Unity (-cos r, -sin r).
        public static float2 Facing(float rollDegrees)
        {
            float roll = math.radians(rollDegrees);
            return new float2(-math.cos(roll), -math.sin(roll));
        }
    }

    // A built port's water point (C3ConstructionPlacement.TryPortResourcePoint),
    // fixed once its construction completes: ships appear there and fishing
    // boats unload there. Water never changes, so neither does the point.
    [C3ScriptComponent]
    public struct C3PortWaterPoint : IComponentData
    {
        public float2 Point;
        // A port placed without open water in reach (a map port) has none
        // and builds nothing.
        public byte Valid;
    }

    // A ferry. A landing move ends facing the shore; if free land lies at its
    // landing point it opens its ladder and moors. Units board and leave
    // only a moored ferry, and any new order casts off.
    [C3ScriptComponent]
    public struct C3Transport : IComponentData
    {
        public byte Landing;
        public byte Moored;
        public ulong OpenTick;
        public float2 LandingPoint;
        public ulong NextExitTick;
        // Where the passengers were last moved to; they follow the hull in
        // steps, not every tick.
        public float2 PassengerAnchor;
    }

    // Aboard in boarding order. Each passenger carries C3Interior with this
    // ferry as its host.
    [InternalBufferCapacity(0)]
    [C3ScriptComponent]
    public struct C3TransportPassenger : IBufferElementData
    {
        public ulong UnitEntityId;
    }

    // Cross-owner ingress: a board command names the ferry; the transport
    // system walks the unit there and drops the marker.
    [C3ScriptComponent]
    public struct C3TransportBoarder : IComponentData
    {
        public ulong FerryEntityId;
        // Set once it stands at the landing point turning to the hull.
        public byte Turning;
    }

    // Seats held from the board order until the unit is aboard. A seat
    // lasts while its unit is this ferry's boarder or boarding corridor
    // walker.
    [InternalBufferCapacity(0)]
    [C3ScriptComponent]
    public struct C3TransportReservedBoarder : IBufferElementData
    {
        public ulong UnitEntityId;
    }

    // Visible walk between the shore marker and hull, before or after containment.
    [C3ScriptComponent]
    public struct C3TransportCorridor : IComponentData
    {
        public ulong HostEntityId;
        public uint GoalRevision;
        public byte Boarding;
    }

    // Replica's currently presented corridor host, sampled with its activity.
    public struct C3TransportRampWalker : IComponentData
    {
        public ulong HostEntityId;
    }

    // Replica's ferry it holds a place on and has yet to board, sampled with
    // its activity, so a ferry's panel counts those coming without a scan of
    // every unit.
    public struct C3TransportBoarding : IComponentData
    {
        public ulong FerryEntityId;
    }

    // Cross-owner ingress: Amount passengers of Product (any when invalid),
    // -1 for all, go ashore.
    [InternalBufferCapacity(0)]
    public struct C3TransportUnloadRequest : IBufferElementData
    {
        public C3NationUnitIndex Product;
        public int Amount;
    }

    // Passengers chosen to go ashore, one per exit delay.
    [InternalBufferCapacity(0)]
    [C3ScriptComponent]
    public struct C3TransportExit : IBufferElementData
    {
        public ulong UnitEntityId;
    }

    // A passenger queued in its ferry's exits: the panel no longer counts
    // it, as the original skips a passenger that requested to leave.
    public struct C3TransportLeaving : IComponentData
    {
    }
}
