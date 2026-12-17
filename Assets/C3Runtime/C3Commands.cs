// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace C3Runtime
{
    // Where a command runs: a client's chat, the server console, or both.
    [Flags]
    public enum C3CommandSide : byte
    {
        Client = 1,
        Server = 2,
        Both = Client | Server
    }

    // Who may run a command on the match server; the server console may run
    // every one.
    public enum C3CommandPermission : byte
    {
        Anyone,
        // The host, or a hosted room's controller.
        Controller,
        // Whoever may see every side: a player in a match with the cheats
        // rule, or one who plays no country (a spectator, a controller
        // without one).
        SeesAll
    }

    public enum C3CommandArgumentKind : byte { Word, Count, Rest }

    // One argument of a command: a word, maybe one of a list Tab completes; a
    // whole number from a minimum; or every word left.
    public sealed class C3CommandArgument
    {
        private readonly Func<IEnumerable<string>>? options;

        private C3CommandArgument(C3CommandArgumentKind kind, string name, bool optional, long minimum,
            Func<IEnumerable<string>>? options)
        {
            Kind = kind;
            Name = name;
            Optional = optional;
            Minimum = minimum;
            this.options = options;
        }

        public C3CommandArgumentKind Kind { get; }
        // What usage calls it, as "slot" or "on|off".
        public string Name { get; }
        public bool Optional { get; }
        // A count's smallest value, and its value when it is left out.
        public long Minimum { get; }
        public IEnumerable<string> Options => options?.Invoke() ?? Enumerable.Empty<string>();
        public string Usage => Optional ? "[" + Name + "]" : "<" + Name + ">";

        public static C3CommandArgument Word(string name, Func<IEnumerable<string>>? options = null, bool optional = false) =>
            new(C3CommandArgumentKind.Word, name, optional, 0, options);

        public static C3CommandArgument Count(string name, long minimum, bool optional = false) =>
            new(C3CommandArgumentKind.Count, name, optional, minimum, null);

        public static C3CommandArgument Rest(string name, bool optional = false) =>
            new(C3CommandArgumentKind.Rest, name, optional, 0, null);
    }

    // A command's failure, told to whoever typed it.
    public sealed class C3CommandFailed : Exception
    {
        public C3CommandFailed(string message) : base(message) { }

        // A failure the reader may ask to be said again, as in another
        // language.
        public C3CommandFailed(Func<string> message) : base(message()) => Said = message;

        public Func<string>? Said { get; }
    }

    public sealed class C3Command
    {
        private readonly string? helpKey;
        private readonly string help;

        // run is null for a server command a client set lists and forwards.
        public C3Command(string name, C3CommandSide side, string? helpKey, string help, Action<C3CommandCall>? run,
            params C3CommandArgument[] arguments)
        {
            Name = name;
            Side = side;
            this.helpKey = helpKey;
            this.help = help;
            Run = run;
            Arguments = arguments;
        }

        // One lowercase word.
        public string Name { get; }
        public C3CommandSide Side { get; }
        public Action<C3CommandCall>? Run { get; }
        public IReadOnlyList<C3CommandArgument> Arguments { get; }
        public C3CommandPermission Permission { get; set; }
        // Whether it may run now; a set refuses it as unavailable otherwise.
        // Only a convenience: the server checks what a command asks of it.
        public Func<bool>? Available { get; set; }
        // It takes the rest of its line as typed, unsplit and unquoted
        // (C3CommandCall.Line), as code is: its arguments are never words.
        public bool TakesLine { get; set; }
        // Usage written out where the arguments' own does not say enough.
        public string? UsageText { get; set; }
        public string Usage => UsageText ?? string.Join(" ", Arguments.Select(argument => argument.Usage));

        internal string Help(Func<string, string, string> text) => helpKey == null ? help : text(helpKey, help);

        // Flips a setting, or sets it with "on" or "off".
        public static C3Command Toggle(string name, string helpKey, string help, Func<bool> get, Action<bool> set,
            Func<bool>? available = null) =>
            new(name, C3CommandSide.Client, helpKey, help, call =>
            {
                if (!call.Has(0)) set(!get());
                else if (string.Equals(call.Word(0), "on", StringComparison.OrdinalIgnoreCase)) set(true);
                else if (string.Equals(call.Word(0), "off", StringComparison.OrdinalIgnoreCase)) set(false);
                else throw call.Usage();
            }, C3CommandArgument.Word("on|off", () => new[] { "on", "off" }, optional: true))
            {
                Available = available
            };
    }

    // One command line, its arguments checked against the command's.
    public sealed class C3CommandCall
    {
        private readonly C3CommandSet set;
        private readonly Action<Func<string>> reply;
        private readonly Action<Func<string>> fail;

        internal C3CommandCall(C3CommandSet set, C3Command command, IReadOnlyList<string> arguments, Action<Func<string>> reply,
            Action<Func<string>> fail, string line)
        {
            this.set = set;
            Command = command;
            Arguments = arguments;
            Line = line;
            this.reply = reply;
            this.fail = fail;
        }

        public C3Command Command { get; }
        public IReadOnlyList<string> Arguments { get; }
        // What follows the command's name, as typed.
        public string Line { get; }

        public bool Has(int index) => index < Arguments.Count;
        public string Word(int index) => Has(index) ? Arguments[index] : string.Empty;

        public long Count(int index) => Has(index)
            ? long.Parse(Arguments[index], NumberStyles.None, CultureInfo.InvariantCulture)
            : Command.Arguments[index].Minimum;

        // Every word from index on.
        public IReadOnlyList<string> Rest(int index) => Has(index) ? Arguments.Skip(index).ToArray() : Array.Empty<string>();

        // An answer back to whoever typed it, maybe of several lines; in a
        // chat nobody else sees it. A command may answer after it returns.
        public void Reply(string text) => reply(() => text);

        // An answer the reader may ask to be said again, as in another language.
        public void Reply(Func<string> text) => reply(text);

        // A failure told after the command returned; before, it throws.
        public void Fail(string text) => fail(() => text);

        public C3CommandFailed Usage() => new(() => set.HelpLine(Command));
    }

    public readonly struct C3CommandCompletion
    {
        public C3CommandCompletion(string line, IReadOnlyList<string> candidates, IReadOnlyList<string> lines)
        {
            Line = line;
            Candidates = candidates;
            Lines = lines;
        }

        public string Line { get; }
        // Every match when more than one is left.
        public IReadOnlyList<string> Candidates { get; }
        // The whole line each match completes to, in Candidates order.
        public IReadOnlyList<string> Lines { get; }
    }

    // The commands one surface takes, parsed, checked, completed and run in
    // one way: a chat's "/name arguments" with the
    // prefix, the server console's lines without one.
    public sealed class C3CommandSet
    {
        private readonly List<C3Command> commands;
        private readonly Func<string, string, string> text;
        private readonly Action<string, IReadOnlyList<string>>? forward;

        private C3CommandSet(C3CommandSide side, string prefix, Func<string, string, string> text,
            Action<string, IReadOnlyList<string>>? forward, List<C3Command> commands)
        {
            Side = side;
            Prefix = prefix;
            this.text = text;
            this.forward = forward;
            this.commands = commands;
        }

        public C3CommandSide Side { get; }
        public string Prefix { get; }
        public IReadOnlyList<C3Command> Commands => commands;

        // text localizes a key with its fallback; without it every text is
        // its fallback. forward sends a server command from a client set to
        // the match server by name with its words.
        public static C3CommandSet Create(C3CommandSide side, string prefix, Func<string, string, string>? text = null,
            Action<string, IReadOnlyList<string>>? forward = null)
        {
            C3CommandSet set = new(side, prefix, text ?? ((_, fallback) => fallback), forward, new List<C3Command>());
            set.Register(new C3Command("help", C3CommandSide.Both, "ui.chat.command.help", "Lists the chat commands",
                set.Help, C3CommandArgument.Word("command", () => set.commands.Select(command => command.Name), optional: true)));
            return set;
        }

        public void Register(C3Command command)
        {
            if (string.IsNullOrEmpty(command.Name) || command.Name.Any(character => char.IsWhiteSpace(character) || char.IsUpper(character)) ||
                command.Name.StartsWith("/", StringComparison.Ordinal))
                throw new ArgumentException("A command name is one lowercase word without the slash.", nameof(command));
            bool forwarded = command.Run == null;
            if (forwarded ? Side != C3CommandSide.Client || forward == null || (command.Side & C3CommandSide.Server) == 0
                    : (command.Side & Side) == 0)
                throw new ArgumentException($"{command.Name} does not run in a {Side} set.", nameof(command));
            if (Find(command.Name) != null) throw new ArgumentException($"{command.Name} is already registered.", nameof(command));
            commands.Add(command);
            commands.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
        }

        public C3Command? Find(string name) =>
            commands.Find(command => string.Equals(command.Name, name, StringComparison.OrdinalIgnoreCase));

        public string HelpLine(C3Command command) => string.IsNullOrEmpty(command.Usage)
            ? $"{Prefix}{command.Name}: {command.Help(text)}"
            : $"{Prefix}{command.Name} {command.Usage}: {command.Help(text)}";

        // Runs a command line and returns null, or returns the message a line
        // without the prefix sends. A doubled prefix sends the rest as a
        // message that starts with it; a lone prefix sends nothing.
        public string? Submit(string line, Action<string> reply, Action<string> fail) =>
            SubmitRendered(line, said => reply(said()), said => fail(said()));

        // As Submit, each answer as what says it, asked again for another language.
        public string? SubmitRendered(string line, Action<Func<string>> reply, Action<Func<string>> fail)
        {
            string body = line.Trim();
            if (Prefix.Length > 0)
            {
                if (body == Prefix) return null;
                if (body.StartsWith(Prefix + Prefix, StringComparison.Ordinal)) return body[Prefix.Length..];
                if (body.Length <= Prefix.Length || !body.StartsWith(Prefix, StringComparison.Ordinal) ||
                    char.IsWhiteSpace(body[Prefix.Length]))
                    return body.Length > 0 ? body : null;
                body = body[Prefix.Length..];
            }

            int end = 0;
            while (end < body.Length && !char.IsWhiteSpace(body[end])) end++;
            if (Find(body[..end]) is { TakesLine: true } taking)
            {
                Run(taking.Name, Array.Empty<string>(), reply, fail, _ => true, body[end..].Trim());
                return null;
            }

            List<string> words;
            try
            {
                words = Words(body);
            }
            catch (FormatException error)
            {
                fail(() => error.Message);
                return null;
            }

            if (words.Count > 0) Run(words[0], words.GetRange(1, words.Count - 1), reply, fail, _ => true);
            return null;
        }

        // Runs one command by name, or forwards a server command from a
        // client set. may tells whether the caller holds a permission; a
        // forwarded command's is the server's to check.
        public void Run(string name, IReadOnlyList<string> arguments, Action<string> reply, Action<string> fail,
            Func<C3CommandPermission, bool> may, string line = "") =>
            Run(name, arguments, said => reply(said()), said => fail(said()), may, line);

        private void Run(string name, IReadOnlyList<string> arguments, Action<Func<string>> reply, Action<Func<string>> fail,
            Func<C3CommandPermission, bool> may, string line = "")
        {
            try
            {
                C3Command command = Find(name) ?? throw new C3CommandFailed(() => Unknown(name));
                if (command.Available != null && !command.Available())
                    throw new C3CommandFailed(() => text("ui.chat.command.unavailable", "This command is unavailable in this match."));
                if (command.Run != null && !may(command.Permission))
                    throw new C3CommandFailed(() => command.Permission == C3CommandPermission.SeesAll
                        ? text("ui.chat.command.sees_all", "%command% needs cheats, or a spectator's seat.")
                            .Replace("%command%", Prefix + command.Name)
                        : text("ui.chat.command.host_only", "Only the host may use %command%.")
                            .Replace("%command%", Prefix + command.Name));
                if (!command.TakesLine) Check(command, arguments);
                if (command.Run == null) forward!(command.Name, arguments);
                else command.Run(new C3CommandCall(this, command, arguments, reply, fail, line));
            }
            catch (Exception error) when (error is C3CommandFailed or FormatException or InvalidOperationException
                                              or IOException or InvalidDataException or C3Lua.C3LuaException)
            {
                fail(error is C3CommandFailed { Said: { } said } ? said : () => error.Message);
            }
        }

        private void Check(C3Command command, IReadOnlyList<string> words)
        {
            IReadOnlyList<C3CommandArgument> arguments = command.Arguments;
            int required = 0;
            for (int index = 0; index < arguments.Count; index++)
                if (!arguments[index].Optional) required = index + 1;
            bool rest = arguments.Any(argument => argument.Kind == C3CommandArgumentKind.Rest);
            if (words.Count < required || !rest && words.Count > arguments.Count) throw new C3CommandFailed(() => HelpLine(command));
            for (int index = 0; index < Math.Min(words.Count, arguments.Count); index++)
            {
                C3CommandArgument argument = arguments[index];
                if (argument.Kind == C3CommandArgumentKind.Count &&
                    (!long.TryParse(words[index], NumberStyles.None, CultureInfo.InvariantCulture, out long count) ||
                     count < argument.Minimum))
                    throw new FormatException($"{words[index]} is no count from {argument.Minimum}.");
            }
        }

        // Completes the command name, or the argument being typed from its
        // options.
        public C3CommandCompletion Complete(string line)
        {
            var none = new C3CommandCompletion(line, Array.Empty<string>(), Array.Empty<string>());
            if (!line.StartsWith(Prefix, StringComparison.Ordinal) ||
                Prefix.Length > 0 && line.StartsWith(Prefix + Prefix, StringComparison.Ordinal)) return none;
            string body = line[Prefix.Length..];
            int space = body.IndexOf(' ');
            if (space < 0)
                return Complete(body, commands.Select(command => command.Name), Prefix, " ") ?? none;
            C3Command? found = Find(body[..space]);
            string[] words = body[(space + 1)..].TrimStart().Split(' ');
            int index = words.Length - 1;
            if (found == null || index >= found.Arguments.Count) return none;
            string head = Prefix + found.Name + " " + string.Concat(words.Take(index).Select(word => word + " "));
            return Complete(words[index], found.Arguments[index].Options, head, string.Empty) ?? none;
        }

        private static C3CommandCompletion? Complete(string typed, IEnumerable<string> options, string head, string tail)
        {
            string[] matches = options.Where(option => option.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (matches.Length == 0) return null;
            if (matches.Length == 1)
                return new C3CommandCompletion(head + matches[0] + tail, Array.Empty<string>(), Array.Empty<string>());
            string common = matches[0];
            foreach (string match in matches)
            {
                int length = 0;
                while (length < common.Length && length < match.Length &&
                       char.ToLowerInvariant(common[length]) == char.ToLowerInvariant(match[length])) length++;
                common = common[..length];
            }

            return new C3CommandCompletion(head + (common.Length > typed.Length ? common : typed), matches,
                matches.Select(match => head + match + tail).ToArray());
        }

        private void Help(C3CommandCall call)
        {
            if (call.Has(0))
            {
                string name = call.Word(0);
                if (Prefix.Length > 0 && name.StartsWith(Prefix, StringComparison.Ordinal)) name = name[Prefix.Length..];
                C3Command command = Find(name) ?? throw new C3CommandFailed(() => Unknown(name));
                call.Reply(() => HelpLine(command));
                return;
            }

            C3Command[] listed = commands.ToArray();
            call.Reply(() => string.Join("\n", listed.Select(HelpLine)));
        }

        private string Unknown(string name) =>
            text("ui.chat.command.unknown", "Unknown command %command%, see %help%")
                .Replace("%command%", Prefix + name).Replace("%help%", Prefix + "help");

        // A word Words reads back as it is.
        public static string Quoted(string text) =>
            "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", string.Empty).Replace("\n", "\\n") + "\"";

        // Words apart at spaces; a word in double quotes keeps its spaces,
        // with \" and \\ inside. Any other backslash is itself, as a path's.
        public static List<string> Words(string line)
        {
            List<string> words = new();
            StringBuilder word = new();
            bool quoted = false, any = false;
            for (int index = 0; index < line.Length; index++)
            {
                char character = line[index];
                if (quoted && character == '\\' && index + 1 < line.Length && line[index + 1] is '"' or '\\')
                    word.Append(line[++index]);
                else if (character == '"')
                {
                    quoted = !quoted;
                    any = true;
                }
                else if (!quoted && char.IsWhiteSpace(character))
                {
                    if (any || word.Length != 0) words.Add(word.ToString());
                    word.Clear();
                    any = false;
                }
                else word.Append(character);
            }

            if (quoted) throw new FormatException("A quote is not closed.");
            if (any || word.Length != 0) words.Add(word.ToString());
            return words;
        }
    }
}
