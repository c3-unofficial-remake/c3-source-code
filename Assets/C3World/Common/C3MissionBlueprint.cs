// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace C3World
{
    public enum C3MissionComparison : byte
    {
        None = 0,
        Equal = 1,
        NotEqual = 2,
        Greater = 3,
        GreaterOrEqual = 4,
        Less = 5,
        LessOrEqual = 6
    }

    public enum C3MissionConditionKind : byte
    {
        None = 0,
        Undefined = 1,
        TriggerIsActive = 2,
        TriggerIsNotActive = 3,
        FlagActive = 4,
        FlagNotActive = 5,
        TimerFinished = 6,
        TimerNotFinished = 7,
        Difficulty = 8,
        PlayerResources = 9,
        UnitsCountInGroup = 10,
        UnitsCountOfGroupInZone = 11,
        UnitsCountOfPlayerInZone = 12,
        TriggerIsActiveTime = 13,
        CounterValue = 14,
        ResultExecutedCount = 15,
        ExecuteState = 16,
        UnitsCountOfPlayer = 17,
        UnitsCountOfPlayerInGroup = 18,
        UnitsCountOfActingInGroup = 19,
        LogicalOr = 20,
        NetIsServer = 21,
        NetIsClient = 22,
        NetIsOnline = 23,
        NetIsOffline = 24,
        NetIsQueryDialogVisible = 25,
        NetCurrentPlayer = 26,
        NetCurrentPlayerTeam = 27,
        NetCurrentPlayerPosition = 28,
        NetCountOfPlayersInTeam = 29,
        UnitsCountInZone = 30,
        UnitsCountOfPlayerTeamInZone = 31
    }

    public enum C3MissionActionKind : byte
    {
        None = 0,
        Undefined = 1,
        TimerStart = 2,
        TimerStop = 3,
        FlagSetActive = 4,
        FlagSetNotActive = 5,
        ResourceAdd = 6,
        ResourceRemove = 7,
        ResourceSet = 8,
        ObjectiveShow = 9,
        ObjectiveHide = 10,
        ObjectiveSetDone = 11,
        CameraMoveToZone = 12,
        MapRevealZone = 13,
        QueryShow = 14,
        SelectionAddGroup = 15,
        SelectionAddUnitsInZone = 16,
        SelectionClear = 17,
        PlayerSetAsEnemy = 18,
        PlayerSetAsAlly = 19,
        PlayerSetAsNeutral = 20,
        PlayerUnitsChangePlayer = 21,
        UnitsDestroyGroup = 22,
        UnitsKillGroup = 23,
        UnitsCreateUnits = 24,
        UnitsMakeUnplayable = 25,
        UnitsMakePlayable = 26,
        CountryUnitProduceEnable = 27,
        CountryUnitProduceDisable = 28,
        CountryUpgradeEnable = 29,
        CountryUpgradeDisable = 30,
        CountryMakeUpgradeInstantly = 31,
        OrderAttackGroup = 32,
        OrderAttackZone = 33,
        OrderStandGround = 34,
        OrderCancelStandGround = 35,
        OrderEnableSearchEnemy = 36,
        OrderDisableSearchEnemy = 37,
        OrderMoveToZone = 38,
        OrderRunUpgrade = 39,
        OrderDoExtractFood = 40,
        OrderDoExtractWood = 41,
        OrderDoExtractStone = 42,
        OrderGoInside = 43,
        GateOpen = 44,
        GateClose = 45,
        FerryGoOutside = 46,
        EndgameWin = 47,
        EndgameLose = 48,
        AdvancedIfThenElse = 49,
        AdvancedEnableTrigger = 50,
        AdvancedDisableTrigger = 51,
        AdvancedEnableThisTrigger = 52,
        SaveSave = 53,
        SaveLoad = 54,
        TimerStartCustom = 55,
        DebugLog = 56,
        DebugMessage = 57,
        OrderSetDirectionToZone = 58,
        OrderSetUnitsVisible = 59,
        OrderSetUnitsInvisible = 60,
        CounterAddValue = 61,
        CounterRemoveValue = 62,
        CounterSetValue = 63,
        OrderMoveToZoneInstantly = 64,
        AdvancedExecuteState = 65,
        GroupClear = 66,
        GroupAddUnitsOfGroupToGroup = 67,
        GroupAddUnitsInZoneToGroup = 68,
        GroupAddUnitsOfGroupInZoneToGroup = 69,
        GroupAddUnitsOfPlayerInZoneToGroup = 70,
        OrderSetDirectionToAngle = 71,
        OrderGroupProduceUnit = 72,
        OrderGroupCancelProduceUnit = 73,
        OrderSetRallyPointToZone = 74,
        GroupCreateSquad = 75,
        GroupAddIdlePeasantsToGroup = 76,
        GroupAddIdleMinesToGroup = 77,
        GroupAddUnitsOfPlayerOfGroupToGroup = 78,
        AdvancedExecuteTriggerActions = 79,
        PlayerEnableAi = 80,
        PlayerDisableAi = 81,
        GroupAddSpecificUnitsOfPlayerInZoneToGroup = 82,
        OrderFindAndAttackEnemyInZone = 83,
        OrderDismissSquadsInGroup = 84,
        OrderArtilleryAttackZoneCenterWithDispersion = 85,
        ObjectivePlaceMarkerInZone = 86,
        ObjectiveRemoveMarkerInZone = 87,
        ObjectiveAddMarkerToGroup = 88,
        ObjectiveRemoveMarkerFromGroup = 89,
        NetSetTriggerActive = 90,
        NetSetFlagState = 91,
        NetSetCounterValue = 92,
        NetExecuteTriggerActions = 93,
        NetSetCounterSpecialValue = 94,
        NetTeamSetTriggerActive = 95,
        NetTeamSetFlagState = 96,
        NetTeamSetCounterValue = 97,
        NetTeamExecuteTriggerActions = 98
    }

    // Immutable canonical mission script imported from a mission or battle map.
    // Every coordinate is in Unity XZ and every unit, nation, upgrade, formation
    // and marker uses its canonical identifier.
    public sealed class C3MissionBlueprint
    {
        public const byte NoResource = byte.MaxValue;

        public C3MissionBlueprint(
            bool isBattle,
            string campaignName,
            string missionName,
            int defaultDifficulty,
            string langTable,
            string nameKey,
            string descriptionKey,
            IReadOnlyList<C3MissionPlayer> players,
            IReadOnlyList<C3MissionFlag> flags,
            IReadOnlyList<C3MissionCounter> counters,
            IReadOnlyList<C3MissionTimer> timers,
            IReadOnlyList<C3MissionGroup> groups,
            IReadOnlyList<C3MissionZone> zones,
            IReadOnlyList<C3MissionObjective> objectives,
            IReadOnlyList<C3MissionImage> images,
            IReadOnlyList<C3MissionResult> results,
            IReadOnlyList<C3MissionQuery> queries,
            IReadOnlyList<C3MissionTrigger> triggers,
            IReadOnlyList<C3MissionTrigger> resultTriggers,
            string? scriptSource = null)
        {
            IsBattle = isBattle;
            CampaignName = campaignName ?? string.Empty;
            MissionName = missionName ?? string.Empty;
            DefaultDifficulty = defaultDifficulty;
            LangTable = langTable ?? string.Empty;
            NameKey = nameKey ?? string.Empty;
            DescriptionKey = descriptionKey ?? string.Empty;
            Players = players ?? Array.Empty<C3MissionPlayer>();
            Flags = flags ?? Array.Empty<C3MissionFlag>();
            Counters = counters ?? Array.Empty<C3MissionCounter>();
            Timers = timers ?? Array.Empty<C3MissionTimer>();
            Groups = groups ?? Array.Empty<C3MissionGroup>();
            Zones = zones ?? Array.Empty<C3MissionZone>();
            Objectives = objectives ?? Array.Empty<C3MissionObjective>();
            Images = images ?? Array.Empty<C3MissionImage>();
            Results = results ?? Array.Empty<C3MissionResult>();
            Queries = queries ?? Array.Empty<C3MissionQuery>();
            Triggers = triggers ?? Array.Empty<C3MissionTrigger>();
            ResultTriggers = resultTriggers ?? Array.Empty<C3MissionTrigger>();
            ScriptSource = scriptSource ?? string.Empty;
        }

        public bool IsBattle { get; }
        public string CampaignName { get; }
        public string MissionName { get; }
        public int DefaultDifficulty { get; }
        public string LangTable { get; }
        public string NameKey { get; }
        public string DescriptionKey { get; }
        public IReadOnlyList<C3MissionPlayer> Players { get; }
        public IReadOnlyList<C3MissionFlag> Flags { get; }
        public IReadOnlyList<C3MissionCounter> Counters { get; }
        public IReadOnlyList<C3MissionTimer> Timers { get; }
        public IReadOnlyList<C3MissionGroup> Groups { get; }
        public IReadOnlyList<C3MissionZone> Zones { get; }
        public IReadOnlyList<C3MissionObjective> Objectives { get; }
        public IReadOnlyList<C3MissionImage> Images { get; }
        public IReadOnlyList<C3MissionResult> Results { get; }
        public IReadOnlyList<C3MissionQuery> Queries { get; }
        public IReadOnlyList<C3MissionTrigger> Triggers { get; }
        public IReadOnlyList<C3MissionTrigger> ResultTriggers { get; }
        // Raw sibling .aix state-machine file text; parsed and transpiled in Luau.
        public string ScriptSource { get; }

        public bool TryResolveSlot(int playerIndex, out PlayerSlotId slotId)
        {
            if ((uint)playerIndex < (uint)Players.Count)
            {
                slotId = Players[playerIndex].SlotId;
                return slotId.Value != 0;
            }
            slotId = default;
            return false;
        }

        public int IndexOfSlot(PlayerSlotId slotId)
        {
            for (int index = 0; index < Players.Count; index++)
            {
                if (Players[index].SlotId == slotId)
                {
                    return index;
                }
            }
            return -1;
        }
    }

    public sealed class C3MissionPlayer
    {
        public C3MissionPlayer(
            int index,
            PlayerSlotId slotId,
            string name,
            string nationId,
            int team,
            int difficulty,
            bool isAi)
        {
            Index = index;
            SlotId = slotId;
            Name = name ?? string.Empty;
            NationId = nationId ?? string.Empty;
            Team = team;
            Difficulty = difficulty;
            IsAi = isAi;
        }

        public int Index { get; }
        public PlayerSlotId SlotId { get; }
        public string Name { get; }
        public string NationId { get; }
        public int Team { get; }
        public int Difficulty { get; }
        public bool IsAi { get; }
    }

    public sealed class C3MissionFlag
    {
        public C3MissionFlag(string name, bool initialActive)
        {
            Name = name ?? string.Empty;
            InitialActive = initialActive;
        }

        public string Name { get; }
        public bool InitialActive { get; }
    }

    public sealed class C3MissionCounter
    {
        public C3MissionCounter(string name, int initialValue)
        {
            Name = name ?? string.Empty;
            InitialValue = initialValue;
        }

        public string Name { get; }
        public int InitialValue { get; }
    }

    public sealed class C3MissionTimer
    {
        public C3MissionTimer(string name, bool initialStarted, bool initialFinished, float durationMs, float startTimeSeconds)
        {
            Name = name ?? string.Empty;
            InitialStarted = initialStarted;
            InitialFinished = initialFinished;
            DurationMs = durationMs;
            StartTimeSeconds = startTimeSeconds;
        }

        public string Name { get; }
        public bool InitialStarted { get; }
        public bool InitialFinished { get; }
        public float DurationMs { get; }
        public float StartTimeSeconds { get; }
    }

    public sealed class C3MissionGroup
    {
        public C3MissionGroup(string name, IReadOnlyList<WorldEntityId> initialMembers)
        {
            Name = name ?? string.Empty;
            InitialMembers = initialMembers ?? Array.Empty<WorldEntityId>();
        }

        public string Name { get; }
        public IReadOnlyList<WorldEntityId> InitialMembers { get; }
    }

    public sealed class C3MissionZone
    {
        public C3MissionZone(
            string name,
            float2 center,
            float2 size,
            bool initialActive,
            int filterPlayerIndex,
            int filterGroupIndex,
            bool linkGroup,
            bool useAverage,
            float addRadius,
            int linkedGroupIndex,
            bool onlyUngrouped)
        {
            Name = name ?? string.Empty;
            Center = center;
            Size = size;
            InitialActive = initialActive;
            FilterPlayerIndex = filterPlayerIndex;
            FilterGroupIndex = filterGroupIndex;
            LinkGroup = linkGroup;
            UseAverage = useAverage;
            AddRadius = addRadius;
            LinkedGroupIndex = linkedGroupIndex;
            OnlyUngrouped = onlyUngrouped;
        }

        public string Name { get; }
        public float2 Center { get; }
        public float2 Size { get; }
        public bool InitialActive { get; }
        public int FilterPlayerIndex { get; }
        public int FilterGroupIndex { get; }
        public bool LinkGroup { get; }
        public bool UseAverage { get; }
        public float AddRadius { get; }
        public int LinkedGroupIndex { get; }
        public bool OnlyUngrouped { get; }
    }

    public sealed class C3MissionObjective
    {
        public C3MissionObjective(
            string name,
            string langTable,
            string langKey,
            float gameTime,
            bool initialVisible,
            bool initialDone)
        {
            Name = name ?? string.Empty;
            LangTable = langTable ?? string.Empty;
            LangKey = langKey ?? string.Empty;
            GameTime = gameTime;
            InitialVisible = initialVisible;
            InitialDone = initialDone;
        }

        public string Name { get; }
        public string LangTable { get; }
        public string LangKey { get; }
        public float GameTime { get; }
        public bool InitialVisible { get; }
        public bool InitialDone { get; }
    }

    public sealed class C3MissionImage
    {
        public C3MissionImage(string name, string material)
        {
            Name = name ?? string.Empty;
            Material = material ?? string.Empty;
        }

        public string Name { get; }
        public string Material { get; }
    }

    public sealed class C3MissionResult
    {
        public C3MissionResult(
            string name,
            string langTable,
            string langKey,
            int nextQueryIndex,
            int resultTriggerIndex,
            int initialExecuteCount)
        {
            Name = name ?? string.Empty;
            LangTable = langTable ?? string.Empty;
            LangKey = langKey ?? string.Empty;
            NextQueryIndex = nextQueryIndex;
            ResultTriggerIndex = resultTriggerIndex;
            InitialExecuteCount = initialExecuteCount;
        }

        public string Name { get; }
        public string LangTable { get; }
        public string LangKey { get; }
        public int NextQueryIndex { get; }
        public int ResultTriggerIndex { get; }
        public int InitialExecuteCount { get; }
    }

    public sealed class C3MissionQuery
    {
        public C3MissionQuery(
            string name,
            string langTable,
            string langKey,
            int imageIndex,
            IReadOnlyList<int> resultIndices)
        {
            Name = name ?? string.Empty;
            LangTable = langTable ?? string.Empty;
            LangKey = langKey ?? string.Empty;
            ImageIndex = imageIndex;
            ResultIndices = resultIndices ?? Array.Empty<int>();
        }

        public string Name { get; }
        public string LangTable { get; }
        public string LangKey { get; }
        public int ImageIndex { get; }
        public IReadOnlyList<int> ResultIndices { get; }
    }

    public sealed class C3MissionTrigger
    {
        public C3MissionTrigger(
            string name,
            bool initialActive,
            bool exists,
            float initialActiveTime,
            IReadOnlyList<C3MissionCondition> conditions,
            IReadOnlyList<C3MissionAction> actions)
        {
            Name = name ?? string.Empty;
            InitialActive = initialActive;
            Exists = exists;
            InitialActiveTime = initialActiveTime;
            Conditions = conditions ?? Array.Empty<C3MissionCondition>();
            Actions = actions ?? Array.Empty<C3MissionAction>();
        }

        public string Name { get; }
        public bool InitialActive { get; }
        public bool Exists { get; }
        public float InitialActiveTime { get; }
        public IReadOnlyList<C3MissionCondition> Conditions { get; }
        public IReadOnlyList<C3MissionAction> Actions { get; }
    }

    public sealed class C3MissionCondition
    {
        public C3MissionCondition(
            C3MissionConditionKind kind,
            bool active,
            int triggerIndex,
            int flagIndex,
            int counterIndex,
            int timerIndex,
            int groupIndex,
            int zoneIndex,
            int resultIndex,
            bool state,
            int useCounterIndex,
            bool useCounterAsAmount,
            bool useCounterAsTime,
            int playerIndex,
            int difficulty,
            byte resource,
            int amount,
            C3MissionComparison comparison,
            float timeMs,
            string executeState,
            string stringRegister)
        {
            Kind = kind;
            Active = active;
            TriggerIndex = triggerIndex;
            FlagIndex = flagIndex;
            CounterIndex = counterIndex;
            TimerIndex = timerIndex;
            GroupIndex = groupIndex;
            ZoneIndex = zoneIndex;
            ResultIndex = resultIndex;
            State = state;
            UseCounterIndex = useCounterIndex;
            UseCounterAsAmount = useCounterAsAmount;
            UseCounterAsTime = useCounterAsTime;
            PlayerIndex = playerIndex;
            Difficulty = difficulty;
            Resource = resource;
            Amount = amount;
            Comparison = comparison;
            TimeMs = timeMs;
            ExecuteState = executeState ?? string.Empty;
            StringRegister = stringRegister ?? string.Empty;
        }

        public C3MissionConditionKind Kind { get; }
        public bool Active { get; }
        public int TriggerIndex { get; }
        public int FlagIndex { get; }
        public int CounterIndex { get; }
        public int TimerIndex { get; }
        public int GroupIndex { get; }
        public int ZoneIndex { get; }
        public int ResultIndex { get; }
        public bool State { get; }
        public int UseCounterIndex { get; }
        public bool UseCounterAsAmount { get; }
        public bool UseCounterAsTime { get; }
        public int PlayerIndex { get; }
        public int Difficulty { get; }
        public byte Resource { get; }
        public int Amount { get; }
        public C3MissionComparison Comparison { get; }
        public float TimeMs { get; }
        public string ExecuteState { get; }
        public string StringRegister { get; }
    }

    public sealed class C3MissionAction
    {
        public C3MissionAction(
            C3MissionActionKind kind,
            bool active,
            int triggerIndex,
            int flagIndex,
            int counterIndex,
            int timerIndex,
            int groupIndex,
            int targetGroupIndex,
            int zoneIndex,
            int objectiveIndex,
            int queryIndex,
            bool state,
            int useCounterIndex,
            bool useCounterAsAmount,
            bool useCounterAsTime,
            int playerIndex,
            int targetPlayerIndex,
            byte resource,
            int amount,
            float timeMs,
            float radius,
            string nationId,
            string unitSid,
            float directionRadians,
            string upgradeId,
            string formationId,
            string executeState,
            string stringRegister,
            int markerKind,
            string markerProp)
        {
            Kind = kind;
            Active = active;
            TriggerIndex = triggerIndex;
            FlagIndex = flagIndex;
            CounterIndex = counterIndex;
            TimerIndex = timerIndex;
            GroupIndex = groupIndex;
            TargetGroupIndex = targetGroupIndex;
            ZoneIndex = zoneIndex;
            ObjectiveIndex = objectiveIndex;
            QueryIndex = queryIndex;
            State = state;
            UseCounterIndex = useCounterIndex;
            UseCounterAsAmount = useCounterAsAmount;
            UseCounterAsTime = useCounterAsTime;
            PlayerIndex = playerIndex;
            TargetPlayerIndex = targetPlayerIndex;
            Resource = resource;
            Amount = amount;
            TimeMs = timeMs;
            Radius = radius;
            NationId = nationId ?? string.Empty;
            UnitSid = unitSid ?? string.Empty;
            DirectionRadians = directionRadians;
            UpgradeId = upgradeId ?? string.Empty;
            FormationId = formationId ?? string.Empty;
            ExecuteState = executeState ?? string.Empty;
            StringRegister = stringRegister ?? string.Empty;
            MarkerKind = markerKind;
            MarkerProp = markerProp ?? string.Empty;
        }

        public C3MissionActionKind Kind { get; }
        public bool Active { get; }
        public int TriggerIndex { get; }
        public int FlagIndex { get; }
        public int CounterIndex { get; }
        public int TimerIndex { get; }
        public int GroupIndex { get; }
        public int TargetGroupIndex { get; }
        public int ZoneIndex { get; }
        public int ObjectiveIndex { get; }
        public int QueryIndex { get; }
        public bool State { get; }
        public int UseCounterIndex { get; }
        public bool UseCounterAsAmount { get; }
        public bool UseCounterAsTime { get; }
        public int PlayerIndex { get; }
        public int TargetPlayerIndex { get; }
        public byte Resource { get; }
        public int Amount { get; }
        public float TimeMs { get; }
        public float Radius { get; }
        public string NationId { get; }
        public string UnitSid { get; }
        public float DirectionRadians { get; }
        public string UpgradeId { get; }
        public string FormationId { get; }
        public string ExecuteState { get; }
        public string StringRegister { get; }
        public int MarkerKind { get; }
        public string MarkerProp { get; }
    }
}
