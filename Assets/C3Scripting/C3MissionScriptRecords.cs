// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;
using C3Lua;

namespace C3Scripting
{
    // A rectangle on the ground: its centre and its size.
    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionAreaData
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
    }

    // The living units among Units (or every one without), within Area,
    // owned by one of Slots; buildings only with Buildings, and only those
    // doing something with Acting.
    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionCountData
    {
        public string[]? Units;
        public C3MissionAreaData? Area;
        public int[]? Slots;
        public bool Buildings;
        public bool Acting;
    }

    // The living units among Candidates (or every one without), within
    // Area, of Slot, of the object Sid, of the Usage, idle with Idle.
    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionFindData
    {
        public string[]? Candidates;
        public C3MissionAreaData? Area;
        public int? Slot;
        public string? Sid;
        public C3ObjectUsage? Usage;
        public bool Idle;
    }

    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionUnitsData
    {
        public string[] Units = Array.Empty<string>();
    }

    // The area the living units cover: their bounds widened by Radius, or
    // a square of Radius around their average point.
    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionBoundsData
    {
        public string[] Units = Array.Empty<string>();
        public bool Average;
        public float Radius;
    }

    // Count finished units of the Definition ("country/object") for Slot,
    // in a block centred on the point, facing the angle.
    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionSpawnData
    {
        public int Slot;
        public string Definition = string.Empty;
        public float X;
        public float Y;
        public int Count;
        public float Facing;
    }

    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionSeatsData
    {
        public int[] Slots = Array.Empty<int>();
        public int Difficulty;
    }

    // A seated player: the slot it plays, and whether a person plays it.
    [C3LuaRecord]
    internal sealed class C3MissionSeatData
    {
        public int Slot;
        public bool Human;
    }

    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionTextData
    {
        public string Table = string.Empty;
        public string Key = string.Empty;
    }

    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionAnswerData
    {
        public int Result;
        public C3MissionTextData Text = new();
        public bool Enabled;
    }

    // A dialog for the players of Slot (every player below 1), or for the
    // one Peer when it is 0 or above; no Text closes the open one.
    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionDialogData
    {
        public int Slot;
        public int Peer = -1;
        public int Query;
        public C3MissionTextData? Text;
        public string Portrait = string.Empty;
        public C3MissionAnswerData[] Answers = Array.Empty<C3MissionAnswerData>();
        public bool Paused;
    }

    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionObjectiveData
    {
        public int Index;
        public C3MissionTextData Text = new();
        public bool Done;
        public float Time;
    }

    // A marker on a point, or on each living one of Entities.
    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionMarkerData
    {
        public int Index;
        public int Kind;
        public string Prop = string.Empty;
        public float X;
        public float Y;
        public string[]? Entities;
    }

    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionRevealData
    {
        public float X;
        public float Y;
        public float Radius;
    }

    // What the players of Slot (every player below 1) see of the mission.
    [C3LuaRecord(Read = true)]
    internal sealed class C3MissionPresentationData
    {
        public int Slot;
        public int Difficulty;
        public string Table = string.Empty;
        public string Name = string.Empty;
        public C3MissionObjectiveData[] Objectives = Array.Empty<C3MissionObjectiveData>();
        public C3MissionMarkerData[] Markers = Array.Empty<C3MissionMarkerData>();
        public C3MissionRevealData[] Reveals = Array.Empty<C3MissionRevealData>();
        public string[] Unplayable = Array.Empty<string>();
    }
}
