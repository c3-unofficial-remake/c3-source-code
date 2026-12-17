// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Bot;
using C3Gameplay;
using C3Runtime;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // What a server command runs against: the match server's world, its
    // recording and the addons that offer bots.
    internal sealed class C3ServerCommandContext
    {
        public C3ServerCommandContext(World world, Func<C3ReplayRecorder?> recorder, C3AddonRegistry? addons)
        {
            World = world;
            Recorder = recorder;
            Addons = addons;
        }

        public World World { get; }
        public Func<C3ReplayRecorder?> Recorder { get; }
        public C3AddonRegistry? Addons { get; }
        private int pending;

        // Saves still being written; a save's write ends on another thread.
        public int Pending => System.Threading.Volatile.Read(ref pending);
        internal void Began() => System.Threading.Interlocked.Increment(ref pending);
        internal void Ended() => System.Threading.Interlocked.Decrement(ref pending);
    }

    // The commands every match server takes, from its console and from a
    // client's chat. A client set registers them
    // without a context and forwards them; a server set runs them.
    internal static class C3ServerCommands
    {
        internal static void Register(C3CommandSet set, C3ServerCommandContext? context) =>
            RegisterFor(set, context == null ? null : () => context);

        internal static void RegisterFor(C3CommandSet set, Func<C3ServerCommandContext>? match, Func<bool>? available = null)
        {
            const C3CommandSide server = C3CommandSide.Server;
            set.Register(new C3Command("save", server, "ui.chat.command.save",
                "Writes a save checkpoint into the match file; answers with its tick and the file",
                match == null ? null : call => Save(match(), call), C3CommandArgument.Word("name", optional: true))
            {
                Permission = C3CommandPermission.Controller,
                Available = available
            });
            set.Register(new C3Command("seat", server, "ui.chat.command.seat",
                "Another bot takes the seat, the seat's script reloads from disk, or one of its options is set and it reloads",
                match == null ? null : call => Seat(match(), call), C3CommandArgument.Count("slot", 1),
                C3CommandArgument.Word("bot|reload|option", () => new[] { "bot", "reload", "option" }),
                C3CommandArgument.Rest("...", optional: true))
            {
                Permission = C3CommandPermission.SeesAll,
                Available = available,
                UsageText = "<slot> bot <package/type> | reload | option <key> <value>"
            });
            set.Register(new C3Command("result", server, "ui.chat.command.result",
                "Each bot's country: result, population, buildings, army value, kills",
                match == null ? null : call => call.Reply(Result(match())))
            {
                Permission = C3CommandPermission.SeesAll,
                Available = available
            });
            set.Register(new C3Command("stats", server, "ui.chat.command.stats",
                "Each bot's thinks, failed calls, main-thread and worker seconds, Lua memory, and its calls by name",
                match == null ? null : call => call.Reply(Stats(match())))
            {
                Permission = C3CommandPermission.SeesAll,
                Available = available
            });
        }

        private static C3BotSystem Bots(C3ServerCommandContext context) =>
            context.World.GetExistingSystemManaged<C3BotSystem>();

        private static ulong Tick(World world)
        {
            using EntityQuery clocks = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            return clocks.GetSingleton<C3SimulationClock>().Tick;
        }

        private static void Save(C3ServerCommandContext context, C3CommandCall call)
        {
            if (context.Recorder() is not { } file)
                throw new C3CommandFailed("The match records to no file; start it with -c3-match <file>.");
            context.Began();
            file.Snapshot(C3SaveKind.Save, call.Word(0), flushed =>
            {
                context.Ended();
                if (flushed.SnapshotTick is { } tick) call.Reply($"tick={tick} file={C3CommandSet.Quoted(file.Path)}");
                else call.Fail("The snapshot was not written.");
            });
        }

        private static void Seat(C3ServerCommandContext context, C3CommandCall call)
        {
            uint slot = (uint)call.Count(0);
            IReadOnlyList<string> rest = call.Rest(2);
            C3BotSystem bots = Bots(context);
            switch (call.Word(1))
            {
                case "bot" when rest.Count == 1:
                    C3BotAddon package = C3BotAddon.Playing(C3BotAddon.Configured(context.Addons), rest[0])
                        ?? throw new C3CommandFailed($"No bot addon plays {rest[0]}.");
                    bots.Seat(slot, package, rest[0]);
                    break;
                case "reload" when rest.Count == 0:
                    bots.Reload(slot);
                    break;
                case "option" when rest.Count == 2:
                    bots.Reload(slot, rest[0], rest[1]);
                    break;
                default:
                    throw call.Usage();
            }

            call.Reply(string.Empty);
        }

        // What result answers: each bot's country, its result and what it holds.
        private sealed class MatchResult
        {
            [JsonProperty("tick")] public ulong Tick;
            [JsonProperty("turn")] public ulong Turn;
            [JsonProperty("seats")] public List<SeatResult> Seats = new();
        }

        private sealed class SeatResult
        {
            [JsonProperty("slot")] public uint Slot;
            [JsonProperty("bot")] public string Bot = string.Empty;
            [JsonProperty("result")] public string Result = string.Empty;
            [JsonProperty("population")] public int Population;
            [JsonProperty("buildings")] public int Buildings;
            [JsonProperty("armyValue")] public int ArmyValue;
            [JsonProperty("kills")] public int Kills;
        }

        // What stats answers: each seat's calls into its script.
        private sealed class SeatStats
        {
            [JsonProperty("slot")] public uint Slot;
            [JsonProperty("thinks")] public int Thinks;
            [JsonProperty("failed")] public int Failed;
            [JsonProperty("seconds")] public double Seconds;
            [JsonProperty("worker_seconds")] public double WorkerSeconds;
            // The seat's calls by name, of every think.
            [JsonProperty("calls", NullValueHandling = NullValueHandling.Ignore)] public Dictionary<string, long>? Calls;
            [JsonProperty("memory_bytes")] public long MemoryBytes;
        }

        private static string Result(C3ServerCommandContext context)
        {
            EntityManager entities = context.World.EntityManager;
            C3BotSystem bots = Bots(context);
            using EntityQuery players = entities.CreateEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            using NativeArray<Entity> found = players.ToEntityArray(Allocator.Temp);
            C3WorldCatalogAccess.TryGet(entities, out C3WorldCatalogs? catalogs);
            MatchResult result = new() { Tick = Tick(context.World), Turn = bots.Turn };
            foreach (C3LuaBot bot in bots.Bots)
                foreach (Entity player in found)
                {
                    if (entities.GetComponentData<C3PlayerResourceLedger>(player).PlayerSlot != bot.Slot) continue;
                    C3PlayerMatchState state = entities.HasComponent<C3PlayerMatchState>(player)
                        ? entities.GetComponentData<C3PlayerMatchState>(player)
                        : default;
                    SeatResult seat = new()
                    {
                        Slot = bot.Slot, Bot = bot.Package.Id + "/" + bot.Seat.Type,
                        Result = state.Result.ToString().ToLowerInvariant()
                    };
                    if (C3PlayerEconomies.Of(entities).TryGet(entities, player, out C3PlayerEconomyState? economy))
                    {
                        seat.Population = economy!.Population;
                        seat.Kills = economy.Kills;
                        foreach (KeyValuePair<C3NationUnitId, C3ObjectCounts> count in economy.ObjectCounts)
                        {
                            if (catalogs == null || !catalogs.NationUnits.TryGet(count.Key, out C3NationUnit? definition))
                                continue;
                            if (definition.Definition.Building) seat.Buildings += count.Value.Completed;
                            else if (definition.Definition.Usage != C3ObjectUsage.Peasant)
                                seat.ArmyValue += count.Value.Completed * definition.Definition.Score;
                        }
                    }

                    result.Seats.Add(seat);
                }

            return JsonConvert.SerializeObject(result);
        }

        private static string Stats(C3ServerCommandContext context)
        {
            List<SeatStats> seats = new();
            foreach (C3LuaBot bot in Bots(context).Bots)
                seats.Add(new SeatStats
                {
                    Slot = bot.Slot, Thinks = bot.Thinks, Failed = bot.FailedThinks, Seconds = Math.Round(bot.Seconds, 3),
                    WorkerSeconds = Math.Round(bot.WorkerSeconds, 3), Calls = bot.Direct.CallCounts(),
                    MemoryBytes = bot.StateBytes
                });
            return JsonConvert.SerializeObject(new { seats });
        }
    }
}
