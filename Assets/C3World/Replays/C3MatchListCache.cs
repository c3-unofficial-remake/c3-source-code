// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using C3Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace C3World
{
    // What a list shows of each match file in a folder, in one file beside
    // it (Matches.cache next to Matches), so a file whose size and write
    // time are unchanged is listed without being opened. A missing or
    // corrupt cache, or an entry that does not parse, is read again from
    // the files. Writers do not lock it: the last one wins, and an entry it
    // lost is read from its file on the next list.
    internal sealed class C3MatchListCache
    {
        private sealed class Entry
        {
            public string build = string.Empty;
            public long size;
            // UTC ticks.
            public long modified;
            public bool unfinished;
            public string? problem;
            public C3MatchMeta meta = new();
            public Checkpoint[] checkpoints = Array.Empty<Checkpoint>();
        }

        private sealed class Checkpoint
        {
            public bool auto;
            public ulong tick;
            public double gameSeconds;
            // Round-trip UTC, empty when the file had none readable.
            public string savedAt = string.Empty;
            public string rules = string.Empty;
        }

        private readonly string path;
        private readonly JObject entries;
        private bool changed;

        private static string Build => $"{C3Build.Identity}/{(Application.isEditor ? "editor" : "player")}";

        private C3MatchListCache(string path, JObject entries)
        {
            this.path = path;
            this.entries = entries;
        }

        internal static string PathOf(string directory)
        {
            string full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.Combine(Path.GetDirectoryName(full) ?? full, Path.GetFileName(full) + ".cache");
        }

        internal static bool Exists(string directory) => File.Exists(PathOf(directory));

        internal static C3MatchListCache Load(string directory)
        {
            string path = PathOf(directory);
            try
            {
                // Dates stay the text the files hold: parsed, they lose their precision.
                if (File.Exists(path) && JsonConvert.DeserializeObject<JObject>(File.ReadAllText(path),
                        new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }) is { } entries)
                    return new C3MatchListCache(path, entries);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
            }

            // Written even empty: the writers update only a cache that exists.
            return new C3MatchListCache(path, new JObject()) { changed = true };
        }

        // The file's listing as cached, when its size and write time match.
        internal bool TryGet(FileInfo file, out C3MatchListing listing)
        {
            listing = null!;
            if (!entries.TryGetValue(file.Name, out JToken? token)) return false;
            try
            {
                Entry? entry = token.ToObject<Entry>();
                // Another build may read the file otherwise, as a renamed
                // metadata field.
                if (entry == null || entry.build != Build || entry.size != file.Length ||
                    entry.modified != file.LastWriteTimeUtc.Ticks) return false;
                var checkpoints = entry.checkpoints.Select(each => new C3MatchListingCheckpoint(each.auto, each.tick,
                    each.gameSeconds, each.savedAt.Length == 0
                        ? default
                        : DateTime.Parse(each.savedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime(),
                    C3MatchContainer.ReadRules(each.rules))).ToList();
                listing = new C3MatchListing(file.FullName, entry.meta, entry.unfinished, entry.problem, detailsLoaded: false,
                    checkpoints: checkpoints);
                return true;
            }
            catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException or
                InvalidDataException or NullReferenceException)
            {
                return false;
            }
        }

        // `file` is read before the listing, so a change in between leaves
        // a stale size or time and the file is read again.
        internal void Set(FileInfo file, C3MatchListing listing)
        {
            entries[file.Name] = JToken.FromObject(new Entry
            {
                build = Build,
                size = file.Length,
                modified = file.LastWriteTimeUtc.Ticks,
                unfinished = listing.Unfinished,
                problem = listing.Problem,
                meta = listing.Meta,
                checkpoints = listing.Checkpoints.Select(each => new Checkpoint
                {
                    auto = each.Auto, tick = each.Tick, gameSeconds = each.GameSeconds,
                    savedAt = each.SavedAt == default
                        ? string.Empty
                        : each.SavedAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
                    rules = each.Rules.ToText()
                }).ToArray()
            });
            changed = true;
        }

        internal void Remove(string name) => changed |= entries.Remove(name);

        // Drops the entries of files no longer listed.
        internal void Keep(IEnumerable<string> names)
        {
            var kept = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            foreach (string name in entries.Properties().Select(property => property.Name).ToList())
            {
                if (!kept.Contains(name)) Remove(name);
            }
        }

        // Replaced in one step; a cache that cannot be written is rebuilt on
        // the next list.
        internal void Save()
        {
            if (!changed) return;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, entries.ToString(Formatting.None));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                changed = false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
