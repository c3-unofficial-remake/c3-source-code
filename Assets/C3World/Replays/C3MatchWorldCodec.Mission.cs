// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using Unity.Mathematics;

namespace C3World
{
    internal static partial class C3MatchWorldCodec
    {
        private static void WriteMission(C3SnapshotWriter tables, C3MissionBlueprint? mission)
        {
            if (mission == null) return;

            tables.Row("mission_header", new MissionHeaderRow
            {
                IsBattle = mission.IsBattle,
                CampaignName = tables.Text(mission.CampaignName),
                MissionName = tables.Text(mission.MissionName),
                DefaultDifficulty = mission.DefaultDifficulty,
                LangTable = tables.Text(mission.LangTable),
                NameKey = tables.Text(mission.NameKey),
                DescriptionKey = tables.Text(mission.DescriptionKey),
                ScriptSource = tables.Text(mission.ScriptSource)
            });

            var players = new MissionPlayerRow[mission.Players.Count];
            for (int index = 0; index < players.Length; index++)
            {
                C3MissionPlayer p = mission.Players[index];
                players[index] = new MissionPlayerRow
                {
                    Index = p.Index,
                    Slot = p.SlotId.Value,
                    Name = tables.Text(p.Name),
                    Nation = tables.Text(p.NationId),
                    Team = p.Team,
                    Difficulty = p.Difficulty,
                    IsAi = p.IsAi
                };
            }
            tables.Rows("mission_players", players);

            var flags = new MissionFlagRow[mission.Flags.Count];
            for (int index = 0; index < flags.Length; index++)
            {
                flags[index] = new MissionFlagRow
                {
                    Name = tables.Text(mission.Flags[index].Name),
                    InitialActive = mission.Flags[index].InitialActive
                };
            }
            tables.Rows("mission_flags", flags);

            var counters = new MissionCounterRow[mission.Counters.Count];
            for (int index = 0; index < counters.Length; index++)
            {
                counters[index] = new MissionCounterRow
                {
                    Name = tables.Text(mission.Counters[index].Name),
                    InitialValue = mission.Counters[index].InitialValue
                };
            }
            tables.Rows("mission_counters", counters);

            var timers = new MissionTimerRow[mission.Timers.Count];
            for (int index = 0; index < timers.Length; index++)
            {
                C3MissionTimer t = mission.Timers[index];
                timers[index] = new MissionTimerRow
                {
                    Name = tables.Text(t.Name),
                    InitialStarted = t.InitialStarted,
                    InitialFinished = t.InitialFinished,
                    DurationMs = t.DurationMs,
                    StartTimeSeconds = t.StartTimeSeconds
                };
            }
            tables.Rows("mission_timers", timers);

            var groups = new MissionGroupRow[mission.Groups.Count];
            var groupMembers = new List<MissionGroupMemberRow>();
            for (int index = 0; index < groups.Length; index++)
            {
                C3MissionGroup g = mission.Groups[index];
                groups[index] = new MissionGroupRow { Name = tables.Text(g.Name) };
                for (int memberIndex = 0; memberIndex < g.InitialMembers.Count; memberIndex++)
                {
                    groupMembers.Add(new MissionGroupMemberRow
                    {
                        GroupIndex = index,
                        EntityId = g.InitialMembers[memberIndex].Value
                    });
                }
            }
            tables.Rows("mission_groups", groups);
            tables.Rows("mission_group_members", groupMembers.ToArray());

            var zones = new MissionZoneRow[mission.Zones.Count];
            for (int index = 0; index < zones.Length; index++)
            {
                C3MissionZone z = mission.Zones[index];
                zones[index] = new MissionZoneRow
                {
                    Name = tables.Text(z.Name),
                    Center = z.Center,
                    Size = z.Size,
                    InitialActive = z.InitialActive,
                    FilterPlayerIndex = z.FilterPlayerIndex,
                    FilterGroupIndex = z.FilterGroupIndex,
                    LinkGroup = z.LinkGroup,
                    UseAverage = z.UseAverage,
                    AddRadius = z.AddRadius,
                    LinkedGroupIndex = z.LinkedGroupIndex,
                    OnlyUngrouped = z.OnlyUngrouped
                };
            }
            tables.Rows("mission_zones", zones);

            var objectives = new MissionObjectiveRow[mission.Objectives.Count];
            for (int index = 0; index < objectives.Length; index++)
            {
                C3MissionObjective o = mission.Objectives[index];
                objectives[index] = new MissionObjectiveRow
                {
                    Name = tables.Text(o.Name),
                    LangTable = tables.Text(o.LangTable),
                    LangKey = tables.Text(o.LangKey),
                    GameTime = o.GameTime,
                    InitialVisible = o.InitialVisible,
                    InitialDone = o.InitialDone
                };
            }
            tables.Rows("mission_objectives", objectives);

            var images = new MissionImageRow[mission.Images.Count];
            for (int index = 0; index < images.Length; index++)
            {
                images[index] = new MissionImageRow
                {
                    Name = tables.Text(mission.Images[index].Name),
                    Material = tables.Text(mission.Images[index].Material)
                };
            }
            tables.Rows("mission_images", images);

            var results = new MissionResultRow[mission.Results.Count];
            for (int index = 0; index < results.Length; index++)
            {
                C3MissionResult r = mission.Results[index];
                results[index] = new MissionResultRow
                {
                    Name = tables.Text(r.Name),
                    LangTable = tables.Text(r.LangTable),
                    LangKey = tables.Text(r.LangKey),
                    NextQueryIndex = r.NextQueryIndex,
                    ResultTriggerIndex = r.ResultTriggerIndex,
                    InitialExecuteCount = r.InitialExecuteCount
                };
            }
            tables.Rows("mission_results", results);

            var queries = new MissionQueryRow[mission.Queries.Count];
            var queryResults = new List<MissionQueryResultRow>();
            for (int index = 0; index < queries.Length; index++)
            {
                C3MissionQuery q = mission.Queries[index];
                queries[index] = new MissionQueryRow
                {
                    Name = tables.Text(q.Name),
                    LangTable = tables.Text(q.LangTable),
                    LangKey = tables.Text(q.LangKey),
                    ImageIndex = q.ImageIndex
                };
                for (int rIndex = 0; rIndex < q.ResultIndices.Count; rIndex++)
                {
                    queryResults.Add(new MissionQueryResultRow
                    {
                        QueryIndex = index,
                        ResultIndex = q.ResultIndices[rIndex]
                    });
                }
            }
            tables.Rows("mission_queries", queries);
            tables.Rows("mission_query_results", queryResults.ToArray());

            var triggers = new List<MissionTriggerRow>(mission.Triggers.Count + mission.ResultTriggers.Count);
            var conditions = new List<MissionConditionRow>();
            var actions = new List<MissionActionRow>();

            void AddTriggers(IReadOnlyList<C3MissionTrigger> list, bool isResult)
            {
                for (int index = 0; index < list.Count; index++)
                {
                    C3MissionTrigger t = list[index];
                    int flatIndex = triggers.Count;
                    triggers.Add(new MissionTriggerRow
                    {
                        IsResultTrigger = isResult,
                        Name = tables.Text(t.Name),
                        InitialActive = t.InitialActive,
                        Exists = t.Exists,
                        InitialActiveTime = t.InitialActiveTime
                    });
                    for (int cIndex = 0; cIndex < t.Conditions.Count; cIndex++)
                    {
                        C3MissionCondition c = t.Conditions[cIndex];
                        conditions.Add(new MissionConditionRow
                        {
                            FlatTriggerIndex = flatIndex,
                            Kind = (byte)c.Kind,
                            Active = c.Active,
                            TriggerIndex = c.TriggerIndex,
                            FlagIndex = c.FlagIndex,
                            CounterIndex = c.CounterIndex,
                            TimerIndex = c.TimerIndex,
                            GroupIndex = c.GroupIndex,
                            ZoneIndex = c.ZoneIndex,
                            ResultIndex = c.ResultIndex,
                            State = c.State,
                            UseCounterIndex = c.UseCounterIndex,
                            UseCounterAsAmount = c.UseCounterAsAmount,
                            UseCounterAsTime = c.UseCounterAsTime,
                            PlayerIndex = c.PlayerIndex,
                            Difficulty = c.Difficulty,
                            Resource = c.Resource,
                            Amount = c.Amount,
                            Comparison = (byte)c.Comparison,
                            TimeMs = c.TimeMs,
                            ExecuteState = tables.Text(c.ExecuteState),
                            StringRegister = tables.Text(c.StringRegister)
                        });
                    }
                    for (int aIndex = 0; aIndex < t.Actions.Count; aIndex++)
                    {
                        C3MissionAction a = t.Actions[aIndex];
                        actions.Add(new MissionActionRow
                        {
                            FlatTriggerIndex = flatIndex,
                            Kind = (byte)a.Kind,
                            Active = a.Active,
                            TriggerIndex = a.TriggerIndex,
                            FlagIndex = a.FlagIndex,
                            CounterIndex = a.CounterIndex,
                            TimerIndex = a.TimerIndex,
                            GroupIndex = a.GroupIndex,
                            TargetGroupIndex = a.TargetGroupIndex,
                            ZoneIndex = a.ZoneIndex,
                            ObjectiveIndex = a.ObjectiveIndex,
                            QueryIndex = a.QueryIndex,
                            State = a.State,
                            UseCounterIndex = a.UseCounterIndex,
                            UseCounterAsAmount = a.UseCounterAsAmount,
                            UseCounterAsTime = a.UseCounterAsTime,
                            PlayerIndex = a.PlayerIndex,
                            TargetPlayerIndex = a.TargetPlayerIndex,
                            Resource = a.Resource,
                            Amount = a.Amount,
                            TimeMs = a.TimeMs,
                            Radius = a.Radius,
                            NationId = tables.Text(a.NationId),
                            UnitSid = tables.Text(a.UnitSid),
                            DirectionRadians = a.DirectionRadians,
                            UpgradeId = tables.Text(a.UpgradeId),
                            FormationId = tables.Text(a.FormationId),
                            ExecuteState = tables.Text(a.ExecuteState),
                            StringRegister = tables.Text(a.StringRegister),
                            MarkerKind = a.MarkerKind,
                            MarkerProp = tables.Text(a.MarkerProp)
                        });
                    }
                }
            }

            AddTriggers(mission.Triggers, false);
            AddTriggers(mission.ResultTriggers, true);
            tables.Rows("mission_triggers", triggers.ToArray());
            tables.Rows("mission_conditions", conditions.ToArray());
            tables.Rows("mission_actions", actions.ToArray());
        }

        private static C3MissionBlueprint? ReadMission(C3SnapshotReader tables)
        {
            MissionHeaderRow[] headers = tables.Rows<MissionHeaderRow>("mission_header");
            if (headers.Length == 0) return null;
            if (headers.Length != 1) throw new InvalidDataException("The match file keeps more than one mission.");
            MissionHeaderRow header = headers[0];

            C3MissionPlayer[] players = Array.ConvertAll(tables.Rows<MissionPlayerRow>("mission_players"), row =>
                new C3MissionPlayer(row.Index, row.Slot == 0 ? default : new PlayerSlotId(row.Slot), tables.Text(row.Name),
                    tables.Text(row.Nation), row.Team, row.Difficulty, row.IsAi));

            C3MissionFlag[] flags = Array.ConvertAll(tables.Rows<MissionFlagRow>("mission_flags"), row =>
                new C3MissionFlag(tables.Text(row.Name), row.InitialActive));

            C3MissionCounter[] counters = Array.ConvertAll(tables.Rows<MissionCounterRow>("mission_counters"), row =>
                new C3MissionCounter(tables.Text(row.Name), row.InitialValue));

            C3MissionTimer[] timers = Array.ConvertAll(tables.Rows<MissionTimerRow>("mission_timers"), row =>
                new C3MissionTimer(tables.Text(row.Name), row.InitialStarted, row.InitialFinished,
                    row.DurationMs, row.StartTimeSeconds));

            MissionGroupRow[] groupRows = tables.Rows<MissionGroupRow>("mission_groups");
            var groupMemberLists = new List<WorldEntityId>[groupRows.Length];
            for (int index = 0; index < groupMemberLists.Length; index++) groupMemberLists[index] = new List<WorldEntityId>();
            foreach (MissionGroupMemberRow row in tables.Rows<MissionGroupMemberRow>("mission_group_members"))
            {
                if ((uint)row.GroupIndex >= (uint)groupMemberLists.Length || row.EntityId == 0)
                    throw new InvalidDataException($"A mission group member names group {row.GroupIndex} or no entity.");
                groupMemberLists[row.GroupIndex].Add(new WorldEntityId(row.EntityId));
            }
            var groups = new C3MissionGroup[groupRows.Length];
            for (int index = 0; index < groups.Length; index++)
                groups[index] = new C3MissionGroup(tables.Text(groupRows[index].Name), groupMemberLists[index].ToArray());

            C3MissionZone[] zones = Array.ConvertAll(tables.Rows<MissionZoneRow>("mission_zones"), row =>
                new C3MissionZone(tables.Text(row.Name), row.Center, row.Size, row.InitialActive,
                    row.FilterPlayerIndex, row.FilterGroupIndex, row.LinkGroup, row.UseAverage,
                    row.AddRadius, row.LinkedGroupIndex, row.OnlyUngrouped));

            C3MissionObjective[] objectives = Array.ConvertAll(tables.Rows<MissionObjectiveRow>("mission_objectives"), row =>
                new C3MissionObjective(tables.Text(row.Name), tables.Text(row.LangTable), tables.Text(row.LangKey),
                    row.GameTime, row.InitialVisible, row.InitialDone));

            C3MissionImage[] images = Array.ConvertAll(tables.Rows<MissionImageRow>("mission_images"), row =>
                new C3MissionImage(tables.Text(row.Name), tables.Text(row.Material)));

            C3MissionResult[] results = Array.ConvertAll(tables.Rows<MissionResultRow>("mission_results"), row =>
                new C3MissionResult(tables.Text(row.Name), tables.Text(row.LangTable), tables.Text(row.LangKey),
                    row.NextQueryIndex, row.ResultTriggerIndex, row.InitialExecuteCount));

            MissionQueryRow[] queryRows = tables.Rows<MissionQueryRow>("mission_queries");
            var queryResultLists = new List<int>[queryRows.Length];
            for (int index = 0; index < queryResultLists.Length; index++) queryResultLists[index] = new List<int>();
            foreach (MissionQueryResultRow row in tables.Rows<MissionQueryResultRow>("mission_query_results"))
            {
                if ((uint)row.QueryIndex >= (uint)queryResultLists.Length)
                    throw new InvalidDataException($"A mission answer names query {row.QueryIndex}.");
                queryResultLists[row.QueryIndex].Add(row.ResultIndex);
            }
            var queries = new C3MissionQuery[queryRows.Length];
            for (int index = 0; index < queries.Length; index++)
            {
                MissionQueryRow q = queryRows[index];
                queries[index] = new C3MissionQuery(tables.Text(q.Name), tables.Text(q.LangTable),
                    tables.Text(q.LangKey), q.ImageIndex, queryResultLists[index].ToArray());
            }

            MissionTriggerRow[] triggerRows = tables.Rows<MissionTriggerRow>("mission_triggers");
            var triggerConditions = new List<C3MissionCondition>[triggerRows.Length];
            var triggerActions = new List<C3MissionAction>[triggerRows.Length];
            for (int index = 0; index < triggerRows.Length; index++)
            {
                triggerConditions[index] = new List<C3MissionCondition>();
                triggerActions[index] = new List<C3MissionAction>();
            }
            foreach (MissionConditionRow row in tables.Rows<MissionConditionRow>("mission_conditions"))
            {
                if ((uint)row.FlatTriggerIndex >= (uint)triggerConditions.Length ||
                    !Enum.IsDefined(typeof(C3MissionConditionKind), row.Kind) || !Enum.IsDefined(typeof(C3MissionComparison), row.Comparison))
                    throw new InvalidDataException($"A mission condition names trigger {row.FlatTriggerIndex}, kind {row.Kind} or comparison {row.Comparison}.");
                {
                    triggerConditions[row.FlatTriggerIndex].Add(new C3MissionCondition(
                        (C3MissionConditionKind)row.Kind, row.Active, row.TriggerIndex, row.FlagIndex,
                        row.CounterIndex, row.TimerIndex, row.GroupIndex, row.ZoneIndex, row.ResultIndex,
                        row.State, row.UseCounterIndex, row.UseCounterAsAmount, row.UseCounterAsTime,
                        row.PlayerIndex, row.Difficulty, row.Resource, row.Amount,
                        (C3MissionComparison)row.Comparison, row.TimeMs,
                        tables.Text(row.ExecuteState), tables.Text(row.StringRegister)));
                }
            }
            foreach (MissionActionRow row in tables.Rows<MissionActionRow>("mission_actions"))
            {
                if ((uint)row.FlatTriggerIndex >= (uint)triggerActions.Length || !Enum.IsDefined(typeof(C3MissionActionKind), row.Kind))
                    throw new InvalidDataException($"A mission action names trigger {row.FlatTriggerIndex} or kind {row.Kind}.");
                {
                    triggerActions[row.FlatTriggerIndex].Add(new C3MissionAction(
                        (C3MissionActionKind)row.Kind, row.Active, row.TriggerIndex, row.FlagIndex,
                        row.CounterIndex, row.TimerIndex, row.GroupIndex, row.TargetGroupIndex,
                        row.ZoneIndex, row.ObjectiveIndex, row.QueryIndex, row.State,
                        row.UseCounterIndex, row.UseCounterAsAmount, row.UseCounterAsTime,
                        row.PlayerIndex, row.TargetPlayerIndex, row.Resource, row.Amount,
                        row.TimeMs, row.Radius, tables.Text(row.NationId), tables.Text(row.UnitSid),
                        row.DirectionRadians, tables.Text(row.UpgradeId), tables.Text(row.FormationId),
                        tables.Text(row.ExecuteState), tables.Text(row.StringRegister),
                        row.MarkerKind, tables.Text(row.MarkerProp)));
                }
            }

            var triggers = new List<C3MissionTrigger>();
            var resultTriggers = new List<C3MissionTrigger>();
            for (int index = 0; index < triggerRows.Length; index++)
            {
                MissionTriggerRow t = triggerRows[index];
                var item = new C3MissionTrigger(tables.Text(t.Name), t.InitialActive, t.Exists,
                    t.InitialActiveTime, triggerConditions[index].ToArray(), triggerActions[index].ToArray());
                if (t.IsResultTrigger) resultTriggers.Add(item);
                else triggers.Add(item);
            }

            return new C3MissionBlueprint(
                header.IsBattle,
                tables.Text(header.CampaignName),
                tables.Text(header.MissionName),
                header.DefaultDifficulty,
                tables.Text(header.LangTable),
                tables.Text(header.NameKey),
                tables.Text(header.DescriptionKey),
                players,
                flags,
                counters,
                timers,
                groups,
                zones,
                objectives,
                images,
                results,
                queries,
                triggers.ToArray(),
                resultTriggers.ToArray(),
                tables.Text(header.ScriptSource));
        }

        [C3SnapshotRow("world-mission-header")]
        private struct MissionHeaderRow
        {
            public bool IsBattle;
            public C3SnapshotText CampaignName;
            public C3SnapshotText MissionName;
            public int DefaultDifficulty;
            public C3SnapshotText LangTable;
            public C3SnapshotText NameKey;
            public C3SnapshotText DescriptionKey;
            public C3SnapshotText ScriptSource;
        }

        [C3SnapshotRow("world-mission-player")]
        private struct MissionPlayerRow
        {
            public int Index;
            public uint Slot;
            public C3SnapshotText Name;
            public C3SnapshotText Nation;
            public int Team;
            public int Difficulty;
            public bool IsAi;
        }

        [C3SnapshotRow("world-mission-flag")]
        private struct MissionFlagRow
        {
            public C3SnapshotText Name;
            public bool InitialActive;
        }

        [C3SnapshotRow("world-mission-counter")]
        private struct MissionCounterRow
        {
            public C3SnapshotText Name;
            public int InitialValue;
        }

        [C3SnapshotRow("world-mission-timer")]
        private struct MissionTimerRow
        {
            public C3SnapshotText Name;
            public bool InitialStarted;
            public bool InitialFinished;
            public float DurationMs;
            public float StartTimeSeconds;
        }

        [C3SnapshotRow("world-mission-group")]
        private struct MissionGroupRow
        {
            public C3SnapshotText Name;
        }

        [C3SnapshotRow("world-mission-group-member")]
        private struct MissionGroupMemberRow
        {
            public int GroupIndex;
            public ulong EntityId;
        }

        [C3SnapshotRow("world-mission-zone")]
        private struct MissionZoneRow
        {
            public C3SnapshotText Name;
            public float2 Center;
            public float2 Size;
            public bool InitialActive;
            public int FilterPlayerIndex;
            public int FilterGroupIndex;
            public bool LinkGroup;
            public bool UseAverage;
            public float AddRadius;
            public int LinkedGroupIndex;
            public bool OnlyUngrouped;
        }

        [C3SnapshotRow("world-mission-objective")]
        private struct MissionObjectiveRow
        {
            public C3SnapshotText Name;
            public C3SnapshotText LangTable;
            public C3SnapshotText LangKey;
            public float GameTime;
            public bool InitialVisible;
            public bool InitialDone;
        }

        [C3SnapshotRow("world-mission-image")]
        private struct MissionImageRow
        {
            public C3SnapshotText Name;
            public C3SnapshotText Material;
        }

        [C3SnapshotRow("world-mission-result")]
        private struct MissionResultRow
        {
            public C3SnapshotText Name;
            public C3SnapshotText LangTable;
            public C3SnapshotText LangKey;
            public int NextQueryIndex;
            public int ResultTriggerIndex;
            public int InitialExecuteCount;
        }

        [C3SnapshotRow("world-mission-query")]
        private struct MissionQueryRow
        {
            public C3SnapshotText Name;
            public C3SnapshotText LangTable;
            public C3SnapshotText LangKey;
            public int ImageIndex;
        }

        [C3SnapshotRow("world-mission-query-result")]
        private struct MissionQueryResultRow
        {
            public int QueryIndex;
            public int ResultIndex;
        }

        [C3SnapshotRow("world-mission-trigger")]
        private struct MissionTriggerRow
        {
            public bool IsResultTrigger;
            public C3SnapshotText Name;
            public bool InitialActive;
            public bool Exists;
            public float InitialActiveTime;
        }

        [C3SnapshotRow("world-mission-condition")]
        private struct MissionConditionRow
        {
            public int FlatTriggerIndex;
            public byte Kind;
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
            public byte Comparison;
            public float TimeMs;
            public C3SnapshotText ExecuteState;
            public C3SnapshotText StringRegister;
        }

        [C3SnapshotRow("world-mission-action")]
        private struct MissionActionRow
        {
            public int FlatTriggerIndex;
            public byte Kind;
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
            public C3SnapshotText NationId;
            public C3SnapshotText UnitSid;
            public float DirectionRadians;
            public C3SnapshotText UpgradeId;
            public C3SnapshotText FormationId;
            public C3SnapshotText ExecuteState;
            public C3SnapshotText StringRegister;
            public int MarkerKind;
            public C3SnapshotText MarkerProp;
        }
    }
}
