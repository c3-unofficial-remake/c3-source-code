// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace C3Runtime
{
    // A command line `C3 match` cannot run: exit code 2, its message and the
    // command's usage on stderr.
    internal sealed class C3MatchUsageException : Exception
    {
        public C3MatchUsageException(string message) : base(message)
        {
        }
    }

    // A point or span of match time as a command line names it: t<ticks>,
    // mm:ss, h:mm:ss, or a number with s, m or h. Ticks need the file's tick
    // rate, so seconds stay seconds until then.
    internal readonly struct C3MatchInstant
    {
        private readonly long ticks;
        private readonly double seconds;
        private readonly bool inTicks;

        private C3MatchInstant(long ticks, double seconds, bool inTicks)
        {
            this.ticks = ticks;
            this.seconds = seconds;
            this.inTicks = inTicks;
        }

        public long Ticks(int ticksPerSecond) => inTicks ? ticks : (long)Math.Round(seconds * ticksPerSecond);

        public static C3MatchInstant Parse(string text)
        {
            if (text.Length > 1 && text[0] == 't' &&
                long.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out long tick))
                return new C3MatchInstant(tick, 0, true);

            string[] parts = text.Split(':');
            if (parts.Length is 2 or 3)
            {
                var values = new long[parts.Length];
                for (int index = 0; index < parts.Length; index++)
                    if (parts[index].Length == 0 ||
                        !long.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out values[index]) ||
                        index > 0 && (values[index] > 59 || parts[index].Length != 2))
                        throw new C3MatchUsageException($"{text} is not a time: use mm:ss, h:mm:ss, t<ticks> or 90s, 5m, 1h.");
                long total = values.Aggregate(0L, (sum, value) => sum * 60 + value);
                return new C3MatchInstant(0, total, false);
            }

            if (text.Length > 1 && text[^1] is 's' or 'm' or 'h' &&
                double.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                    out double count))
                return new C3MatchInstant(0, count * (text[^1] switch { 's' => 1, 'm' => 60, _ => 3600 }), false);

            throw new C3MatchUsageException($"{text} is not a time: use mm:ss, h:mm:ss, t<ticks> or 90s, 5m, 1h.");
        }
    }

    // What follows a command's file: the filters every view shares, parsed
    // in one place. A view names the options it takes; any other is a
    // wrong command line.
    internal sealed class C3MatchFilters
    {
        internal const string Player = "--player", From = "--from", To = "--to", Kind = "--kind", Limit = "--limit",
            Every = "--every", Series = "--series", Output = "--output";

        public List<string> Players { get; } = new();
        public C3MatchInstant? Start { get; private set; }
        public C3MatchInstant? End { get; private set; }
        public List<string> Kinds { get; } = new();
        public int? Count { get; private set; }
        public C3MatchInstant? Interval { get; private set; }
        public List<string>? SeriesNames { get; private set; }
        public string? Folder { get; private set; }

        public static C3MatchFilters Parse(IReadOnlyList<string> words, IReadOnlyCollection<string> options)
        {
            var filters = new C3MatchFilters();
            for (int index = 0; index < words.Count; index++)
            {
                string word = words[index];
                if (!options.Contains(word))
                    throw new C3MatchUsageException(word.StartsWith("--", StringComparison.Ordinal)
                        ? $"{word} is not an option here."
                        : $"{word} is one word too many.");
                if (++index == words.Count) throw new C3MatchUsageException($"{word} needs a value.");
                string value = words[index];
                switch (word)
                {
                    case Player:
                        filters.Players.Add(value);
                        break;
                    case From:
                        filters.Start = C3MatchInstant.Parse(value);
                        break;
                    case To:
                        filters.End = C3MatchInstant.Parse(value);
                        break;
                    case Kind:
                        filters.Kinds.AddRange(List(value));
                        break;
                    case Limit:
                        filters.Count = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int limit)
                            ? limit
                            : throw new C3MatchUsageException($"{value} is not a line count.");
                        break;
                    case Every:
                        filters.Interval = C3MatchInstant.Parse(value);
                        break;
                    case Series:
                        (filters.SeriesNames ??= new List<string>()).AddRange(List(value));
                        break;
                    case Output:
                        filters.Folder = value;
                        break;
                }
            }
            return filters;
        }

        private static IEnumerable<string> List(string value) =>
            value.Split(',').Select(item => item.Trim()).Where(item => item.Length != 0);
    }
}
