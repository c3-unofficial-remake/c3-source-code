// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Lua;
using C3World;
using Unity.Mathematics;

namespace C3Scripting
{
    [C3LuaRecord]
    internal sealed class C3MissionConditionData
    {
        public C3MissionConditionKind Kind;
        public bool Active;
        public int TriggerIndex;
        public int FlagIndex;
        public int CounterIndex;
        public int TimerIndex;
        public int GroupIndex;
        public int ZoneIndex;
        public int ResultIndex;
        public bool State;
        public int UseCounterIndex;
        public bool UseCounterAsAmount;
        public bool UseCounterAsTime;
        public int PlayerIndex;
        public int Difficulty;
        public byte Resource;
        public int Amount;
        public C3MissionComparison Comparison;
        public float TimeMs;
        public string ExecuteState = string.Empty;
        public string StringRegister = string.Empty;
    }

    [C3LuaRecord]
    internal sealed class C3MissionActionData
    {
        public C3MissionActionKind Kind;
        public bool Active;
        public int TriggerIndex;
        public int FlagIndex;
        public int CounterIndex;
        public int TimerIndex;
        public int GroupIndex;
        public int TargetGroupIndex;
        public int ZoneIndex;
        public int ObjectiveIndex;
        public int QueryIndex;
        public bool State;
        public int UseCounterIndex;
        public bool UseCounterAsAmount;
        public bool UseCounterAsTime;
        public int PlayerIndex;
        public int TargetPlayerIndex;
        public byte Resource;
        public int Amount;
        public float TimeMs;
        public float Radius;
        public string NationId = string.Empty;
        public string UnitSid = string.Empty;
        public float DirectionRadians;
        public string UpgradeId = string.Empty;
        public string FormationId = string.Empty;
        public string ExecuteState = string.Empty;
        public string StringRegister = string.Empty;
        public int MarkerKind;
        public string MarkerProp = string.Empty;
    }

    [C3LuaRecord]
    internal sealed class C3MissionTriggerData
    {
        public bool InitialActive;
        public float InitialActiveTime;
        public C3MissionConditionData[] Conditions = Array.Empty<C3MissionConditionData>();
        public C3MissionActionData[] Actions = Array.Empty<C3MissionActionData>();
    }

    [C3LuaRecord]
    internal sealed class C3MissionFlagData
    {
        public bool InitialActive;
    }

    [C3LuaRecord]
    internal sealed class C3MissionCounterData
    {
        public int InitialValue;
    }

    [C3LuaRecord]
    internal sealed class C3MissionTimerData
    {
        public bool InitialStarted;
        public bool InitialFinished;
        public float DurationMs;
        public float StartTimeSeconds;
    }

    [C3LuaRecord]
    internal sealed class C3MissionGroupData
    {
        public string[] InitialMembers = Array.Empty<string>();
    }

    [C3LuaRecord]
    internal sealed class C3MissionZoneData
    {
        public float2 Center;
        public float2 Size;
        public bool LinkGroup;
        public int LinkedGroupIndex;
        public bool UseAverage;
        public float AddRadius;
    }

    [C3LuaRecord]
    internal sealed class C3MissionObjectiveDefinitionData
    {
        public string LangTable = string.Empty;
        public string LangKey = string.Empty;
        public bool InitialVisible;
        public bool InitialDone;
        public float GameTime;
    }

    [C3LuaRecord]
    internal sealed class C3MissionResultData
    {
        public string LangTable = string.Empty;
        public string LangKey = string.Empty;
        public int InitialExecuteCount;
        public int NextQueryIndex;
        public int ResultTriggerIndex;
    }

    [C3LuaRecord]
    internal sealed class C3MissionQueryDefinitionData
    {
        public string LangTable = string.Empty;
        public string LangKey = string.Empty;
        // The portrait's material; empty for none.
        public string Portrait = string.Empty;
        public int[] ResultIndices = Array.Empty<int>();
    }

    [C3LuaRecord]
    internal sealed class C3MissionPlayerDefinitionData
    {
        // The match slot the player plays; 0 for none.
        public int Slot;
        public string NationId = string.Empty;
        public int Team;
        public bool IsAi;
    }

    [C3LuaRecord]
    internal sealed class C3MissionDefinitionData
    {
        public bool IsBattle;
        public string MissionName = string.Empty;
        public string LangTable = string.Empty;
        public int DefaultDifficulty;
        public C3MissionTriggerData[] Triggers = Array.Empty<C3MissionTriggerData>();
        public C3MissionTriggerData[] ResultTriggers = Array.Empty<C3MissionTriggerData>();
        public C3MissionFlagData[] Flags = Array.Empty<C3MissionFlagData>();
        public C3MissionCounterData[] Counters = Array.Empty<C3MissionCounterData>();
        public C3MissionTimerData[] Timers = Array.Empty<C3MissionTimerData>();
        public C3MissionGroupData[] Groups = Array.Empty<C3MissionGroupData>();
        public C3MissionZoneData[] Zones = Array.Empty<C3MissionZoneData>();
        public C3MissionObjectiveDefinitionData[] Objectives = Array.Empty<C3MissionObjectiveDefinitionData>();
        public C3MissionResultData[] Results = Array.Empty<C3MissionResultData>();
        public C3MissionQueryDefinitionData[] Queries = Array.Empty<C3MissionQueryDefinitionData>();
        public C3MissionPlayerDefinitionData[] Players = Array.Empty<C3MissionPlayerDefinitionData>();
        public string[] ScriptNames = Array.Empty<string>();
    }

}
