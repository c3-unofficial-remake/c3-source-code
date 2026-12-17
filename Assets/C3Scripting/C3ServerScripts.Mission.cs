// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Bot;
using C3Gameplay;
using C3Lua;
using C3Runtime;
using C3World;
using Newtonsoft.Json.Linq;

namespace C3Scripting
{
    internal sealed partial class C3ServerScripts
    {
        private const double MissionStepSeconds = 5.0;

        private int missionCustomRef;
        private readonly Dictionary<string, int> missionMethods = new(StringComparer.Ordinal);
        private C3MissionRuntimeSystem? missionEffects;
        private C3MissionBlueprint? missionBlueprint;
        private readonly HashSet<string> missionStateNames = new(StringComparer.OrdinalIgnoreCase);

        // The match's runtime, made for it where it has none yet with the
        // user's scripts folder as @pkg, as the console's is.
        public static C3ServerScripts ForMatch(C3ServerSession session)
        {
            if (session.Scripts is { } running) return running;
            C3ServerOptions options = session.Options;
            string package = options.UserData?.Scripts ??
                Path.Combine(C3GameInstallation.Builtin, C3LuaState.Vanilla);
            return Create(session, options.Install?.ResolveGameRoot() ?? string.Empty, C3MatchAddons.Of(session), package, options.UserData);
        }

        // Loads the match's mission into this runtime: its imported states
        // transpiled by @original/mission, then its progression.
        public void StartMission(C3MissionBlueprint mission, int difficulty, C3MissionRuntimeSystem? effects)
        {
            if (missionCustomRef != 0) throw new InvalidOperationException("The match's runtime already runs a mission.");
            missionEffects = effects;
            missionBlueprint = mission;
            C3MapImportData tags = Server.Bootstrap.Catalogs.ImportMetadata is C3MapImportData imported ? imported : default;
            LoadMissionStates(mission, tags);
            CreateMissionController(difficulty, tags);
        }

        private void LoadMissionStates(C3MissionBlueprint mission, C3MapImportData tags)
        {
            C3ScriptHost runtime = host!;
            string name = string.IsNullOrEmpty(mission.MissionName) ? "mission" : mission.MissionName;
            Dictionary<string, int> compiled = CompileStates(name, mission.ScriptSource);
            int moduleRef = runtime.RequireModule("@original/mission", MissionStepSeconds);
            try
            {
                // The compiled states, bound to the engine's services.
                CallField(moduleRef, "create", stack =>
                {
                    C3Luau.CreateTable(stack, 0, compiled.Count);
                    foreach ((string state, int chunk) in compiled)
                    {
                        C3Luau.PushReference(stack, chunk);
                        C3Luau.SetField(stack, -2, C3Luau.Key(state));
                    }
                    C3LuaRecords.Push(stack, in tags);
                    return 2;
                }, MissionStepSeconds, stack =>
                {
                    if (C3Luau.GetTop(stack) < 1 || C3Luau.Type(stack, -1) != C3Luau.Table)
                        throw new C3LuaException("@original/mission.create returned no runtime.");
                    missionCustomRef = C3Luau.Reference(stack, -1);
                });
            }
            finally
            {
                foreach (int chunk in compiled.Values) runtime.Release(chunk);
                runtime.Release(moduleRef);
            }
        }

        // The states an imported mission script transpiles to, each compiled
        // (C3ScriptHost.CompileChunk), by name.
        internal Dictionary<string, int> CompileStates(string name, string source)
        {
            C3ScriptHost runtime = host!;
            var emitted = new List<(string Name, string Lua)>();
            int moduleRef = runtime.RequireModule("@original/mission", MissionStepSeconds);
            var compiled = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                CallField(moduleRef, "transpile", stack =>
                {
                    C3Luau.Push(stack, name + ".aix");
                    C3Luau.Push(stack, source);
                    return 2;
                }, MissionStepSeconds, stack =>
                {
                    if (C3Luau.GetTop(stack) < 1 || C3Luau.Type(stack, -1) != C3Luau.Table)
                        throw new C3LuaException("@original/mission.transpile returned no table.");
                    C3Luau.PushNil(stack);
                    while (C3Luau.Next(stack, -2) != 0)
                    {
                        string? state = C3Luau.Text(stack, -2);
                        string? lua = C3Luau.Text(stack, -1);
                        if (!string.IsNullOrEmpty(state) && !string.IsNullOrEmpty(lua))
                            emitted.Add((state!, lua!));
                        C3Luau.SetTop(stack, -2);
                    }
                });
                missionStateNames.Clear();
                foreach ((string state, string lua) in emitted)
                {
                    compiled[state] = runtime.CompileChunk($"{name}/{state}", lua);
                    missionStateNames.Add(state);
                }
                return compiled;
            }
            catch
            {
                foreach (int chunk in compiled.Values) runtime.Release(chunk);
                throw;
            }
            finally
            {
                runtime.Release(moduleRef);
            }
        }

        // Calls a function of a module's table.
        private void CallField(int table, string field, Func<IntPtr, int> push, double limitSeconds, Action<IntPtr> read)
        {
            int function = 0;
            host!.Read(stack =>
            {
                C3Luau.PushReference(stack, table);
                C3Luau.GetField(stack, -1, C3Luau.Key(field));
                function = C3Luau.Reference(stack, -1);
            });
            try
            {
                host.Call(function, push, limitSeconds, read);
            }
            finally
            {
                host.Release(function);
            }
        }

        private void CreateMissionController(int difficulty, C3MapImportData tags)
        {
            C3ScriptHost runtime = host!;
            int module = runtime.RequireModule("@vanilla/missions/runtime", MissionStepSeconds);
            try
            {
                runtime.Call(module, stack =>
                {
                    C3Luau.PushReference(stack, missionCustomRef);
                    C3Luau.PushNumber(stack, difficulty);
                    C3LuaRecords.Push(stack, in tags);
                    return 3;
                }, MissionStepSeconds, stack =>
                {
                    foreach (string method in new[] { "tick", "reply", "save", "load", "joined", "sync_ai", "sync_world", "trigger_active" })
                    {
                        C3Luau.GetField(stack, -1, C3Luau.Key(method));
                        missionMethods[method] = C3Luau.Reference(stack, -1);
                        C3Luau.SetTop(stack, -2);
                    }
                });
            }
            finally { runtime.Release(module); }
        }

        internal C3MissionRuntimeSystem? MissionEffects => missionEffects;

        // The mission as its progression reads it: every index and text as
        // the blueprint keeps it, and each player's slot.
        internal C3MissionDefinitionData MissionDefinition()
        {
            C3MissionBlueprint mission = missionBlueprint ?? throw new C3LuaException("The match runs no mission.");
            C3MissionTriggerData[] Triggers(IReadOnlyList<C3MissionTrigger> triggers) => triggers.Select(trigger =>
                new C3MissionTriggerData
                {
                    InitialActive = trigger.Exists && trigger.InitialActive,
                    InitialActiveTime = trigger.InitialActiveTime,
                    Conditions = (trigger.Exists ? trigger.Conditions : Array.Empty<C3MissionCondition>()).Select(condition =>
                        new C3MissionConditionData
                        {
                            Kind = condition.Kind,
                            Active = condition.Active,
                            TriggerIndex = condition.TriggerIndex,
                            FlagIndex = condition.FlagIndex,
                            CounterIndex = condition.CounterIndex,
                            TimerIndex = condition.TimerIndex,
                            GroupIndex = condition.GroupIndex,
                            ZoneIndex = condition.ZoneIndex,
                            ResultIndex = condition.ResultIndex,
                            State = condition.State,
                            UseCounterIndex = condition.UseCounterIndex,
                            UseCounterAsAmount = condition.UseCounterAsAmount,
                            UseCounterAsTime = condition.UseCounterAsTime,
                            PlayerIndex = condition.PlayerIndex,
                            Difficulty = condition.Difficulty,
                            Resource = condition.Resource,
                            Amount = condition.Amount,
                            Comparison = condition.Comparison,
                            TimeMs = condition.TimeMs,
                            ExecuteState = condition.ExecuteState,
                            StringRegister = condition.StringRegister,
                        }).ToArray(),
                    Actions = (trigger.Exists ? trigger.Actions : Array.Empty<C3MissionAction>()).Select(action =>
                        new C3MissionActionData
                        {
                            Kind = action.Kind,
                            Active = action.Active,
                            TriggerIndex = action.TriggerIndex,
                            FlagIndex = action.FlagIndex,
                            CounterIndex = action.CounterIndex,
                            TimerIndex = action.TimerIndex,
                            GroupIndex = action.GroupIndex,
                            TargetGroupIndex = action.TargetGroupIndex,
                            ZoneIndex = action.ZoneIndex,
                            ObjectiveIndex = action.ObjectiveIndex,
                            QueryIndex = action.QueryIndex,
                            State = action.State,
                            UseCounterIndex = action.UseCounterIndex,
                            UseCounterAsAmount = action.UseCounterAsAmount,
                            UseCounterAsTime = action.UseCounterAsTime,
                            PlayerIndex = action.PlayerIndex,
                            TargetPlayerIndex = action.TargetPlayerIndex,
                            Resource = action.Resource,
                            Amount = action.Amount,
                            TimeMs = action.TimeMs,
                            Radius = action.Radius,
                            NationId = action.NationId,
                            UnitSid = action.UnitSid,
                            DirectionRadians = action.DirectionRadians,
                            UpgradeId = action.UpgradeId,
                            FormationId = action.FormationId,
                            ExecuteState = action.ExecuteState,
                            StringRegister = action.StringRegister,
                            MarkerKind = action.MarkerKind,
                            MarkerProp = action.MarkerProp,
                        }).ToArray(),
                }).ToArray();
            return new C3MissionDefinitionData
            {
                IsBattle = mission.IsBattle,
                MissionName = mission.MissionName,
                LangTable = mission.LangTable,
                DefaultDifficulty = mission.DefaultDifficulty,
                Triggers = Triggers(mission.Triggers),
                ResultTriggers = Triggers(mission.ResultTriggers),
                Flags = mission.Flags.Select(item => new C3MissionFlagData { InitialActive = item.InitialActive }).ToArray(),
                Counters = mission.Counters.Select(item => new C3MissionCounterData { InitialValue = item.InitialValue }).ToArray(),
                Timers = mission.Timers.Select(item => new C3MissionTimerData
                {
                    InitialStarted = item.InitialStarted,
                    InitialFinished = item.InitialFinished,
                    DurationMs = item.DurationMs,
                    StartTimeSeconds = item.StartTimeSeconds,
                }).ToArray(),
                Groups = mission.Groups.Select(item => new C3MissionGroupData
                {
                    InitialMembers = item.InitialMembers.Select(id => id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray(),
                }).ToArray(),
                Zones = mission.Zones.Select(item => new C3MissionZoneData
                {
                    Center = item.Center,
                    Size = item.Size,
                    LinkGroup = item.LinkGroup,
                    LinkedGroupIndex = item.LinkedGroupIndex,
                    UseAverage = item.UseAverage,
                    AddRadius = item.AddRadius,
                }).ToArray(),
                Objectives = mission.Objectives.Select(item => new C3MissionObjectiveDefinitionData
                {
                    LangTable = item.LangTable,
                    LangKey = item.LangKey,
                    InitialVisible = item.InitialVisible,
                    InitialDone = item.InitialDone,
                    GameTime = item.GameTime,
                }).ToArray(),
                Results = mission.Results.Select(item => new C3MissionResultData
                {
                    LangTable = item.LangTable,
                    LangKey = item.LangKey,
                    InitialExecuteCount = item.InitialExecuteCount,
                    NextQueryIndex = item.NextQueryIndex,
                    ResultTriggerIndex = item.ResultTriggerIndex,
                }).ToArray(),
                Queries = mission.Queries.Select(item => new C3MissionQueryDefinitionData
                {
                    LangTable = item.LangTable,
                    LangKey = item.LangKey,
                    Portrait = (uint)item.ImageIndex < (uint)mission.Images.Count ? mission.Images[item.ImageIndex].Material : string.Empty,
                    ResultIndices = item.ResultIndices.ToArray(),
                }).ToArray(),
                Players = mission.Players.Select(item => new C3MissionPlayerDefinitionData
                {
                    Slot = (int)item.SlotId.Value,
                    NationId = item.NationId,
                    Team = item.Team,
                    IsAi = item.IsAi,
                }).ToArray(),
                ScriptNames = missionStateNames.Select(name => name.ToLowerInvariant()).ToArray()
            };
        }

        public void StepMission(float gameTime, bool online) => CallMission("tick", gameTime, online);
        public void ReplyMission(int slot, int query, int result, float gameTime, bool online) =>
            CallMission("reply", slot, query, result, gameTime, online);

        public void MissionJoined(int peer, int slot) => CallMission("joined", peer, slot);
        public void SyncMissionAi() => CallMission("sync_ai");
        public void SyncMissionWorld(bool online) => CallMission("sync_world", online);
        public bool MissionTriggerActive(int index)
        {
            bool value = false;
            host!.Call(missionMethods["trigger_active"], stack => { C3Luau.PushNumber(stack, index); return 1; },
                MissionStepSeconds, stack => value = C3Luau.ToBoolean(stack, -1) != 0);
            return value;
        }

        // Whether the mission's progression runs now: what it calls is the
        // match's own, as the launch's script's is (Trusted).
        private bool missionCalling;

        private void CallMission(string method, params object[] arguments)
        {
            missionCalling = true;
            try
            {
                host!.Call(missionMethods[method], stack =>
                {
                    foreach (object argument in arguments)
                    {
                        if (argument is bool flag) C3Luau.PushBoolean(stack, flag ? 1 : 0);
                        else C3Luau.PushNumber(stack, Convert.ToDouble(argument, System.Globalization.CultureInfo.InvariantCulture));
                    }
                    return arguments.Length;
                }, MissionStepSeconds, _ => { });
            }
            finally
            {
                missionCalling = false;
            }
        }

        // The mission's checkpoints and its outcome are the match's
        // progression's, its script's and the console's, never an addon's.
        internal void MissionTrusted(string call) => Trusted(call);

        public JToken SaveMission()
        {
            JToken saved = null!;
            host!.Call(missionMethods["save"], _ => 0, MissionStepSeconds, stack => saved = C3LuaJson.Read(stack, -1));
            return saved;
        }

        public void LoadMission(JToken saved) => host!.Call(missionMethods["load"], stack =>
        {
            C3LuaJson.Push(stack, saved);
            return 1;
        }, MissionStepSeconds, _ => { });
    }
}
