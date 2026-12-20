// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace C3Runtime
{
    // A command-line argument that is missing or malformed. Hosts log the
    // message and exit with code 2.
    public sealed class C3CommandLineException : Exception
    {
        public C3CommandLineException(string key, string message)
            : base(message)
        {
            Key = key;
        }

        public string Key { get; }
    }

    // The process's arguments as `-key value`, `-key=value` and bare `-flag`.
    // Keys are case-insensitive and may use one or two leading dashes. A token
    // is a key when a letter follows its dashes, so "-" and "-12,5" are values.
    // C3Config binds every -c3- argument; only Unity's own display arguments
    // are read here directly.
    public sealed class C3CommandLine
    {
        private readonly Dictionary<string, List<string>> values;

        private C3CommandLine(string executable, Dictionary<string, List<string>> values)
        {
            Executable = executable;
            this.values = values;
        }

        // The full path of the executable, the first argument.
        public string Executable { get; }

        // A .luau file first on the command line, as dropping one on the
        // game gives: the launcher adds its own arguments after the
        // player's. Null otherwise.
        public static string? DroppedScript(IReadOnlyList<string> arguments) =>
            arguments.Count >= 2 && !IsKey(arguments[1]) && arguments[1].EndsWith(".luau", StringComparison.OrdinalIgnoreCase)
                ? arguments[1]
                : null;

        public static C3CommandLine Parse(IReadOnlyList<string> arguments)
        {
            Dictionary<string, List<string>> values = new(StringComparer.OrdinalIgnoreCase);
            void Add(string key, string value)
            {
                if (!values.TryGetValue(key, out List<string> items)) values.Add(key, items = new());
                items.Add(value);
            }
            for (int index = 1; index < arguments.Count; index++)
            {
                string argument = arguments[index];
                if (!IsKey(argument))
                {
                    continue;
                }

                int separator = argument.IndexOf('=');
                if (separator > 0)
                {
                    Add(Normalize(argument[..separator]), argument[(separator + 1)..]);
                }
                else if (index + 1 < arguments.Count && !IsKey(arguments[index + 1]))
                {
                    Add(Normalize(argument), arguments[++index]);
                }
                else
                {
                    Add(Normalize(argument), string.Empty);
                }
            }

            return new C3CommandLine(
                arguments.Count > 0 && arguments[0].Length > 0
                    ? System.IO.Path.GetFullPath(arguments[0])
                    : string.Empty,
                values);
        }

        public bool Has(string key) => values.ContainsKey(Normalize(key));

        // Every key given, without its leading dashes.
        public IEnumerable<string> Keys => values.Keys;

        public IReadOnlyList<string> All(string key) =>
            values.TryGetValue(Normalize(key), out List<string> items) ? items.AsReadOnly() : Array.Empty<string>();

        public string Required(string key) =>
            values.TryGetValue(Normalize(key), out List<string> items) && !string.IsNullOrWhiteSpace(items[^1])
                ? items[^1]
                : throw new C3CommandLineException(key, $"{key} is required.");

        public int Int(string key, int fallback, int minimum, int maximum)
        {
            if (!Has(key))
            {
                return fallback;
            }

            string text = Required(key);
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) &&
                value >= minimum && value <= maximum)
            {
                return value;
            }

            throw new C3CommandLineException(key, $"{key} must be between {minimum} and {maximum}.");
        }

        // CommandLineToArgvW quoting; Mono and .NET split arguments the same way.
        public static string Quote(string argument)
        {
            if (argument.Length != 0 && argument.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
            {
                return argument;
            }

            StringBuilder builder = new("\"");
            int backslashes = 0;
            foreach (char character in argument)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }

                builder.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
                builder.Append(character);
                backslashes = 0;
            }

            return builder.Append('\\', backslashes * 2).Append('"').ToString();
        }

        // Quote's inverse, as .NET splits Arguments on Linux and macOS.
        public static List<string> Split(string commandLine)
        {
            var arguments = new List<string>();
            int index = 0;
            while (true)
            {
                while (index < commandLine.Length && char.IsWhiteSpace(commandLine[index])) index++;
                if (index == commandLine.Length) return arguments;

                StringBuilder argument = new();
                bool quoted = false;
                while (index < commandLine.Length && (quoted || !char.IsWhiteSpace(commandLine[index])))
                {
                    char character = commandLine[index++];
                    if (character == '\\')
                    {
                        int backslashes = 1;
                        while (index < commandLine.Length && commandLine[index] == '\\')
                        {
                            backslashes++;
                            index++;
                        }

                        if (index < commandLine.Length && commandLine[index] == '"')
                        {
                            argument.Append('\\', backslashes / 2);
                            if (backslashes % 2 == 1) argument.Append(commandLine[index++]);
                        }
                        else
                        {
                            argument.Append('\\', backslashes);
                        }
                    }
                    else if (character == '"')
                    {
                        if (quoted && index < commandLine.Length && commandLine[index] == '"')
                            argument.Append(commandLine[index++]);
                        else
                            quoted = !quoted;
                    }
                    else
                    {
                        argument.Append(character);
                    }
                }

                arguments.Add(argument.ToString());
            }
        }

        private static bool IsKey(string token)
        {
            int start = token.StartsWith("--", StringComparison.Ordinal) ? 2 : 1;
            return token.Length > start && token[0] == '-' && char.IsLetter(token[start]);
        }

        private static string Normalize(string key) => key.TrimStart('-');
    }

    // Writes a process command line for C3CommandLine to read.
    public sealed class C3CommandLineBuilder
    {
        private readonly List<string> arguments = new();
        private readonly HashSet<int> secrets = new();

        public IReadOnlyList<string> Arguments => arguments;

        public C3CommandLineBuilder Flag(string key)
        {
            arguments.Add(key);
            return this;
        }

        public C3CommandLineBuilder Add(string key, string value)
        {
            arguments.Add(key);
            arguments.Add(value);
            return this;
        }

        public C3CommandLineBuilder Add(string key, int value) =>
            Add(key, value.ToString(CultureInfo.InvariantCulture));

        // A value that must not reach a log, such as a join credential.
        public C3CommandLineBuilder AddSecret(string key, string value)
        {
            Add(key, value);
            secrets.Add(arguments.Count - 1);
            return this;
        }

        public C3CommandLineBuilder Append(IEnumerable<string> tokens)
        {
            arguments.AddRange(tokens);
            return this;
        }

        public override string ToString() => Format(redact: false);

        // The command line with secret values replaced, for logs.
        public string ToRedactedString() => Format(redact: true);

        private string Format(bool redact)
        {
            StringBuilder builder = new();
            for (int index = 0; index < arguments.Count; index++)
            {
                if (builder.Length != 0) builder.Append(' ');
                builder.Append(redact && secrets.Contains(index)
                    ? "<secret>"
                    : C3CommandLine.Quote(arguments[index]));
            }

            return builder.ToString();
        }
    }
}
