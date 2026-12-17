// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using C3Lua;
using C3World;
using Newtonsoft.Json.Linq;
using Unity.Entities;
using Debug = UnityEngine.Debug;

namespace C3Bot
{
    // One AI seat played by a bot addon's script in its own Luau state. The server calls the script's think(turn) on a think
    // worker; nothing else touches the state meanwhile. c3.luau answers every
    // c3 call in place, from the seat's C3BotDirect.
    internal sealed class C3LuaBot : IDisposable
    {
        // VM calls and loop back-edges set the work budget for think, save and load.
        private const long CallSteps = 2_000_000;
        // Host calls and native library work can take time between VM checks.
        private const double CallBackstopSeconds = 5;
        private const long MemoryBytes = 64L << 20;
        private const long CollectionThresholdBytes = MemoryBytes / 2;
        internal const int MaximumStateBytes = 1 << 20;
        // Lines one call into the script may log: a seat's log grows with
        // the match, never with a loop.
        internal const int MaximumCallLogLines = 256;

        // Where a think is: the thread that may touch the state follows it.
        internal enum Phase
        {
            // No think: the main thread owns the seat.
            Idle,
            // Handed to the workers; whoever takes it first runs it.
            Queued,
            Running,
            // Done or failed: the main thread drains it.
            Ended
        }

        private readonly C3LuaState lua;
        private readonly C3BotService service;
        private readonly C3BotSlot access;
        private readonly C3BotDirect direct;
        private readonly GCHandle handle;
        private readonly string label;
        private readonly int enter;
        private readonly int think;
        private readonly int save;
        private readonly int load;
        private readonly ManualResetEventSlim settled = new(true);
        private int phase;
        // The thinks since the last timing line: their time and their longest.
        private const int TimedThinks = 200;
        private bool timing;
        private double thinkSeconds, timedSeconds, longestThink;
        private long thinkSteps, timedSteps, mostSteps;
        private long queuedAt;
        private double longestQueue;
        private int gc0, gc1, gc2;
        private int timed;
        private ulong turn;
        private string? failure;

        private C3LuaBot(C3LuaState lua, C3BotService service, C3BotSlot access, C3BotDirect direct, GCHandle handle,
            Seat seat, IReadOnlyDictionary<string, string> options, C3BotAddon package, int enter, int think, int save,
            int load)
        {
            this.lua = lua;
            this.service = service;
            this.access = access;
            this.direct = direct;
            this.handle = handle;
            Seat = seat;
            Options = options;
            Package = package;
            label = $"C3 bot {package.Id}/{seat.Type} of slot {seat.Slot}";
            this.enter = enter;
            this.think = think;
            this.save = save;
            this.load = load;
        }

        // Loads the seat's script in a state of its own. Throws
        // C3LuaException or IOException for a script that does not load.
        public static C3LuaBot Create(World world, C3BotService service, Seat seat,
            IReadOnlyDictionary<string, string> options, C3BotAddon package, C3BotDefinitions? definitions)
        {
            if (definitions == null || !C3WorldCatalogAccess.TryGet(world.EntityManager, out C3WorldCatalogs? catalogs))
                throw new C3LuaException("The match has no catalogs for a bot yet.");
            C3BotSlot? access = null;
            C3BotDirect direct = new(seat.Slot, catalogs, definitions);
            GCHandle handle = GCHandle.Alloc(direct);
            C3LuaState? lua = null;
            try
            {
                lua = Script(seat, options, package.Directory, package.Id, package.Script, handle, out int enter, out int think,
                    out int save, out int load);
                access = new C3BotSlot(world, new PlayerSlotId(seat.Slot));
                return new C3LuaBot(lua, service, access, direct, handle, seat, options, package, enter, think, save, load);
            }
            catch
            {
                access?.Dispose();
                lua?.Dispose();
                if (handle.IsAllocated) handle.Free();
                throw;
            }
        }

        // A seat's script loaded in a state of its own, its c3 calls answered
        // by the direct API behind the handle. Throws C3LuaException or
        // IOException.
        internal static C3LuaState Script(Seat seat, IReadOnlyDictionary<string, string> options, string directory, string id,
            string path, GCHandle handle, out int enter, out int think, out int save, out int load)
        {
            string script = File.ReadAllText(path);
            C3LuaState lua = new(MemoryBytes);
            try
            {
                IntPtr stack = lua.Stack;
                lua.Load("c3rows", File.ReadAllText(Path.Combine(C3BotAddon.BuiltInDirectory, "c3rows.g.luau")));
                lua.Call(0, 1);
                int rows = C3Luau.Reference(stack, 1);
                C3Luau.SetTop(stack, 0);
                lua.Load("c3", File.ReadAllText(Path.Combine(C3BotAddon.BuiltInDirectory, "c3.luau")));
                PushSeat(stack, seat, options);
                C3Luau.CreateTable(stack, 0, 32);
                foreach (C3BotDirect.Function call in Enum.GetValues(typeof(C3BotDirect.Function)))
                {
                    C3Luau.PushHost(stack, handle, (int)call);
                    C3Luau.SetField(stack, -2, C3Luau.Key(Snake(call.ToString())));
                }

                C3Luau.PushReference(stack, rows);
                C3Luau.Release(stack, rows);
                if (lua.Call(3, 1) != 1 || C3Luau.Type(stack, 1) != C3Luau.Function)
                    throw new C3LuaException("The bot API returns no entry function.");
                enter = C3Luau.Reference(stack, 1);
                // A bot may require the common library: the enum tables are there.
                lua.Sandbox(directory, id, path, ("lib", Path.Combine(C3BotAddon.BuiltInDirectory, "..", "lib")));
                lua.Load(id, script);
                lua.Call(0, 1);
                think = Global(lua, "think");
                save = Global(lua, "save");
                load = Global(lua, "load");
                if (think < 0) throw new C3LuaException($"{path} defines no think function.");
                return lua;
            }
            catch
            {
                lua.Dispose();
                throw;
            }
        }

        // A host function's name in c3.luau: its call's in snake case.
        private static string Snake(string name)
        {
            StringBuilder snake = new();
            for (int index = 0; index < name.Length; index++)
            {
                if (index > 0 && char.IsUpper(name[index])) snake.Append('_');
                snake.Append(char.ToLowerInvariant(name[index]));
            }

            return snake.ToString();
        }

        private static void PushSeat(IntPtr stack, Seat seat, IReadOnlyDictionary<string, string> options)
        {
            C3LuaRecords.Push(stack, seat);
            C3Luau.CreateTable(stack, 0, options.Count);
            foreach (KeyValuePair<string, string> option in options)
            {
                C3Luau.Push(stack, option.Key);
                C3Luau.Push(stack, option.Value);
                C3Luau.Set(stack, -3);
            }

            C3Luau.SetReadOnly(stack, -1, 1);
            C3Luau.SetField(stack, -2, C3Luau.Key("options"));
        }

        public Seat Seat { get; }
        public IReadOnlyDictionary<string, string> Options { get; }
        public C3BotAddon Package { get; }
        public uint Slot => Seat.Slot;
        public C3BotSlot Access => access;
        public C3BotDirect Direct => direct;
        public Phase State => (Phase)Volatile.Read(ref phase);
        public bool Thinking => State != Phase.Idle;
        public int Thinks { get; private set; }
        public int FailedThinks { get; private set; }
        // The orders its thinks have sent.
        public int Orders { get; private set; }
        // What the seat's thinks have taken of the main thread, and of the
        // think workers.
        public double Seconds { get; private set; }
        public double WorkerSeconds { get; private set; }
        // What the seat's state holds now; read between thinks.
        public long StateBytes => lua.MemoryBytes;
        // For the bot debugger, main thread: the last think's turn, what it
        // took on a worker and what the state held after it.
        public ulong ThinkTurn => turn;

        // The tick from which what the think sends is admitted
        // (C3BotSystem.OrderDelayTicks).
        internal ulong Due { get; set; }
        public double LastThinkSeconds { get; private set; }
        public long LastStateBytes { get; private set; }
        public long StartStateBytes { get; private set; }
        public long LargestStateBytes { get; private set; }
        public long LastThinkSteps { get; private set; }
        public double LastQueueSeconds { get; private set; }
        public int LastKnownRows { get; private set; }
        // Each line the seat logs, also to the bot debugger's trace.
        public Action<C3BotLogRow>? Traced { get; set; }
        // Events for the seat's next think: what each index build and each
        // drain brought since its last one.
        public List<EventRow> PendingEvents { get; } = new();

        // The seat's ferries a land command sent to a shore: the shore and
        // the landing point each took.
        public Dictionary<ulong, (int Shore, Unity.Mathematics.float2 Point)> Landings { get; } = new();
        // The index the think in progress reads.
        public C3Perception.C3PerceptionIndex? Pinned { get; private set; }
        // The economy replies' request ids, by the command number they answer.
        public Dictionary<ulong, double> Requests { get; } = new();

        // Raised with the turn and the reason when a call into the script fails.
        public event Action<C3LuaBot, ulong, string>? Failed;

        // The script's global function of a name, or -1.
        private static int Global(C3LuaState lua, string name)
        {
            IntPtr stack = lua.Stack;
            C3Luau.SetTop(stack, 0);
            C3Luau.GetGlobal(stack, C3Luau.Key(name));
            int reference = C3Luau.Type(stack, -1) == C3Luau.Function ? C3Luau.Reference(stack, -1) : -1;
            C3Luau.SetTop(stack, 0);
            return reference;
        }

        // Prepares think(turn) for a worker: false when the seat still
        // thinks. The think reads index and brief, pinned until the drain.
        public bool Begin(ulong turn, C3Perception.C3PerceptionIndex? index, C3BotBrief? brief)
        {
            if (Thinking) return false;
            this.turn = turn;
            Thinks++;
            index?.Pin();
            Pinned = index;
            direct.Index = index;
            LastKnownRows = direct.KnownCount;
            if (brief != null) direct.Brief = brief;
            direct.Events = PendingEvents.ToArray();
            PendingEvents.Clear();
            Start(think, stack => C3Luau.PushNumber(stack, turn));
            timing = true;
            thinkSeconds = 0;
            queuedAt = Stopwatch.GetTimestamp();
            Volatile.Write(ref phase, (int)Phase.Queued);
            settled.Reset();
            return true;
        }

        // The call the next Work starts: the script's function and what it
        // is handed, pushed on the thread that runs it.
        private void Start(int function, Action<IntPtr>? arguments)
        {
            direct.Outbox.Clear();
            direct.Fault = null;
            calling = function;
            this.arguments = arguments;
            failure = null;
            started = false;
        }

        private int calling;
        private Action<IntPtr>? arguments;
        private bool started;

        // Takes a queued think for the calling thread; false when another
        // thread took it.
        public bool TryTake() =>
            Interlocked.CompareExchange(ref phase, (int)Phase.Running, (int)Phase.Queued) == (int)Phase.Queued;

        // Runs the taken think on the calling thread to its end. Never throws.
        public void Work()
        {
            long begun = Stopwatch.GetTimestamp();
            gc0 = GC.CollectionCount(0);
            gc1 = GC.CollectionCount(1);
            gc2 = GC.CollectionCount(2);
            if (timing)
            {
                LastQueueSeconds = (begun - queuedAt) / (double)Stopwatch.Frequency;
                longestQueue = Math.Max(longestQueue, LastQueueSeconds);
            }
            try
            {
                if (!started)
                {
                    started = true;
                    // A think builds its next views while modules can still hold
                    // the previous ones. Collect garbage before it needs that room.
                    if (lua.MemoryBytes > CollectionThresholdBytes) lua.Collect();
                    StartStateBytes = lua.MemoryBytes;
                    IntPtr stack = lua.Stack;
                    C3Luau.SetTop(stack, 0);
                    C3Luau.PushReference(stack, enter);
                    C3Luau.PushReference(stack, calling);
                    arguments?.Invoke(stack);
                    lua.Begin(C3Luau.GetTop(stack) - 1, CallBackstopSeconds, CallSteps);
                }

                C3LuaStatus status = lua.Step(CallBackstopSeconds);
                while (status == C3LuaStatus.Sliced) status = lua.Step(CallBackstopSeconds);
                // c3 answers in place: a yield is the script's own, out of
                // any coroutine of its.
                if (status == C3LuaStatus.Yielded) failure = lua.Drop("the script yielded out of think").Message;
                else if (direct.Fault is { } fault) failure = lua.Drop("the server failed its call: " + fault.Message).Message;
            }
            catch (C3LuaException error)
            {
                failure = error.Message;
            }
            catch (Exception error)
            {
                failure = "the server failed its call: " + error.Message;
                Debug.LogException(error);
                try
                {
                    lua.Drop(failure);
                }
                catch
                {
                    // The state is dropped with the seat.
                }
            }

            if (timing)
            {
                thinkSteps = lua.Steps;
                LastThinkSteps = thinkSteps;
            }
            LargestStateBytes = Math.Max(LargestStateBytes, lua.MemoryBytes);
            gc0 = GC.CollectionCount(0) - gc0;
            gc1 = GC.CollectionCount(1) - gc1;
            gc2 = GC.CollectionCount(2) - gc2;
            double worked = (Stopwatch.GetTimestamp() - begun) / (double)Stopwatch.Frequency;
            WorkerSeconds += worked;
            if (timing) thinkSeconds += worked;
            Volatile.Write(ref phase, (int)Phase.Ended);
            settled.Set();
        }

        // Ends an ended think on the main thread: its failure is logged and
        // the seat is idle again. Returns what the think sent, for the
        // admission path; the pin goes with the drain's caller.
        public C3BotOutbox? Drain()
        {
            if (State != Phase.Ended) return null;
            long begun = Stopwatch.GetTimestamp();
            if (timing) Timed();
            LastStateBytes = lua.MemoryBytes;
            C3BotOutbox outbox = direct.Outbox;
            // What the think logged, then why it failed.
            foreach ((bool error, string text) in outbox.Logs) Log(error, text);
            if (failure != null)
            {
                int dropped = outbox.Orders.Count;
                outbox.Orders.Clear();
                Fail(FormattableString.Invariant($"Orders dropped: {dropped}. {failure}\nwork={LastThinkSeconds * 1000:F1}ms steps={LastThinkSteps} gc={gc0}/{gc1}/{gc2} start={StartStateBytes}B end={LastStateBytes}B known_rows={LastKnownRows}"));
            }
            Orders += outbox.Orders.Count;
            foreach ((string kind, string fields) in outbox.Reports)
            {
                try
                {
                    service.Report(Slot, kind, fields);
                }
                catch (C3BotCallException error)
                {
                    Log(true, error.Message);
                }
            }

            Volatile.Write(ref phase, (int)Phase.Idle);
            Seconds += (Stopwatch.GetTimestamp() - begun) / (double)Stopwatch.Frequency;
            return outbox;
        }

        // A think has ended: every so many, a line of what thinks took on
        // the workers and how often each c3 call ran, so a slow seat shows
        // where.
        private void Log(bool error, string text)
        {
            service.Log(Slot, turn, error, text);
            Traced?.Invoke(new C3BotLogRow(Slot, service.Tick, turn, error, text));
        }

        private void Timed()
        {
            timing = false;
            LastThinkSeconds = thinkSeconds;
            timed++;
            timedSeconds += thinkSeconds;
            longestThink = Math.Max(longestThink, thinkSeconds);
            timedSteps += thinkSteps;
            mostSteps = Math.Max(mostSteps, thinkSteps);
            if (timed < TimedThinks) return;
            StringBuilder line = new(FormattableString.Invariant(
                $"{label}: {timed} thinks, mean {timedSeconds / timed * 1000:F1} ms, longest {longestThink * 1000:F1} ms, mean {timedSteps / timed} steps, most {mostSteps} steps, start={StartStateBytes}B end={lua.MemoryBytes}B largest_end={LargestStateBytes}B known_rows={LastKnownRows} queue_max={longestQueue * 1000:F1}ms"));
            foreach (KeyValuePair<string, long> count in direct.CallCounts())
                line.Append(FormattableString.Invariant($"; {count.Key} {count.Value}"));
            Debug.Log(line.ToString());
            timed = 0;
            timedSeconds = longestThink = longestQueue = 0;
            timedSteps = mostSteps = 0;
        }

        // Lets go of the index the drained think read.
        public void Release()
        {
            Pinned?.Unpin();
            Pinned = null;
            direct.Index = null;
        }

        // Runs the think in progress to its end on the main thread, taking
        // it from the workers or waiting for the one that runs it. Returns
        // what Drain returns.
        public C3BotOutbox? Finish()
        {
            while (true)
            {
                switch (State)
                {
                    case Phase.Idle:
                        return null;
                    case Phase.Ended:
                        return Drain();
                    case Phase.Queued:
                        if (TryTake()) Work();
                        break;
                    case Phase.Running:
                        settled.Wait();
                        break;
                }
            }
        }

        private void Fail(string message)
        {
            FailedThinks++;
            C3Luau.SetTop(lua.Stack, 0);
            Debug.LogWarning($"{label}: {message}");
            Log(true, message);
            Failed?.Invoke(this, turn, message);
        }

        // Runs a call on the main thread to its end; false when it failed.
        private bool RunNow(int function, Action<IntPtr>? arguments)
        {
            Start(function, arguments);
            Volatile.Write(ref phase, (int)Phase.Running);
            Work();
            int failed = FailedThinks;
            Drain();
            Release();
            return FailedThinks == failed;
        }

        // What the script's save() keeps, as JSON; null when it defines
        // none, keeps nothing, or fails. A think in progress ends first.
        public byte[]? Save()
        {
            if (save < 0) return null;
            FinishAndAdmit?.Invoke(this);
            if (!RunNow(save, null)) return null;
            try
            {
                IntPtr stack = lua.Stack;
                if (C3Luau.GetTop(stack) == 0 || C3Luau.Type(stack, 1) == C3Luau.Nil) return null;
                byte[] state = Encoding.UTF8.GetBytes(C3LuaJson.Read(stack, 1).ToString(Newtonsoft.Json.Formatting.None));
                if (state.Length > MaximumStateBytes)
                    throw new C3LuaException($"save() keeps {state.Length} bytes; a seat keeps {MaximumStateBytes} at most.");
                return state;
            }
            catch (C3LuaException error)
            {
                Fail(error.Message);
                return null;
            }
        }

        // Ends a think in progress and admits what it sent: the bot system's.
        public Action<C3LuaBot>? FinishAndAdmit { get; set; }

        // Hands the script's load() what a save() kept.
        public void Load(byte[] state)
        {
            if (load < 0) return;
            JToken kept;
            try
            {
                kept = JToken.Parse(Encoding.UTF8.GetString(state));
            }
            catch (Newtonsoft.Json.JsonException error)
            {
                Debug.LogWarning($"{label}: its saved state is unreadable and is dropped: {error.Message}");
                return;
            }

            FinishAndAdmit?.Invoke(this);
            RunNow(load, stack => C3LuaJson.Push(stack, kept));
        }

        // Stops the seat's script wherever it runs: the call in progress
        // raises at its next check. Any thread.
        public void Cancel() => lua.Cancel(true);

        // The workers are joined, or never took this seat's think.
        public void Dispose()
        {
            Release();
            access.Dispose();
            lua.Dispose();
            if (handle.IsAllocated) handle.Free();
            settled.Dispose();
        }
    }
}
