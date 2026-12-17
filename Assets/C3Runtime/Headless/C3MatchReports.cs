// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using C3World;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace C3Runtime
{
    // `C3 match`: views of a match file as NDJSON, read without the game
    // install or a simulation, and never written to. The
    // player runs it alone, before its process root exists, when it was
    // started with the command's words first. Each command is a thin view
    // over one C3MatchSession.
    internal static class C3MatchReports
    {
        internal const string Word = "match";

        internal const string Usage =
            "C3 match <command> <file.c3match> [options]\n" +
            "\n" +
            "Reads a match file without the game install and writes NDJSON to stdout: one\n" +
            "JSON object a line. Started as the player itself, the words come first, then\n" +
            "-batchmode -nographics.\n" +
            "\n" +
            "Commands:\n" +
            "  info       the match, one line: map, rules, duration, players, result\n" +
            "  events     everything with a time, in time order: actions, chat, upgrades,\n" +
            "             results, bots' events and log lines, images\n" +
            "  timeline   each player's values sampled at a fixed interval\n" +
            "  stats      each player's totals at the end, or at --to\n" +
            "  images     writes the file's images into a folder, a line each\n" +
            "\n" +
            "Filters:\n" +
            "  --player <slot|name>   one player's lines; repeat for more\n" +
            "  --from <time>          from this time on\n" +
            "  --to <time>            up to this time\n" +
            "  --limit <n>            at most n lines\n" +
            "Times read mm:ss, h:mm:ss, t<ticks>, or a number with s, m or h.\n" +
            "\n" +
            "C3 match <command> --help shows a command's options.\n" +
            "Exit codes: 0 written, 1 the file does not read, 2 a wrong command line.\n";

        private sealed class Command
        {
            public Command(string name, string usage, params string[] options)
            {
                Name = name;
                Text = usage;
                Options = options;
            }

            public string Name { get; }
            public string Text { get; }
            public IReadOnlyCollection<string> Options { get; }
        }

        private static readonly IReadOnlyList<Command> Commands = new[]
        {
            new Command("info",
                "C3 match info <file>\n" +
                "\n" +
                "One line: file, name, build, map, rules, addons, duration (seconds), ticks per\n" +
                "second, players (slot, name, nation, team, colour, bot, result, out_at, score),\n" +
                "result (finished, winners), cheats, has_replay, has_statistics.\n"),
            new Command("events",
                "C3 match events <file> [--player <slot|name>]... [--from <time>] [--to <time>]\n" +
                "                       [--kind <kind>[,<kind>]...] [--limit <n>]\n" +
                "\n" +
                "Everything with a time, in time order. Each line has tick, time (seconds),\n" +
                "player and kind, then the kind's own keys:\n" +
                "  action    action (its subkind), bot, outcome, reason, fields; an action of\n" +
                "            another protocol or kind lists with fields null\n" +
                "  chat      bot, allies, outcome, reason, text\n" +
                "  upgrade   research, host\n" +
                "  result    result: when a player's match ended\n" +
                "  bot       event, fields: what a bot reported\n" +
                "  bot_log   turn, level, text\n" +
                "  image     id, image, bytes\n" +
                "--kind takes kinds, or action:<subkind> such as action:move,action:construct.\n",
                C3MatchFilters.Player, C3MatchFilters.From, C3MatchFilters.To, C3MatchFilters.Kind, C3MatchFilters.Limit),
            new Command("timeline",
                "C3 match timeline <file> [--player <slot|name>]... [--from <time>] [--to <time>]\n" +
                "                         [--every <time>] [--series <series>[,<series>]...] [--limit <n>]\n" +
                "\n" +
                "Each player's values every --every (one minute unless given), each the latest\n" +
                "the statistics recorded by then. Each line has tick, time and player, then\n" +
                "the series' keys (all unless --series names some):\n" +
                "  score       score\n" +
                "  army        army\n" +
                "  units       population, peasants, buildings\n" +
                "  kills       kills, losses\n" +
                "  resources   stock and gathered, by resource\n" +
                "  upgrades    upgrades researched by then\n",
                C3MatchFilters.Player, C3MatchFilters.From, C3MatchFilters.To, C3MatchFilters.Every, C3MatchFilters.Series,
                C3MatchFilters.Limit),
            new Command("stats",
                "C3 match stats <file> [--player <slot|name>]... [--to <time>] [--limit <n>]\n" +
                "\n" +
                "A line a player: player, name, nation, team, result, out_at, then the latest\n" +
                "sample's tick, time and values (score, army, population, peasants,\n" +
                "buildings, kills, losses, stock, gathered, upgrades). At the end it also\n" +
                "gives resources (each statistic by resource) and units (built, lost and\n" +
                "killed by kind); with --to those are null.\n",
                C3MatchFilters.Player, C3MatchFilters.To, C3MatchFilters.Limit),
            new Command("images",
                "C3 match images <file> --output <folder> [--player <slot|name>]... [--from <time>]\n" +
                "                       [--to <time>] [--limit <n>]\n" +
                "\n" +
                "Writes each screenshot and minimap background into the folder as\n" +
                "<id>-<kind>.png, and a line each: tick, time, player, id, image, bytes, path.\n",
                C3MatchFilters.Output, C3MatchFilters.Player, C3MatchFilters.From, C3MatchFilters.To, C3MatchFilters.Limit)
        };

        internal static bool Requested(string[] commandLine) => commandLine.Length > 1 && commandLine[1] == Word;

        // The launcher's word: the player's first two stdin lines name the
        // pipes it reads the output and the problems from. A player's scripts
        // cannot reach its own stdout or stderr: the engine points both at
        // its log once they run, after writing its memory setup to stdout.
        internal const string Pipes = "--pipes";

        // Runs the command the player was started with and quits with its
        // exit code. The engine's and the launcher's flags follow the words.
        internal static void Start(string[] commandLine)
        {
            var words = new List<string>(Words(commandLine));
            Stream output, error;
            if (words.Remove(Pipes))
            {
                Stream input = Console.OpenStandardInput(1);
                output = new C3ChildProcess.Output(C3ServerControl.ReadChildOutputHandle(input));
                error = new C3ChildProcess.Output(C3ServerControl.ReadChildOutputHandle(input));
            }
            else
            {
                output = Console.OpenStandardOutput();
                error = Console.OpenStandardError();
            }
            var encoding = new UTF8Encoding(false);
            int code;
            using (var stdout = new StreamWriter(output, encoding) { NewLine = "\n" })
            using (var stderr = new StreamWriter(error, encoding) { NewLine = "\n", AutoFlush = true })
                code = Run(words, stdout, stderr);
            Debug.Log($"C3 match: exit {code}.");
            // The output and its problems are closed above and nothing else
            // is open: the engine's quit and teardown would add seconds to
            // every command for no state at all.
            C3Platform.ProcessExit(code);
            Application.Quit(code);
        }

        internal static string[] Words(string[] commandLine) => commandLine.Skip(2)
            .TakeWhile(word => !word.StartsWith("-", StringComparison.Ordinal) || word.StartsWith("--", StringComparison.Ordinal))
            .ToArray();

        // words: what follows `match`. Lines go to output; usage and
        // problems to error.
        internal static int Run(IReadOnlyList<string> words, TextWriter output, TextWriter error)
        {
            if (words.Count == 0) return Wrong(error, "A command and a match file are needed.", Usage);
            if (words[0] is "--help" or "help")
            {
                output.Write(words.Count > 1 && Find(words[1]) is { } named ? named.Text : Usage);
                output.Flush();
                return C3ServerExitCode.Success;
            }
            Command? command = Find(words[0]);
            if (command == null) return Wrong(error, $"{words[0]} is not a command.", Usage);
            if (words.Count > 1 && words[1] == "--help")
            {
                output.Write(command.Text);
                output.Flush();
                return C3ServerExitCode.Success;
            }
            if (words.Count < 2 || words[1].StartsWith("--", StringComparison.Ordinal))
                return Wrong(error, "A match file is needed.", command.Text);
            string path = Path.GetFullPath(words[1]);

            try
            {
                C3MatchFilters.Parse(words.Skip(2).ToList(), command.Options);
                using C3MatchSession session = C3MatchSession.Open(path);
                View(session, command, words.Skip(2).ToList(), output, error);
                return C3ServerExitCode.Success;
            }
            catch (C3MatchUsageException problem)
            {
                return Wrong(error, problem.Message, command.Text);
            }
            catch (Exception exception) when (Unreadable(exception))
            {
                error.WriteLine($"C3 match: {exception.Message}");
                return C3ServerExitCode.Failure;
            }
        }

        private static bool Unreadable(Exception exception) => exception is IOException or InvalidDataException or
            UnauthorizedAccessException or C3WireFormatException or OutOfMemoryException;

        private static Command? Find(string name) => Commands.FirstOrDefault(command => command.Name == name);

        private static int Wrong(TextWriter error, string problem, string usage)
        {
            error.WriteLine($"C3 match: {problem}");
            error.WriteLine();
            error.Write(usage);
            return C3ServerExitCode.InvalidCommandLine;
        }

        private static void View(C3MatchSession session, Command command, IReadOnlyList<string> words, TextWriter output,
            TextWriter error)
        {
            C3MatchFilters filters = C3MatchFilters.Parse(words, command.Options);
            IEnumerable<C3MatchRow> rows;
            string? note = null;
            switch (command.Name)
            {
                case "info":
                    rows = new[] { session.Info() };
                    break;
                case "events":
                    rows = session.Events(filters, out note);
                    break;
                case "timeline":
                    rows = session.Timeline(filters);
                    break;
                case "stats":
                    rows = session.Stats(filters);
                    break;
                default:
                    if (filters.Folder == null) throw new C3MatchUsageException("images needs --output <folder>.");
                    if (string.Equals(Path.GetFullPath(filters.Folder), session.Path, StringComparison.OrdinalIgnoreCase))
                        throw new C3MatchUsageException("The output must not overwrite the match file.");
                    rows = session.Images(filters, Directory.CreateDirectory(filters.Folder).FullName);
                    break;
            }
            if (filters.Count is { } limit) rows = rows.Take(limit);
            foreach (C3MatchRow row in rows) Line(output, row);
            output.Flush();
            if (note != null) error.WriteLine($"C3 match: {note}");
        }

        // A row as one JSON object on its own line.
        private static void Line(TextWriter output, C3MatchRow row)
        {
            using (var json = new JsonTextWriter(output) { Formatting = Formatting.None, CloseOutput = false })
                Write(json, row);
            output.WriteLine();
        }

        private static void Write(JsonWriter json, object? value)
        {
            switch (value)
            {
                case null:
                    json.WriteNull();
                    break;
                case C3MatchRow row:
                    json.WriteStartObject();
                    foreach ((string name, object? field) in row)
                    {
                        json.WritePropertyName(name);
                        Write(json, field);
                    }
                    json.WriteEndObject();
                    break;
                case IReadOnlyList<(string Name, object Value)> fields:
                    json.WriteStartObject();
                    foreach ((string name, object field) in fields)
                    {
                        json.WritePropertyName(name);
                        Write(json, field);
                    }
                    json.WriteEndObject();
                    break;
                case JToken token:
                    token.WriteTo(json);
                    break;
                case string text:
                    json.WriteValue(text);
                    break;
                case IEnumerable list:
                    json.WriteStartArray();
                    foreach (object? item in list) Write(json, item);
                    json.WriteEndArray();
                    break;
                default:
                    json.WriteValue(value);
                    break;
            }
        }
    }
}
