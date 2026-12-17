// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using C3Gameplay;
using C3Lua;
using C3Perception;
using C3Runtime;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Profiling;
using Debug = UnityEngine.Debug;

namespace C3Bot
{
    // Plays an authority world's AI seats with their bot addons' scripts
    // (C3LuaBot). Every turn each seat thinks once, on a
    // think worker, the seats' starts spread over the turn: a seat's start
    // builds its team's perception index, and before each tick the main thread drains the
    // seats that are back and admits what they sent. A slow bot delays only
    // bots, and the match never waits for one. A stepped match (Stepper) is
    // the exception: it plays no tick before its turn's thinks have ended.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(C3NetworkTransportSystem))]
    public partial class C3BotSystem : SystemBase
    {
        // The original AI thinks every 2.4 s of game time.
        internal const int TurnTicks = 77;

        // Events a seat that does not think keeps for its next think.
        private const int MaximumPendingEvents = 8192;

        private static readonly ProfilerMarker UpdateMarker = new("C3.Bots.Update");
        private static readonly ProfilerMarker IndexMarker = new("C3.Perception.Index");

        private readonly List<C3LuaBot> bots = new();
        private double retiredWorkerSeconds;
        private int retiredFailedThinks;
        // What each slot's bot kept at the continued save, by the bot type
        // that kept it, until a bot of that type takes the seat.
        private readonly Dictionary<uint, C3BotStateRow> kept = new();
        private readonly Dictionary<uint, C3BotBrief> briefs = new();
        private C3BotService? service;
        private C3BotWorkers? workers;
        private C3PerceptionFeed? feed;
        private C3BotDefinitions? definitions;
        private NativeHashMap<ulong, Unity.Mathematics.double2> lastCommands;
        private Func<C3ReplayRecorder?>? recorder;
        private IReadOnlyList<WorldParticipant> participants = Array.Empty<WorldParticipant>();
        private IReadOnlyList<C3RosterCountry> countries = Array.Empty<C3RosterCountry>();
        private C3MapPreview preview;
        // The first turn's first tick, and the tick of the last update.
        private long firstTurnTick = -1;
        private long lastTick;
        // The index is being built for these seats, which start on turnTick.
        private bool awaiting;
        private readonly List<C3LuaBot> starting = new();
        private readonly HashSet<int> startingTeams = new();
        private IReadOnlyList<C3BotAddon>? availablePackages;
        private long now;

        internal IReadOnlyList<C3LuaBot> Bots => bots;

        // The seats' history for the bot debugger, while it records.
        internal C3BotTrace Trace { get; } = new();
        internal ulong Turn { get; private set; }

        // What every seat's random numbers start from; a match that names
        // none draws one.
        internal uint Seed { get; set; } = (uint)new System.Random().Next(1, int.MaxValue);

        // Set for a match played in steps (C3ServerConsole): a turn's thinks
        // run to their end before its first tick, and only while ticks are owed.
        internal C3FixedRateManager? Stepper { get; set; }

        // Ticks after its turn's start a think's orders are admitted, or when
        // the think ends if later: a think's length on this machine moves
        // its orders only past this, so a stepped match and a played one
        // land them alike. Below TurnTicks.
        internal int OrderDelayTicks { get; set; } = DefaultOrderDelayTicks;

        // A think's call limit (C3LuaBot), in ticks.
        internal const int DefaultOrderDelayTicks = 8;

        // Ended thinks whose orders are not due yet, admitted in seat order.
        private readonly Dictionary<C3LuaBot, C3BotOutbox> held = new();
        private ulong turnTick;

        // Set before a seat is taken: where the bots' log lines go instead
        // of the match file.
        internal Action<C3BotLogRow>? LogSink { get; set; }

        // The index the last start built, for tests and measures.
        internal C3PerceptionIndex? Index => feed?.Published;

        // The last index built with the slot's team's section.
        internal C3PerceptionIndex? IndexOf(uint slot) =>
            Index is { } index && index.TeamOfSlot[(int)slot] is var team and >= 0 ? feed!.Latest(team) : null;

        // Ticks into each turn the seat at this place of the seats starts its
        // think: the seats' starts spread evenly over the turn.
        internal static int Offset(int seat, int seats) => seat * TurnTicks / seats;

        // A call into a seat's script failed: the slot, the turn and why.
        internal event Action<uint, ulong, string>? ThinkFailed;

        protected override void OnCreate()
        {
            RequireForUpdate<C3SimulationClock>();
            lastCommands = new NativeHashMap<ulong, Unity.Mathematics.double2>(1024, Allocator.Persistent);
            Enabled = false;
        }

        // The roster's AI seats are played by the bot addons; the players
        // see the seats whose bot does not run as idle. What the bots log and
        // report goes into the match file the recorder writes, if any.
        // Without addons every AI seat stays idle, as does one whose addon the
        // host's settings turn off; a botSeed of 0 keeps the drawn Seed.
        internal void ServeSeats(C3MatchRoster roster, C3MatchPlayersServer? players,
            IReadOnlyList<WorldParticipant> participants, C3MapPreview preview, C3AddonRegistry? addons, C3SettingsValues? settings, int botSeed,
            Func<C3ReplayRecorder?>? recorder = null, bool skipAutoSeat = false)
        {
            this.participants = participants;
            this.preview = preview;
            this.recorder = recorder;
            countries = roster.Countries;
            if (botSeed != 0) Seed = (uint)botSeed;
            availablePackages = addons == null ? Array.Empty<C3BotAddon>()
                : settings is { } values ? C3BotAddon.Configured(addons, values) : C3BotAddon.Configured(addons);
            if (skipAutoSeat) return;
            IReadOnlyList<C3BotAddon>? packages = availablePackages;
            foreach (C3RosterCountry country in roster.Countries)
            {
                // Idle by choice: no bot, and no warning.
                if (country.Bot == null || country.Bot.Id == C3BotTypes.Idle.Id) continue;
                uint slot = country.Slot.Value;
                string type = country.Bot.Id;
                if (C3BotAddon.Playing(packages, type) is not { } package)
                {
                    Debug.LogWarning($"C3 AI seat {slot} stays idle: no bot addon plays {type}.");
                    players?.SetBotIdle(country.Slot);
                    continue;
                }

                try
                {
                    Seat(slot, package, type);
                }
                catch (Exception exception) when (exception is C3LuaException or IOException)
                {
                    Debug.LogError($"C3 AI seat {slot} stays idle: {type} did not load: {exception.Message}");
                    players?.SetBotIdle(country.Slot);
                }
            }
        }

        // The slot is played by an addon's bot type from the next turn on,
        // in place of the bot that played it. options go over the addon's
        // own. Throws C3LuaException or IOException, leaving the seat as it
        // was, when the script does not load.
        internal void Seat(uint slot, C3BotAddon package, string type,
            IReadOnlyDictionary<string, string>? options = null)
        {
            service ??= new C3BotService(World, recorder) { LogSink = LogSink };
            if (definitions == null && C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? catalogs))
                definitions = C3BotDefinitions.Create(catalogs);
            Dictionary<string, string> merged = new(package.Options);
            if (options != null)
                foreach (KeyValuePair<string, string> option in options) merged[option.Key] = option.Value;
            Seat seat = new()
            {
                Slot = slot, Package = package.Id, Type = type[(type.IndexOf('/') + 1)..],
                Seed = unchecked(Seed * 2654435761u + slot)
            };
            foreach (WorldParticipant participant in participants)
                if (participant.SlotId.Value == slot)
                    (seat.Team, seat.Nation, seat.Color) = (participant.Team, participant.CountrySid, participant.Color);
            foreach (C3RosterCountry country in countries)
                if (country.Slot.Value == slot) seat.Name = country.NameKey ?? string.Empty;
            int index = bots.FindIndex(bot => bot.Slot == slot);
            C3LuaBot seated = C3LuaBot.Create(World, service, seat, merged, package, definitions);
            seated.Failed += (bot, turn, message) => ThinkFailed?.Invoke(bot.Slot, turn, message);
            seated.FinishAndAdmit = Settle;
            seated.Traced = Trace.Log;
            seated.Direct.Now = () => (ulong)Interlocked.Read(ref now);
            seated.Direct.Preview = preview;
            foreach (WorldParticipant participant in participants)
                seated.Direct.Teams[participant.SlotId.Value] = participant.Team;
            workers ??= C3BotWorkers.Start(C3BotWorkers.DefaultCount);
            if (index < 0) bots.Add(seated);
            else
            {
                Settle(bots[index]);
                KeepPerformance(bots[index]);
                bots[index].Dispose();
                bots[index] = seated;
            }

            // The new script's first brief still compares the slots' results
            // with the old one's last, so a change between them is an event.
            if (briefs.Remove(slot, out C3BotBrief? old)) briefs[slot] = new C3BotBrief { Results = old.Results };
            feed ??= C3PerceptionFeed.Create(World);
            C3VisionSystem? vision = World.GetExistingSystemManaged<C3VisionSystem>();
            vision?.RefreshBeforeFirstStep();
            if (vision != null) World.GetExistingSystemManaged<C3TeamMemorySystem>()?.Track(vision.TeamOf(slot));
            // The static layer is built once; while the match loads, a seat
            // takes it there rather than in the first turn.
            if (service != null && World.GetExistingSystemManaged<C3TeamMemorySystem>() is { Ready: true } memory)
                feed.Map(service.BotTerrain, memory.Grid);

            if (kept.Remove(slot, out C3BotStateRow row) && row.Type == package.Id + "/" + seat.Type) seated.Load(row.Value);
            Enabled = true;
            Debug.Log($"C3 AI seat {slot} is played by {package.Id}/{seat.Type}");
        }

        // The slot plays no bot from now on (the editor's Idle).
        internal void Unseat(uint slot)
        {
            int index = bots.FindIndex(bot => bot.Slot == slot);
            if (index < 0) return;
            Settle(bots[index]);
            KeepPerformance(bots[index]);
            bots[index].Dispose();
            bots.RemoveAt(index);
            briefs.Remove(slot);
        }

        // Seats a mission AI bot on slot at the requested difficulty tier (0..4),
        // or no-ops if a bot already plays that slot.
        internal bool EnableMissionAi(uint slot, int difficulty)
        {
            foreach (C3LuaBot existing in bots)
                if (existing.Slot == slot) return true;
            if (availablePackages == null || availablePackages.Count == 0) return false;
            C3BotAddon? chosen = null;
            string? chosenType = null;
            foreach (C3BotAddon package in availablePackages)
            {
                foreach (C3BotType type in package.Types)
                {
                    if (type.MissionDifficulty != difficulty) continue;
                    chosen = package;
                    chosenType = type.Id;
                    break;
                }
                if (chosen != null) break;
            }
            if (chosen == null || chosenType == null) return false;
            try
            {
                Seat(slot, chosen, chosenType);
                return true;
            }
            catch (Exception exception) when (exception is C3LuaException or IOException)
            {
                Debug.LogWarning($"C3 mission AI seat {slot} failed: {exception.Message}");
                return false;
            }
        }

        internal void DisableMissionAi(uint slot) => Unseat(slot);

        // The seat's script as it is on disk now, with what the old one's
        // save() kept and, when given, one more option. Throws as Seat does.
        internal void Reload(uint slot, string? option = null, string? value = null)
        {
            C3LuaBot bot = bots.Find(candidate => candidate.Slot == slot)
                ?? throw new InvalidOperationException($"No bot plays slot {slot}.");
            Dictionary<string, string> options = new(bot.Options);
            if (option != null) options[option] = value ?? string.Empty;
            C3BotAddon package = C3BotAddon.Load(C3AddonRegistry.Read(bot.Package.Directory, bot.Package.Addon.Source));
            string type = package.Id + "/" + bot.Seat.Type;
            if (bot.Save() is { } state) kept[slot] = new C3BotStateRow(slot, type, state);
            Seat(slot, package, type, options);
        }

        // What every seat keeps now, for a save: their thinks end and what
        // they sent is admitted first.
        internal List<C3BotStateRow> SaveStates()
        {
            List<C3BotStateRow> rows = new();
            foreach (C3LuaBot bot in bots)
                if (bot.Save() is { } state)
                    rows.Add(new C3BotStateRow(bot.Slot, bot.Package.Id + "/" + bot.Seat.Type, state));
            return rows;
        }

        // A continued match's, from its snapshot's rows; another machine
        // wrote them. A seat of another bot type, or of none, gets none.
        internal void RestoreStates(IReadOnlyList<C3BotStateRow> rows)
        {
            kept.Clear();
            foreach (C3BotStateRow row in rows)
            {
                C3LuaBot? bot = bots.Find(candidate => candidate.Slot == row.Slot);
                if (bot == null) kept[row.Slot] = row;
                else if (row.Type == bot.Package.Id + "/" + bot.Seat.Type) bot.Load(row.Value);
            }
        }

        // What the bots have taken of the main thread in all, and the most
        // of one frame; what the last index build took.
        internal double ThinkSeconds { get; private set; }
        internal double LongestFrameSeconds { get; private set; }
        internal double IndexSeconds { get; private set; }
        // Main-thread seconds by part, of every frame: the index builds, the
        // briefs, the admissions and the rest of collecting.
        internal double IndexTotalSeconds { get; private set; }
        internal double BriefSeconds { get; private set; }
        internal double AdmitSeconds { get; private set; }
        internal double CollectSeconds { get; private set; }
        internal double LastFrameSeconds { get; private set; }
        internal double WindowLongestFrameSeconds { get; private set; }

        internal C3BotPerformance Performance()
        {
            double lua = retiredWorkerSeconds;
            foreach (C3LuaBot bot in bots) lua += bot.WorkerSeconds;
            return new C3BotPerformance(bots.Count, ThinkSeconds, LongestFrameSeconds,
                IndexTotalSeconds, BriefSeconds, AdmitSeconds, CollectSeconds, lua,
                World.GetExistingSystemManaged<C3TeamMemorySystem>()?.Seconds ?? 0,
                feed?.TotalTruthSeconds ?? 0, FailedThinks);
        }

        internal void ResetPerformanceWindow() => WindowLongestFrameSeconds = 0;

        private void KeepPerformance(C3LuaBot bot)
        {
            retiredWorkerSeconds += bot.WorkerSeconds;
            retiredFailedThinks += bot.FailedThinks;
        }

        // Calls into the scripts that failed or ran past their limit, of
        // every seat.
        internal int FailedThinks
        {
            get
            {
                int failed = retiredFailedThinks;
                foreach (C3LuaBot bot in bots) failed += bot.FailedThinks;
                return failed;
            }
        }

        protected override void OnUpdate()
        {
            LastFrameSeconds = 0;
            if (bots.Count == 0) feed?.Complete();
            if (bots.Count == 0 || Stepper is { Owed: 0 }) return;
            using ProfilerMarker.AutoScope scope = UpdateMarker.Auto();
            long started = Stopwatch.GetTimestamp();
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            Interlocked.Exchange(ref now, (long)tick);
            AdmitDue(tick);
            // The turn's index builds a team a frame.
            if (awaiting && feed is { Pending: true } && !feed.Ready) feed.Step();
            if (awaiting && (feed is not { Pending: true } || feed.Ready)) Dispatch();
            long collecting = Stopwatch.GetTimestamp();
            Collect();
            CollectSeconds += (Stopwatch.GetTimestamp() - collecting) / (double)Stopwatch.Frequency;
            // A stepped match thinks before its first tick.
            if (firstTurnTick < 0) (firstTurnTick, lastTick) = ((long)tick + (Stepper != null ? 0 : TurnTicks), (long)tick - 1);
            if (Passed(0, (long)tick))
            {
                Turn++;
                PruneCommands();
            }

            List<C3LuaBot>? due = null;
            for (int seat = 0; seat < bots.Count; seat++)
                if (Passed(Offset(seat, bots.Count), (long)tick))
                    (due ??= new List<C3LuaBot>()).Add(bots[seat]);
            lastTick = (long)tick;
            if (due != null) StartTurn(due, tick);

            if (Stepper != null)
            {
                // The seats that start think to their end before this tick,
                // all of them at once; then each is admitted in seat order,
                // whichever worker ended first.
                while (bots.Exists(bot => bot.State is C3LuaBot.Phase.Queued or C3LuaBot.Phase.Running))
                    workers!.Wait(100);
                Collect();
            }

            double spent = (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency;
            ThinkSeconds += spent;
            LastFrameSeconds = spent;
            WindowLongestFrameSeconds = Math.Max(WindowLongestFrameSeconds, spent);
            LongestFrameSeconds = Math.Max(LongestFrameSeconds, spent);
        }

        // The last commands of units that are gone are dropped.
        private void PruneCommands()
        {
            if (lastCommands.Count == 0) return;
            C3AuthorityCommandExecutionSystem? lookup = World.GetExistingSystemManaged<C3AuthorityCommandExecutionSystem>();
            if (lookup == null) return;
            using NativeArray<ulong> units = lastCommands.GetKeyArray(Allocator.Temp);
            foreach (ulong unit in units)
                if (!lookup.TryGetIndexedEntity(unit, out Entity entity) || !EntityManager.Exists(entity) ||
                    EntityManager.HasComponent<C3LifeState>(entity) && !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive)
                    lastCommands.Remove(unit);
        }

        // A tick the given ticks into a turn came since the last update.
        private bool Passed(int offset, long tick)
        {
            long first = firstTurnTick + offset;
            if (tick < first) return false;
            return lastTick < first || (tick - first) / TurnTicks != (lastTick - first) / TurnTicks;
        }

        // Starts the index of the seats' teams that need one on the job workers. The seats
        // follow once it is done: the next frame, or at once in a stepped
        // match.
        private void StartTurn(List<C3LuaBot> due, ulong tick)
        {
            C3TeamMemorySystem? memory = World.GetExistingSystemManaged<C3TeamMemorySystem>();
            // The last turn's build, still on the job workers (a fast-forward
            // outruns it), ends and is delivered before the next one reads
            // the truth tables it reads.
            if (awaiting)
            {
                if (feed is { Pending: true }) feed.Step(true);
                Dispatch();
            }

            awaiting = true;
            turnTick = tick;
            starting.Clear();
            starting.AddRange(due);
            startingTeams.Clear();
            C3VisionSystem? vision = World.GetExistingSystemManaged<C3VisionSystem>();
            // A team's index is built once a turn, at its first seat's start;
            // its later seats read that one, as fresh as a think ends late.
            foreach (C3LuaBot bot in due)
                if (vision?.TeamOf(bot.Slot) is int team and >= 0 &&
                    !(feed?.Latest(team) is { } built && tick - built.Tick < TurnTicks))
                    startingTeams.Add(team);
            if (feed != null && memory != null && service != null && startingTeams.Count > 0)
            {
                using ProfilerMarker.AutoScope build = IndexMarker.Auto();
                long started = Stopwatch.GetTimestamp();
                feed.Schedule(memory, service.BotTerrain, lastCommands, startingTeams);
                IndexTotalSeconds += (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency;
            }

            if (Stepper != null) Dispatch();
        }

        // The starting seats' index is built, or has to be now: those not
        // still thinking get it with their briefs.
        private void Dispatch()
        {
            if (!awaiting) return;
            awaiting = false;
            C3PerceptionIndex? index = null;
            if (feed is { Pending: true })
            {
                long started = Stopwatch.GetTimestamp();
                index = feed.Finish();
                IndexSeconds = feed.SectionSeconds + feed.PackSeconds + feed.TruthSeconds;
                IndexTotalSeconds += (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency;
                Deliver(index);
            }

            foreach (C3LuaBot bot in starting)
            {
                if (bot.Thinking || definitions == null || !bots.Contains(bot)) continue;
                // A seat's last orders go before its next think.
                if (held.Remove(bot, out C3BotOutbox? late))
                    Admit(bot, late, World.GetExistingSystemManaged<C3TeamMemorySystem>());
                C3PerceptionIndex? used = IndexOf(bot.Slot) ?? index;
                bot.Due = turnTick + (ulong)OrderDelayTicks;
                briefs.TryGetValue(bot.Slot, out C3BotBrief? last);
                long briefing = Stopwatch.GetTimestamp();
                C3BotBrief brief = briefs[bot.Slot] = service!.Brief(bot, Turn, used, last, definitions);
                BriefSeconds += (Stopwatch.GetTimestamp() - briefing) / (double)Stopwatch.Frequency;
                if (!bot.Begin(Turn, used, brief)) continue;
                workers!.Enqueue(bot);
            }
        }

        private readonly Dictionary<uint, C3BotDrawing[]> drawings = new();

        // What each seat's last think drew, for the people watching (the F3
        // overlay's bot layer); main thread.
        internal IReadOnlyDictionary<uint, C3BotDrawing[]> Drawings => drawings;

        // A think's drawing replaces the seat's last; it stays in the
        // process, never recorded or sent.
        private void Drawn(C3LuaBot bot, C3BotOutbox outbox) =>
            drawings[bot.Slot] = outbox.Drawings.Where(shape => shape.Shape != 0).ToArray();

        // The build's events, to the seats of its team that they concern.
        private void Deliver(C3PerceptionIndex index)
        {
            foreach (C3LuaBot bot in bots)
            {
                if (index.TeamOfSlot[(int)bot.Slot] is not (var team and >= 0) ||
                    !index.TryGetSection(team, out C3TeamSection section))
                    continue;
                foreach (EventRow row in section.Events.Span)
                {
                    bool own = row.Kind is C3BotEventKind.Made or C3BotEventKind.Finished or C3BotEventKind.Died or
                        C3BotEventKind.Attacked or C3BotEventKind.Notice or C3BotEventKind.Idle or C3BotEventKind.OrderFinished or
                        C3BotEventKind.OrderFailed or C3BotEventKind.MoreOrders or C3BotEventKind.ResearchFinished;
                    // An owner change concerns the seat it went to and the
                    // one it came from.
                    bool mine = row.Slot == bot.Slot || row.Kind == C3BotEventKind.OwnerChanged && row.Other == bot.Slot;
                    if (row.Kind == C3BotEventKind.OwnerChanged ? mine : !own || mine) bot.PendingEvents.Add(row);
                }

                if (bot.PendingEvents.Count > MaximumPendingEvents)
                    bot.PendingEvents.RemoveRange(0, bot.PendingEvents.Count - MaximumPendingEvents);
            }
        }

        // Drains ended thinks and admits what they sent. True while a seat
        // still thinks.
        private bool Collect()
        {
            bool thinking = false;
            C3TeamMemorySystem? memory = null;
            foreach (C3LuaBot bot in bots)
            {
                service?.Replies(bot);
                switch (bot.State)
                {
                    case C3LuaBot.Phase.Ended:
                        C3BotOutbox? outbox = bot.Drain();
                        if (outbox != null && (ulong)Interlocked.Read(ref now) < bot.Due)
                        {
                            held[bot] = outbox;
                            break;
                        }

                        memory ??= World.GetExistingSystemManaged<C3TeamMemorySystem>();
                        Admit(bot, outbox, memory);
                        break;
                    case C3LuaBot.Phase.Queued:
                    case C3LuaBot.Phase.Running:
                        thinking = true;
                        break;
                }
            }

            return thinking;
        }

        private void Admit(C3LuaBot bot, C3BotOutbox? outbox, C3TeamMemorySystem? memory)
        {
            long admitting = Stopwatch.GetTimestamp();
            if (outbox != null && outbox.Orders.Count > 0) service?.Admit(bot, outbox, memory, lastCommands);
            if (outbox != null)
            {
                Drawn(bot, outbox);
                if (service != null) Trace.Thought(bot, outbox, service.Tick);
            }

            AdmitSeconds += (Stopwatch.GetTimestamp() - admitting) / (double)Stopwatch.Frequency;
            bot.Release();
        }

        // The held orders due by this tick, in seat order.
        private void AdmitDue(ulong tick)
        {
            if (held.Count == 0) return;
            C3TeamMemorySystem? memory = World.GetExistingSystemManaged<C3TeamMemorySystem>();
            foreach (C3LuaBot bot in bots)
                if (tick >= bot.Due && held.Remove(bot, out C3BotOutbox? outbox))
                    Admit(bot, outbox, memory);
        }

        // Ends the seat's think in progress on the main thread and admits
        // what it sent, its held orders first: before a save, a reload or an
        // unseat.
        private void Settle(C3LuaBot bot)
        {
            if (held.Remove(bot, out C3BotOutbox? late))
                Admit(bot, late, World.GetExistingSystemManaged<C3TeamMemorySystem>());
            C3BotOutbox? outbox = bot.Finish();
            Admit(bot, outbox, World.GetExistingSystemManaged<C3TeamMemorySystem>());
        }

        // Cancels every think and joins the workers; no think runs after.
        public void StopThinking()
        {
            foreach (C3LuaBot bot in bots) bot.Cancel();
            foreach (C3LuaBot bot in held.Keys) bot.Release();
            held.Clear();
            workers?.Dispose();
            workers = null;
            feed?.Complete();
        }

        protected override void OnDestroy()
        {
            StopThinking();
            foreach (C3LuaBot bot in bots) bot.Dispose();
            bots.Clear();
            feed?.Dispose();
            feed = null;
            service?.Dispose();
            service = null;
            lastCommands.Dispose();
        }
    }
}
