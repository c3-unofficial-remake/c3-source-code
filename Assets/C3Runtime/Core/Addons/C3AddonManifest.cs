// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;

namespace C3Runtime
{
    // A version as an addon names one: major.minor.patch, the last two zero
    // where left out. A pre-release or build suffix is read and ignored.
    public readonly struct C3Version : IComparable<C3Version>, IEquatable<C3Version>
    {
        public C3Version(int major, int minor = 0, int patch = 0)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
        }

        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }

        public static C3Version Parse(string text) =>
            TryParse(text, out C3Version version) ? version : throw new FormatException($"'{text}' is no version.");

        public static bool TryParse(string? text, out C3Version version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            int suffix = text.IndexOfAny(new[] { '-', '+' });
            string[] parts = (suffix < 0 ? text : text.Substring(0, suffix)).Split('.');
            if (parts.Length > 3) return false;
            int[] numbers = new int[3];
            for (int index = 0; index < parts.Length; index++)
                if (!int.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[index]))
                    return false;
            version = new C3Version(numbers[0], numbers[1], numbers[2]);
            return true;
        }

        // Whether the version meets a range, read as npm reads one: sets
        // separated by ||, any of which may hold; a set is comparators
        // separated by spaces, all of which must hold, or "low - high". A
        // comparator is a version, whole or partial (1, 1.2, 1.x, *),
        // alone or behind =, >, >=, <, <=, ~ (its patches, or its minors
        // where it names none) or ^ (up to the next change of its first
        // part that is not zero). A partial version stands for every
        // version it begins: 1 is >=1.0.0 <2.0.0 and <=1.2 takes 1.2.9.
        public bool Satisfies(string range)
        {
            bool any = false;
            foreach (string set in (range ?? string.Empty).Split(new[] { "||" }, StringSplitOptions.None))
            {
                string text = set.Trim();
                int hyphen = text.IndexOf(" - ", StringComparison.Ordinal);
                bool met = true;
                if (hyphen >= 0)
                    met = Meets(">=", text.Substring(0, hyphen).Trim()) & Meets("<=", text.Substring(hyphen + 3).Trim());
                else
                {
                    // An operator may stand apart from its version.
                    string[] terms = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    for (int index = 0; index < terms.Length; index++)
                    {
                        string term = terms[index];
                        int start = 0;
                        while (start < term.Length && "<>=~^".IndexOf(term[start]) >= 0) start++;
                        if (start == term.Length && start != 0 && index + 1 < terms.Length) term += terms[++index];
                        met &= Meets(term.Substring(0, start), term.Substring(start));
                    }
                }
                any |= met;
            }

            return any;
        }

        // A comparator: its operator and its version, of which the parts
        // left out or written x or * are wildcards.
        private bool Meets(string comparison, string partial)
        {
            if (partial.StartsWith("v", StringComparison.Ordinal)) partial = partial.Substring(1);
            int suffix = partial.IndexOfAny(new[] { '-', '+' });
            string[] parts = (suffix < 0 ? partial : partial.Substring(0, suffix)).Split('.');
            int[] numbers = new int[3];
            int given = 0;
            if (parts.Length > 3) throw new FormatException($"'{comparison}{partial}' is no version range.");
            for (; given < parts.Length; given++)
            {
                if (parts[given] is "" or "x" or "X" or "*") break;
                if (!int.TryParse(parts[given], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[given]))
                    throw new FormatException($"'{comparison}{partial}' is no version range.");
            }
            for (int rest = given; rest < parts.Length; rest++)
                if (parts[rest] is not ("" or "x" or "X" or "*") || parts[rest].Length == 0 && partial.Length != 0)
                    throw new FormatException($"'{comparison}{partial}' is no version range.");
            var low = new C3Version(numbers[0], numbers[1], numbers[2]);
            // The first version past every one the partial version begins.
            C3Version Past() => given == 0 ? default : given == 1 ? new C3Version(low.Major + 1) : new C3Version(low.Major, low.Minor + 1);
            int order = CompareTo(low);
            switch (comparison)
            {
                case "" or "=":
                    return given == 3 ? order == 0 : given == 0 || order >= 0 && CompareTo(Past()) < 0;
                case ">=":
                    return order >= 0;
                case "<":
                    return given != 0 && order < 0;
                case ">":
                    return given == 3 ? order > 0 : given != 0 && CompareTo(Past()) >= 0;
                case "<=":
                    return given == 3 ? order <= 0 : given == 0 || CompareTo(Past()) < 0;
                case "~":
                    return given == 0 || order >= 0 && CompareTo(given == 1 ? new C3Version(low.Major + 1) : new C3Version(low.Major, low.Minor + 1)) < 0;
                case "^":
                    return given == 0 || order >= 0 && CompareTo(
                        low.Major != 0 || given == 1 ? new C3Version(low.Major + 1)
                        : low.Minor != 0 || given == 2 ? new C3Version(0, low.Minor + 1)
                        : new C3Version(0, 0, low.Patch + 1)) < 0;
                default:
                    throw new FormatException($"'{comparison}{partial}' is no version range.");
            }
        }

        public int CompareTo(C3Version other) => Major != other.Major ? Major.CompareTo(other.Major)
            : Minor != other.Minor ? Minor.CompareTo(other.Minor) : Patch.CompareTo(other.Patch);

        public bool Equals(C3Version other) => CompareTo(other) == 0;
        public override bool Equals(object? other) => other is C3Version version && Equals(version);
        public override int GetHashCode() => (Major, Minor, Patch).GetHashCode();
        public override string ToString() => $"{Major}.{Minor}.{Patch}";
    }

    // Where an addon's kind runs and who must hold it.
    public enum C3AddonSide { Client, Common, Server }

    // An addon's manifest, c3addon.json: what the addon
    // is, what it needs and a section for each kind it provides.
    public sealed class C3AddonManifest
    {
        public const string FileName = "c3addon.json";
        // The dependency ids that name the game's version and the addon API's:
        // one version for every API an addon's Lua sees.
        public const string Game = "game", Api = "api";
        public static readonly C3Version ApiVersion = new(1, 1);

        [JsonProperty("id")] public string Id = string.Empty;
        [JsonProperty("name")] public string Name = string.Empty;
        // A legacy addon has no manifest and keeps the default.
        [JsonProperty("version", Required = Required.Always)] public string Version = "0.0.0";
        // A file of the addon, shown beside its name.
        [JsonProperty("icon")] public string? Icon;
        // Where players get the addon, shown to one who lacks a version of it.
        [JsonProperty("source")] public string? Source;
        // Ranges by id, as package.json has them; an optional one only orders.
        [JsonProperty("dependencies")] public Dictionary<string, string> RequiredRanges = new();
        [JsonProperty("optionalDependencies")] public Dictionary<string, string> OptionalRanges = new();
        [JsonProperty("gameplay")] public GameplaySection? Gameplay;
        [JsonProperty("assets")] public AssetsSection? Assets;
        [JsonProperty("texts")] public TextsSection? Texts;
        [JsonProperty("bots")] public BotsSection? Bots;
        [JsonProperty("entry")] public EntrySection? Entry;
        // The Workshop item the addon adapts the game to: it requires the item
        // and goes with it, never listed apart.
        [JsonProperty("adapts")] public string? Adapts;
        // A core package: one of the game's own, always on and loaded before
        // every addon, which no match names.
        [JsonProperty("core")] public bool Core;

        // Both maps as one list, required ones first, each in its map's order.
        [JsonIgnore] public Dependency[] Dependencies = Array.Empty<Dependency>();

        public sealed class Dependency
        {
            public string Id = string.Empty;
            public string Version = "*";
            // An optional dependency only orders: the addon loads without it.
            public bool Optional;
        }

        // Whether the addon's Lua sees an API it must name the version of.
        [JsonIgnore] public bool NeedsApi => Gameplay != null || Bots != null || Entry != null;

        // The gameplay layer, gameplay.luau: common.
        public sealed class GameplaySection { }

        // The entry module of each side, a .luau file of the addon: the
        // server runtime runs the server's when it is made, and it
        // registers the addon's code contributions. The
        // client's is read and not yet run.
        public sealed class EntrySection
        {
            [JsonProperty("server")] public string? Server;
            [JsonProperty("client")] public string? Client;
        }

        // The assets layer, assets.luau: client where it only changes what
        // is shown, common where the simulation reads it.
        public sealed class AssetsSection
        {
            [JsonProperty("side")] public string Side = string.Empty;
        }

        // The texts layer, texts.luau: the interface text, client alone.
        public sealed class TextsSection { }

        // Bots run on the match server and are never sent.
        public sealed class BotsSection
        {
            [JsonProperty("script")] public string Script = "bot.luau";
            [JsonProperty("types")] public BotType[] Types = Array.Empty<BotType>();
            // A seat's script reads them as strings.
            [JsonProperty("options")] public Dictionary<string, string> Options = new();
        }

        public sealed class BotType
        {
            [JsonProperty("id")] public string Id = string.Empty;
            [JsonProperty("name")] public string Name = string.Empty;
            [JsonProperty("nameKey")] public string? NameKey;
            [JsonProperty("default")] public bool Default;
            [JsonProperty("missionDifficulty")] public int? MissionDifficulty;
        }

        // Whether every end of a match must hold the addon.
        [JsonIgnore] public bool Common => Gameplay != null || Assets?.Side == "common" || Adapts != null;

        // Whether its code is a server entry alone, which only registers map
        // generators: the host's, no joiner needs it.
        [JsonIgnore] public bool GeneratorOnly => Entry?.Server != null && !Common;

        // The sides the addon's kinds run on.
        public IEnumerable<C3AddonSide> Sides()
        {
            if (Common) yield return C3AddonSide.Common;
            if (Assets?.Side == "client" || Texts != null) yield return C3AddonSide.Client;
            if (Bots != null || GeneratorOnly) yield return C3AddonSide.Server;
        }

        // Reads and checks a folder's manifest; a bad one says what is wrong.
        public static C3AddonManifest Load(string directory) => Load(directory, out _);

        internal static C3AddonManifest Load(string directory, out C3AddonManifest? parsed)
        {
            parsed = null;
            string path = Path.Combine(directory, FileName);
            if (!File.Exists(path)) throw new InvalidDataException($"{path} does not exist.");
            C3AddonManifest manifest;
            try
            {
                manifest = JsonConvert.DeserializeObject<C3AddonManifest>(File.ReadAllText(path),
                        new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error })
                    ?? throw new InvalidDataException($"{path} is empty.");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException($"{path}: {exception.Message}");
            }

            parsed = manifest;
            if (!IsId(manifest.Id) || manifest.Id is Game or Api)
                throw new InvalidDataException($"{path}: id must be lowercase letters, digits and dashes.");
            if (string.IsNullOrWhiteSpace(manifest.Name)) throw new InvalidDataException($"{path}: name is missing.");
            if (!C3Version.TryParse(manifest.Version, out _) || manifest.Version.Split('-', '+')[0].Split('.').Length != 3)
                throw new InvalidDataException($"{path}: version {manifest.Version} is not major.minor.patch.");
            List<Dependency> dependencies = new();
            foreach ((Dictionary<string, string>? ranges, bool optional) in new[] { (manifest.RequiredRanges, false), (manifest.OptionalRanges, true) })
            foreach ((string id, string range) in ranges ?? new Dictionary<string, string>())
            {
                if (!IsId(id) || id == manifest.Id || dependencies.Exists(other => other.Id == id))
                    throw new InvalidDataException($"{path}: dependency '{id}' is no other addon's id, or is listed twice.");
                dependencies.Add(new Dependency { Id = id, Version = range ?? "*", Optional = optional });
            }

            if (manifest.Adapts != null)
            {
                if (C3LegacyAddons.Item(manifest.Adapts) == null)
                    throw new InvalidDataException($"{path}: adapts {manifest.Adapts}, which names no Workshop item.");
                if (!dependencies.Exists(dependency => dependency.Id == manifest.Adapts))
                    dependencies.Add(new Dependency { Id = manifest.Adapts });
                else if (dependencies.Find(dependency => dependency.Id == manifest.Adapts)!.Optional)
                    throw new InvalidDataException($"{path}: the item it adapts cannot be an optional dependency.");
            }

            manifest.Dependencies = dependencies.ToArray();
            foreach (Dependency dependency in manifest.Dependencies)
            {
                try { default(C3Version).Satisfies(dependency.Version); }
                catch (FormatException exception)
                {
                    throw new InvalidDataException($"{path}: dependency {dependency.Id}: {exception.Message}");
                }
            }

            // A kind and its layer go together, and a layer's side is one its kind may have.
            foreach (string? entry in new[] { manifest.Entry?.Server, manifest.Entry?.Client })
                if (entry != null && (!entry.EndsWith(".luau", StringComparison.Ordinal) || !InFolder(directory, entry)))
                    throw new InvalidDataException($"{path}: entry {entry} is no .luau file of the addon.");
            if (manifest.Gameplay != null != File.Exists(Path.Combine(directory, "gameplay.luau")))
                throw new InvalidDataException($"{path}: the gameplay section and gameplay.luau go together.");
            if (manifest.Assets != null != File.Exists(Path.Combine(directory, "assets.luau")))
                throw new InvalidDataException($"{path}: the assets section and assets.luau go together.");
            if (manifest.Texts != null != File.Exists(Path.Combine(directory, "texts.luau")))
                throw new InvalidDataException($"{path}: the texts section and texts.luau go together.");
            if (manifest.Assets != null && manifest.Assets.Side is not ("client" or "common"))
                throw new InvalidDataException($"{path}: assets.side must be client or common.");
            if (manifest.Icon != null && !InFolder(directory, manifest.Icon))
                throw new InvalidDataException($"{path}: icon {manifest.Icon} is no file of the addon.");
            return manifest;
        }

        // Whether a path names a file inside the addon's folder.
        public static bool InFolder(string directory, string? path) =>
            !string.IsNullOrEmpty(path) && C3FileResolver.Resolve(directory, path) is { } file && File.Exists(file);

        public static bool IsId(string? text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (char character in text)
                if (!(character is >= 'a' and <= 'z' || character is >= '0' and <= '9' || character == '-')) return false;
            return true;
        }
    }
}
