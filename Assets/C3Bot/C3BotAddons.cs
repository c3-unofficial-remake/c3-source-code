// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Runtime;
using C3World;
using Newtonsoft.Json;
using UnityEngine;

namespace C3Bot
{
    // A bot addon: an addon whose manifest has a "bots"
    // section, from any of the addon folders. The
    // section names the bot types the addon plays, its Luau script, which
    // plays one seat a state (C3LuaBot), and the options a seat may set.
    public sealed class C3BotAddon
    {
        public const string ManifestName = C3AddonManifest.FileName;

        private C3BotAddon(C3Addon addon, string id, string name, string script, IReadOnlyList<C3BotType> types,
            IReadOnlyDictionary<string, string> options)
        {
            Options = options;
            Addon = addon;
            Directory = addon.Directory;
            Id = id;
            Name = name;
            Script = script;
            Types = types;
        }

        public C3Addon Addon { get; }
        public string Directory { get; }
        public string Id { get; }
        public string Name { get; }
        // The script's path; "bot.luau" in Directory unless the manifest
        // names another file there.
        public string Script { get; }
        public IReadOnlyList<C3BotType> Types { get; }
        // The options a seat's script reads, with their defaults.
        public IReadOnlyDictionary<string, string> Options { get; }

        // The addon that plays a bot type, or null.
        public static C3BotAddon? Playing(IReadOnlyList<C3BotAddon> packages, string type)
        {
            foreach (C3BotAddon package in packages)
                foreach (C3BotType offered in package.Types)
                    if (offered.Id == type) return package;
            return null;
        }

        // Checks an addon's bots section; a bad one says what is wrong. A
        // built-in addon's types carry no addon name: the game's own bot is
        // named by its type alone.
        public static C3BotAddon Load(C3Addon addon)
        {
            string directory = addon.Directory;
            bool builtIn = addon.Source == C3AddonSource.BuiltIn;
            string path = Path.Combine(directory, ManifestName);
            C3AddonManifest manifest = addon.Manifest;
            C3AddonManifest.BotsSection bots = manifest.Bots
                ?? throw new InvalidDataException($"{path}: the addon has no bots section.");
            string script = Path.GetFullPath(Path.Combine(directory, bots.Script ?? string.Empty));
            if (Path.GetDirectoryName(script) != Path.GetFullPath(directory) || !File.Exists(script))
                throw new InvalidDataException($"{path}: script {bots.Script} is no file of the addon.");
            List<C3BotType> types = new();
            foreach (C3AddonManifest.BotType type in bots.Types ?? Array.Empty<C3AddonManifest.BotType>())
            {
                if (!C3AddonManifest.IsId(type.Id)) throw new InvalidDataException($"{path}: a bot id must be lowercase letters, digits and dashes.");
                if (string.IsNullOrWhiteSpace(type.Name)) throw new InvalidDataException($"{path}: bot {type.Id} has no name.");
                string id = manifest.Id + "/" + type.Id;
                if (types.Exists(other => other.Id == id)) throw new InvalidDataException($"{path}: bot {type.Id} is listed twice.");
                if (type.MissionDifficulty is < 0 or > 4)
                    throw new InvalidDataException($"{path}: bot {type.Id} plays no mission difficulty {type.MissionDifficulty}.");
                if (type.MissionDifficulty is int difficulty && types.Exists(other => other.MissionDifficulty == difficulty))
                    throw new InvalidDataException($"{path}: mission difficulty {difficulty} is listed twice.");
                types.Add(new C3BotType(id, type.Name, string.IsNullOrEmpty(type.NameKey) ? null : type.NameKey,
                    builtIn || string.IsNullOrWhiteSpace(manifest.Name) ? null : manifest.Name, type.Default, type.MissionDifficulty));
            }

            if (types.Count == 0) throw new InvalidDataException($"{path}: bots lists no bot type.");
            if (types.FindAll(type => type.IsDefault).Count > 1) throw new InvalidDataException($"{path}: bots marks more than one type default.");
            return new C3BotAddon(addon, manifest.Id, manifest.Name, script, types,
                bots.Options ?? new Dictionary<string, string>());
        }

        // Where the game's own scripts are: the API every bot runs under
        // (c3.luau, c3rows.g.luau) and a folder for each built-in addon.
        public static string BuiltInDirectory => Path.Combine(C3AddonRegistry.BuiltInDirectory, "bots");

        // The installed addons that play bots (C3AddonRegistry): the
        // built-in ones, then every one c3.json lists; one that cannot load
        // is left out, loudly.
        public static IReadOnlyList<C3BotAddon> Configured(C3AddonRegistry registry)
        {
            List<C3BotAddon> packages = new();
            foreach (C3Addon addon in registry.Addons)
            {
                if (addon.Manifest.Bots == null || addon.Refused != null) continue;
                try { packages.Add(Load(addon)); }
                catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException)
                {
                    Debug.LogError($"C3 bot addon {addon.Directory} is not used: {exception.Message}");
                }
            }

            return packages;
        }

        // The configured addons the player has on: a turned-off one is
        // neither offered nor seated.
        public static IReadOnlyList<C3BotAddon> Configured(C3AddonRegistry registry, in C3SettingsValues settings)
        {
            List<C3BotAddon> packages = new();
            foreach (C3BotAddon package in Configured(registry))
                if (registry.Find(package.Id) is { } addon && registry.Enabled(addon, settings))
                    packages.Add(package);
            return packages;
        }

        // The bot types this machine's servers offer: every configured
        // addon's the player has on, then the built-in Idle
        // (C3BotTypes.Idle). The process reads them once per registry and
        // addon settings (C3Process.OfferedBots).
        public static IReadOnlyList<C3BotType> Offered(C3AddonRegistry registry, in C3SettingsValues settings)
        {
            List<C3BotType> types = new();
            foreach (C3BotAddon package in Configured(registry, settings)) types.AddRange(package.Types);
            types.Add(C3BotTypes.Idle);
            return types;
        }

        // Tests offer their own addon types instead of c3.json's; Idle
        // still comes last.
        internal static IReadOnlyList<C3BotType> Offered(IReadOnlyList<C3BotType> value)
        {
            List<C3BotType> types = new(value);
            if (C3BotTypes.Find(types, C3BotTypes.Idle.Id) == null) types.Add(C3BotTypes.Idle);
            return types;
        }
    }
}
