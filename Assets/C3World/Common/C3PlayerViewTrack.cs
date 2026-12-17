// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Mathematics;

namespace C3World
{
    // The quote includes the player's pending trades and available stock;
    // the spectator's exchange table alone cannot reconstruct what they saw.
    public readonly struct C3PlayerMarketView : IEquatable<C3PlayerMarketView>
    {
        public C3PlayerMarketView(C3ResourceKind sell, C3ResourceKind buy, int amount, int quote)
        { Sell = sell; Buy = buy; Amount = amount; Quote = quote; }

        public C3ResourceKind Sell { get; }
        public C3ResourceKind Buy { get; }
        public int Amount { get; }
        public int Quote { get; }
        public bool Equals(C3PlayerMarketView other) =>
            Sell == other.Sell && Buy == other.Buy && Amount == other.Amount && Quote == other.Quote;
        public override bool Equals(object? other) => other is C3PlayerMarketView view && Equals(view);
        public override int GetHashCode() => HashCode.Combine(Sell, Buy, Amount, Quote);
    }

    // The formation shape chosen for a free officer (-1: none) and how far
    // its size is decreased.
    public readonly struct C3PlayerFormationChoice : IEquatable<C3PlayerFormationChoice>
    {
        public C3PlayerFormationChoice(int shape, int decrease) { Shape = shape; Decrease = decrease; }

        public int Shape { get; }
        public int Decrease { get; }
        public bool Equals(C3PlayerFormationChoice other) => Shape == other.Shape && Decrease == other.Decrease;
        public override bool Equals(object? other) => other is C3PlayerFormationChoice choice && Equals(choice);
        public override int GetHashCode() => HashCode.Combine(Shape, Decrease);
    }

    // The part of the map the player's minimap shows, in 1/65535 of the
    // map from its left and bottom edge: the whole map is 0, 0, 65535.
    public readonly struct C3PlayerMinimapView : IEquatable<C3PlayerMinimapView>
    {
        public C3PlayerMinimapView(ushort x, ushort y, ushort size) { X = x; Y = y; Size = size; }

        public static C3PlayerMinimapView Whole => new(0, 0, ushort.MaxValue);
        public static C3PlayerMinimapView Of(UnityEngine.Rect view) => new(Part(view.x), Part(view.y), Part(view.width));
        public UnityEngine.Rect Rect => new(X / (float)ushort.MaxValue, Y / (float)ushort.MaxValue,
            Size / (float)ushort.MaxValue, Size / (float)ushort.MaxValue);
        private static ushort Part(float share) => (ushort)UnityEngine.Mathf.RoundToInt(UnityEngine.Mathf.Clamp01(share) * ushort.MaxValue);
        public ushort X { get; }
        public ushort Y { get; }
        public ushort Size { get; }
        public bool Valid => Size > 0 && X + Size <= ushort.MaxValue && Y + Size <= ushort.MaxValue;
        public bool Equals(C3PlayerMinimapView other) => X == other.X && Y == other.Y && Size == other.Size;
        public override bool Equals(object? other) => other is C3PlayerMinimapView view && Equals(view);
        public override int GetHashCode() => HashCode.Combine(X, Y, Size);
    }

    public enum C3PlayerPlanKind : byte { Unit, Building, Research }

    // One item of the player's plan queue: what to make, by its
    // match catalog number (a C3NationUnitIndex's value for a unit or a
    // building, a research's number for a research), how many more, and
    // whether it stays once made.
    public struct C3PlayerPlanItem : IEquatable<C3PlayerPlanItem>
    {
        public C3PlayerPlanKind Kind;
        [C3Wire(C3WireEncoding.Var)] public uint Definition;
        [C3Wire(C3WireEncoding.Var)] public int Count;
        public bool Pinned;

        public readonly bool Equals(C3PlayerPlanItem other) => Kind == other.Kind && Definition == other.Definition &&
            Count == other.Count && Pinned == other.Pinned;
        public override readonly bool Equals(object? other) => other is C3PlayerPlanItem item && Equals(item);
        public override readonly int GetHashCode() => HashCode.Combine(Kind, Definition, Count, Pinned);
    }

    // Private presentation state, separate from the authoritative world feed.
    public struct C3PlayerCamera
    {
        public C3PlayerCamera(float3 position, quaternion rotation, float fieldOfView,
            bool orthographic, float orthographicSize, float focalLength = 0, float depthOfView = 0,
            float nearClipPlane = .3f, float farClipPlane = 1000)
        {
            Position = position;
            Rotation = rotation;
            FieldOfView = fieldOfView;
            Orthographic = orthographic;
            OrthographicSize = orthographicSize;
            FocalLength = focalLength;
            DepthOfView = depthOfView;
            NearClipPlane = nearClipPlane;
            FarClipPlane = farClipPlane;
        }

        public float3 Position;
        public quaternion Rotation;
        public float FieldOfView;
        public bool Orthographic;
        public float OrthographicSize;
        public float FocalLength;
        public float DepthOfView;
        public float NearClipPlane;
        public float FarClipPlane;

        internal readonly void Write(ref C3WireWriter writer)
        {
            writer.WriteFloat3(Position);
            writer.WriteQuaternion(Rotation);
            writer.WriteFloat(FieldOfView);
            writer.WriteByte(Orthographic ? (byte)1 : (byte)0);
            writer.WriteFloat(OrthographicSize);
            writer.WriteFloat(FocalLength);
            writer.WriteFloat(DepthOfView);
            writer.WriteFloat(NearClipPlane);
            writer.WriteFloat(FarClipPlane);
        }

        internal static C3PlayerCamera Read(ref C3WireReader reader)
        {
            float3 position = reader.ReadFloat3();
            quaternion rotation = reader.ReadQuaternion();
            float fov = reader.ReadFloat();
            byte orthographic = reader.ReadByte();
            if (orthographic > 1) throw new C3WireFormatException("The player camera is invalid.");
            C3PlayerCamera camera = new(position, rotation, fov, orthographic != 0, reader.ReadFloat(), reader.ReadFloat(),
                reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat());
            if (!camera.Valid) throw new C3WireFormatException("The player camera is invalid.");
            return camera;
        }

        internal readonly bool Valid =>
            math.all(math.isfinite(Position)) && !math.any(math.abs(Position) > 1000000) &&
            math.all(math.isfinite(Rotation.value)) && math.abs(math.lengthsq(Rotation.value) - 1) <= .01f &&
            math.isfinite(FieldOfView) && FieldOfView > 0 && FieldOfView < 180 &&
            math.isfinite(OrthographicSize) && OrthographicSize > 0 && OrthographicSize <= 1000000 &&
            math.isfinite(FocalLength) && FocalLength >= 0 && FocalLength <= 1000000 &&
            math.isfinite(DepthOfView) && DepthOfView >= 0 && DepthOfView <= 1000000 &&
            math.isfinite(NearClipPlane) && math.abs(NearClipPlane) <= 1000000 && (Orthographic || NearClipPlane > 0) &&
            math.isfinite(FarClipPlane) && FarClipPlane > NearClipPlane && FarClipPlane <= 1000000;

        internal readonly bool Near(C3PlayerCamera other) =>
            math.distance(Position, other.Position) < .1f &&
            math.abs(math.dot(Rotation.value, other.Rotation.value)) > .99999f &&
            math.abs(FieldOfView - other.FieldOfView) < .01f && Orthographic == other.Orthographic &&
            math.abs(OrthographicSize - other.OrthographicSize) < .01f &&
            math.abs(FocalLength - other.FocalLength) < .01f && math.abs(DepthOfView - other.DepthOfView) < .01f &&
            math.abs(NearClipPlane - other.NearClipPlane) < .01f && math.abs(FarClipPlane - other.FarClipPlane) < .01f;
    }

    [Flags]
    public enum C3PlayerGhostFlags : byte
    {
        None = 0, Valid = 1,
        // The building's single placement preview, not a piece of a Shift
        // row or wall line.
        Preview = 2,
        Unit = 4, OwnPose = 8
    }

    // A placement ghost the player saw. Content is the match catalog's
    // content id of its model.
    public struct C3PlayerGhost : IEquatable<C3PlayerGhost>
    {
        [C3Wire(C3WireEncoding.Var)] public uint Content;
        public C3PlayerGhostFlags Flags;
        public float3 Position;
        public float Facing;

        public readonly bool Equals(C3PlayerGhost other) => Content == other.Content && Flags == other.Flags &&
            Position.Equals(other.Position) && Facing.Equals(other.Facing);
        public override readonly bool Equals(object? other) => other is C3PlayerGhost ghost && Equals(ghost);
        public override readonly int GetHashCode() => HashCode.Combine(Content, Flags, Position, Facing);
    }

    // The formation a right drag previews: its cells around Center, the
    // occupied ones, facing Direction.
    public sealed class C3PlayerFormation
    {
        public C3PlayerFormation(float3 center, float2 direction, int columns, int rows, float2 cell,
            IReadOnlyList<int> occupied)
        {
            Center = center;
            Direction = direction;
            Columns = columns;
            Rows = rows;
            Cell = cell;
            Occupied = occupied;
        }

        public float3 Center { get; }
        public float2 Direction { get; }
        public int Columns { get; }
        public int Rows { get; }
        public float2 Cell { get; }
        public IReadOnlyList<int> Occupied { get; }

        public bool Same(C3PlayerFormation? other) => other != null && Center.Equals(other.Center) &&
            Direction.Equals(other.Direction) && Columns == other.Columns && Rows == other.Rows &&
            Cell.Equals(other.Cell) && Occupied.SequenceEqual(other.Occupied);
    }

    // Its own numbers, as recorded; the authority maps the packet kinds.
    public enum C3PlayerNoticeKind : byte { Notification = 1, CommandRejected = 2, EconomyResult = 3 }

    // A notice the authority sent only this player: the packet's payload as
    // sent, played back through the client's own receive path.
    public readonly struct C3RecordedPlayerNotice
    {
        internal C3RecordedPlayerNotice(C3PlayerNoticeKind kind, byte[] payload)
        {
            Kind = kind;
            Payload = payload;
        }

        public C3PlayerNoticeKind Kind { get; }
        public ReadOnlyMemory<byte> Payload { get; }
    }

    // Code: the mouse button (0 left, 1 right, 2 middle) or the Input
    // System key. Value: wheel steps. Selected: a click or box picked
    // something, which voices the selection; it goes with the selection made.
    public enum C3PlayerInputKind : byte
    {
        Press, Release, DoubleClick, Wheel, KeyDown, KeyUp, DragStart, DragEnd, Command, Selected
    }

    [Flags]
    public enum C3PlayerModifiers : byte { None = 0, Shift = 1, Control = 2, Alt = 4 }

    // One input edge. X and Y are screen pixels (origin bottom left) where it
    // happened: a drag's start is the press, not the pointer that crossed
    // the threshold.
    public struct C3PlayerInput
    {
        public C3PlayerInputKind Kind;
        [C3Wire(C3WireEncoding.Var)] public ushort Code;
        public C3PlayerModifiers Modifiers;
        [C3Wire(C3WireEncoding.Var)] public ushort X;
        [C3Wire(C3WireEncoding.Var)] public ushort Y;
        [C3Wire(C3WireEncoding.ZigZag)] public int Value;
        public ulong RequestId;
    }

    // An input as received, with the pointer and hover of its sample and the
    // tick the player was looking at when making it.
    public readonly struct C3RecordedPlayerInput
    {
        public C3RecordedPlayerInput(C3PlayerInput input, float3? cursor, WorldEntityId? entity,
            C3PlayerUiHover? uiHover, ulong? displayedTick)
        {
            Input = input;
            Cursor = cursor;
            Entity = entity;
            UiHover = uiHover;
            DisplayedTick = displayedTick;
        }

        public C3PlayerInput Input { get; }
        public C3PlayerInputKind Kind => Input.Kind;
        public ulong RequestId => Input.RequestId;
        public float3? Cursor { get; }
        public WorldEntityId? Entity { get; }
        public C3PlayerUiHover? UiHover { get; }
        public ulong? DisplayedTick { get; }
    }
}
