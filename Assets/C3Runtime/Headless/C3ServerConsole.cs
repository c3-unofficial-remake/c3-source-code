// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using C3Bot;
using C3Gameplay;
using C3World;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;

namespace C3Runtime
{
    // Commands shared by live servers and the stepped match harness.
    internal sealed class C3ServerConsole : IDisposable
    {
        // What starts each of the console's lines in the server's log.
        internal const string Mark = ">> ";
        private const string NoMatch = "No match is running.";

        private readonly TextWriter output;
        private readonly C3CommandSet commands = C3CommandSet.Create(C3CommandSide.Server, string.Empty,
            (key, fallback) => key == "ui.chat.command.unavailable" ? NoMatch : fallback);
        private readonly SteppedMatch? stepped;
        private C3CommandCall? evaluating;
        private int typedFrame;
        // The step or run in progress answers once its ticks are played.
        private C3CommandCall? playing;
        private bool untilDecided;

        private C3ServerConsole(TextWriter output, SteppedMatch? stepped = null)
        {
            this.output = output;
            this.stepped = stepped;
        }

        public static C3ServerConsole CreateStepped(World world, Func<C3ReplayRecorder?> recorder, C3FixedRateManager clock,
            TextWriter output, C3AddonRegistry addons, Func<C3Scripting.C3ServerScripts>? scripts = null,
            C3ServerSession? session = null)
        {
            C3ServerCommandContext context = new(world, recorder, addons);
            SteppedMatch stepped = new(world, clock, context);
            C3ServerConsole console = new(output, stepped);
            C3ServerCommands.Register(console.commands, context);
            console.RegisterSteppedCommands(stepped);
            console.RegisterCommon(() => MatchStatus(stepped.Tick, session?.Players.ConnectedPlayers ?? 0,
                    clock.Owed == 0, session?.Players.MatchDecided ?? stepped.Decided()),
                message => RequireMatch(session).Players.SendServerChat(message),
                scripts ?? (() => throw new C3CommandFailed("This console's match has no script runtime.")), () => { });
            stepped.Bots.ThinkFailed += console.OnThinkFailed;
            return console;
        }

        public static C3ServerConsole Live(TextWriter output, Func<C3ServerSession?> match,
            Func<C3ServerSession, C3Scripting.C3ServerScripts> scripts, Action quit,
            Func<string>? status = null, Action<string>? say = null, Action? drain = null)
        {
            C3ServerConsole console = new(output);
            C3ServerSession ActiveMatch() => RequireMatch(match());
            C3ServerCommandContext Commands()
            {
                C3ServerSession server = ActiveMatch();
                return new C3ServerCommandContext(server.World, () => server.Recorder, server.Options.Install?.Addons);
            }

            C3ServerCommands.RegisterFor(console.commands, Commands, () => RunningMatch(match()) != null);
            console.RegisterCommon(status ?? (() => MatchStatus(match())),
                say ?? (message => ActiveMatch().Players.SendServerChat(message)),
                () => scripts(ActiveMatch()), quit);
            if (drain != null)
                console.commands.Register(new C3Command("drain", C3CommandSide.Server, null,
                    "quits once the room drains", call =>
                    {
                        drain();
                        call.Reply(string.Empty);
                    }));
            return console;
        }

        public static C3Scripting.C3ServerScripts MatchScripts(C3ServerSession match, string gameRoot, C3UserData userData) =>
            match.Scripts ?? C3Scripting.C3ServerScripts.Create(match, gameRoot, C3MatchAddons.Of(match), userData.Scripts, userData);

        private static C3ServerSession RequireMatch(C3ServerSession? match) =>
            RunningMatch(match) ?? throw new C3CommandFailed(NoMatch);

        internal static C3ServerSession? RunningMatch(C3ServerSession? match) =>
            match is { State: not WorldSessionState.Disposed } ? match : null;

        internal static ulong Tick(C3ServerSession match)
        {
            using EntityQuery clock = match.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            return clock.GetSingleton<C3SimulationClock>().Tick;
        }

        internal static string Boolean(bool value) => value ? "true" : "false";

        private static string MatchStatus(C3ServerSession? match) => RunningMatch(match) is { } active
            ? MatchStatus(Tick(active), active.Players.ConnectedPlayers, active.Control.IsPaused, active.Players.MatchDecided)
            : "phase=idle players=0";

        private static string MatchStatus(ulong tick, int players, bool paused, bool decided) =>
            FormattableString.Invariant($"tick={tick} players={players} paused={Boolean(paused)} decided={Boolean(decided)}");

        internal sealed class LogWriter : TextWriter
        {
            public override Encoding Encoding => Encoding.UTF8;

            // The player owns stdout when -logFile is "-".
            public override void WriteLine(string? line) =>
                UnityEngine.Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "{0}{1}", Mark, line);
        }

        // A command that waits for the match or the disk holds the next one.
        public bool Busy => stepped != null && (playing != null || evaluating != null || stepped.Context.Pending > 0);

        // Set by new and load: the server arguments of the match to play
        // next. Set by quit, or the end of the input: null arguments.
        public bool Ended { get; private set; }
        public IReadOnlyList<string>? Next { get; private set; }

        private void OnThinkFailed(uint slot, ulong turn, string message) =>
            output.WriteLine($"!think-failed slot={slot} turn={turn} {C3CommandSet.Quoted(message)}");

        // Once a frame, after the match's systems: ends a step or run.
        public void Update()
        {
            if (stepped == null) return;
            // An exec line still unanswered a frame on waits: the match plays
            // until it is answered.
            if (playing == null && evaluating != null && UnityEngine.Time.frameCount > typedFrame) stepped.Clock.Owed = long.MaxValue / 2;
            if (playing == null) return;
            // Played back to back, the match would outrun the file's writer
            // and stop recording.
            stepped.Context.Recorder()?.WaitForRoom();
            if (untilDecided && stepped.Decided()) stepped.Clock.Owed = 0;
            if (stepped.Clock.Owed != 0) return;
            C3CommandCall call = playing;
            playing = null;
            call.Reply(FormattableString.Invariant($"turn={stepped.Bots.Turn} tick={stepped.Tick} decided={Boolean(stepped.Decided())}"));
        }

        // pause is the one command taken while the match plays.
        public bool Interrupts(string line) => string.Equals(line.Trim(), "pause", StringComparison.OrdinalIgnoreCase);

        // Every command answers once, now or when it is done: "ok" with what
        // it answered, one JSON array for an answer of several lines.
        public void Handle(string? line)
        {
            if (line == null) Fail("Console line is too long.");
            else commands.Submit(line, Answer, Fail);
        }

        private void Fail(string reason)
        {
            const int maximumPreview = 128;
            int length = Math.Min(maximumPreview, reason.Length);
            var preview = new StringBuilder(length);
            for (int i = 0; i < length; i++)
            {
                char character = reason[i];
                preview.Append(char.GetUnicodeCategory(character) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate
                    or UnicodeCategory.OtherNotAssigned ? '?' : character);
            }

            if (length < reason.Length) preview.Append("...");
            output.WriteLine("err " + C3CommandSet.Quoted(preview.ToString()));
        }

        private void Answer(string text)
        {
            string[] lines = text.Split('\n');
            output.WriteLine(text.Length == 0 ? "ok"
                : lines.Length == 1 ? "ok " + text
                : "ok " + JsonConvert.SerializeObject(lines));
        }

        // The commands of a console's own match: its clock and its process.
        private void RegisterSteppedCommands(SteppedMatch match)
        {
            const C3CommandSide server = C3CommandSide.Server;
            commands.Register(new C3Command("step", server, null,
                "each seat thinks, then the turn's ticks play; answers with the turn, the tick and whether the match is decided",
                call => Play(match, call, call.Count(0) * C3BotSystem.TurnTicks, false), C3CommandArgument.Count("turns", 1, optional: true)));
            commands.Register(new C3Command("run", server, null,
                "plays that much game time, or without a number to a victor",
                call => Play(match, call, call.Has(0)
                    ? call.Count(0) * 60 * match.Time.TicksPerSecond
                    : long.MaxValue / 2, true), C3CommandArgument.Count("minutes", 1, optional: true)));
            commands.Register(new C3Command("pause", server, null, "ends the step or run in progress, which answers first",
                call =>
                {
                    match.Clock.Owed = 0;
                    Update();
                    call.Reply(string.Empty);
                }));
            commands.Register(new C3Command("load", server, null,
                "ends this match and continues that file from a checkpoint, as -c3-continue does",
                call =>
                {
                    Next = Continued(call);
                    Ended = true;
                }, C3CommandArgument.Word("file"),
                C3CommandArgument.Word("tick|minute", () => new[] { "tick", "minute" }, optional: true),
                C3CommandArgument.Count("n", 0, optional: true))
            {
                UsageText = "<file> [tick <n> | minute <n>]"
            });
            commands.Register(new C3Command("new", server, null, "ends this match and starts one from those match arguments",
                call =>
                {
                    Next = call.Rest(0);
                    Ended = true;
                }, C3CommandArgument.Rest("arguments")));
        }

        private void RegisterCommon(Func<string> status, Action<string> say, Func<C3Scripting.C3ServerScripts> scripts, Action quit)
        {
            const C3CommandSide server = C3CommandSide.Server;
            commands.Register(new C3Command("status", server, null, "reports the server's current state",
                call => call.Reply(status())));
            commands.Register(new C3Command("say", server, null, "sends a server message", call =>
            {
                if (string.IsNullOrWhiteSpace(call.Line)) throw new C3CommandFailed("Give a message to send.");
                say(call.Line);
                call.Reply(string.Empty);
            }) { TakesLine = true, UsageText = "<text>" });
            commands.Register(new C3Command("quit", server, null, "closes the recording and exits", call =>
            {
                Ended = true;
                if (stepped == null) call.Reply(string.Empty);
                quit();
            }));
            commands.Register(new C3Command("exec", server, null,
                "runs a line of Luau, a script file or a module in the match's server runtime and answers what it returns",
                call =>
                {
                    if (evaluating != null) throw new C3CommandFailed("An exec command is already running.");
                    C3Scripting.C3ServerScripts runtime = scripts();
                    evaluating = call;
                    typedFrame = UnityEngine.Time.frameCount;
                    try
                    {
                        runtime.Execute(call.Line, answer => Answered(call, () => call.Reply(answer)),
                            why => Answered(call, () => call.Fail(why)));
                    }
                    catch
                    {
                        evaluating = null;
                        throw;
                    }
                })
            {
                TakesLine = true,
                UsageText = "<code> | <file.luau> | <@alias/module>"
            });
        }

        private void Answered(C3CommandCall call, Action tell)
        {
            if (evaluating != call) return;
            evaluating = null;
            if (stepped != null && playing == null) stepped.Clock.Owed = 0;
            tell();
        }

        private void Play(SteppedMatch match, C3CommandCall call, long ticks, bool decided)
        {
            match.Clock.Owed = ticks;
            untilDecided = decided;
            playing = call;
        }

        private static List<string> Continued(C3CommandCall call)
        {
            if (call.Has(1) != call.Has(2) || call.Has(1) && call.Word(1) is not ("tick" or "minute")) throw call.Usage();
            string file = call.Word(0);
            if (!File.Exists(file)) throw new FileNotFoundException($"{file} is no file.");
            List<string> arguments = new() { "-c3-match", file, "-c3-continue" };
            if (call.Has(1))
            {
                arguments.Add("-c3-continue-" + call.Word(1));
                arguments.Add(call.Count(2).ToString(CultureInfo.InvariantCulture));
            }

            return arguments;
        }

        // The server's own command line without its match, then the next
        // match's arguments.
        internal static List<string> Arguments(IReadOnlyList<string> own, IReadOnlyList<string> next)
        {
            string[] match =
            {
                "-c3-map", "-c3-slot", "-c3-player", "-c3-rules", "-c3-match", "-c3-continue", "-c3-bot-seed"
            };
            List<string> arguments = new();
            bool dropped = false;
            for (int index = 0; index < own.Count; index++)
            {
                string argument = own[index];
                if (index > 0 && argument.StartsWith("-", StringComparison.Ordinal))
                    dropped = Array.Exists(match, key => argument.StartsWith(key, StringComparison.OrdinalIgnoreCase));
                if (index == 0 || !dropped) arguments.Add(argument);
            }

            arguments.AddRange(next);
            return arguments;
        }

        public void Dispose()
        {
            if (evaluating is { } call)
            {
                evaluating = null;
                call.Fail("The match ended before exec finished.");
            }
            if (stepped == null) return;
            stepped.Bots.ThinkFailed -= OnThinkFailed;
            stepped.Dispose();
        }

        private sealed class SteppedMatch : IDisposable
        {
            private readonly World world;
            private readonly EntityQuery clocks;

            public SteppedMatch(World world, C3FixedRateManager clock, C3ServerCommandContext context)
            {
                this.world = world;
                Clock = clock;
                Context = context;
                Bots = world.GetExistingSystemManaged<C3BotSystem>();
                clocks = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
                Clock.Owed = 0;
                Bots.Stepper = clock;
                world.GetExistingSystemManaged<C3MatchTimeSystem>().Stepper = clock;
            }

            public C3FixedRateManager Clock { get; }
            public C3ServerCommandContext Context { get; }
            public C3BotSystem Bots { get; }
            public C3SimulationClock Time => clocks.GetSingleton<C3SimulationClock>();
            public ulong Tick => Time.Tick;

            public bool Decided()
            {
                using EntityQuery states = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3PlayerMatchState>());
                using NativeArray<C3PlayerMatchState> results = states.ToComponentDataArray<C3PlayerMatchState>(Allocator.Temp);
                return results.Any(result => result.Result == C3PlayerResult.Victorious);
            }

            public void Dispose()
            {
                if (!world.IsCreated) return;
                Bots.Stepper = null;
                world.GetExistingSystemManaged<C3MatchTimeSystem>().Stepper = null;
                clocks.Dispose();
            }
        }
    }
}
