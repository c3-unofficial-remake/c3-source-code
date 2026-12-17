// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using C3Objects;
using C3Runtime;
using C3Lua;
using C3Assets;
using UnityEngine;

namespace C3UI.Screens.Menu
{
    // One of the original's historical battles or campaign missions: its map
    // and its text in the locale it was read for. Problem says why it cannot
    // start; null when it can. LockedBy names the mission the original makes
    // the player win first. A battle names its sides by its map's players.
    public readonly struct C3MissionFile
    {
        public C3MissionFile(string path, string name, string description, string? problem = null,
            string? lockedBy = null, IReadOnlyDictionary<string, string>? sides = null,
            string id = "", string campaignId = "", bool completed = false, int completedDifficulty = -1)
        {
            Path = path;
            Name = name;
            Description = description;
            Problem = problem;
            LockedBy = lockedBy;
            Sides = sides ?? new Dictionary<string, string>();
            Id = id ?? string.Empty;
            CampaignId = campaignId ?? string.Empty;
            Completed = completed;
            CompletedDifficulty = completedDifficulty;
        }

        public string Path { get; }
        public string Name { get; }
        public string Description { get; }
        public string? Problem { get; }
        public string? LockedBy { get; }
        public string Id { get; }
        public string CampaignId { get; }
        public bool Completed { get; }
        public int CompletedDifficulty { get; }
        // A map player's name (player0) to its side's, as the original's
        // battle room names it, with one player a side; empty for a mission.
        public IReadOnlyDictionary<string, string> Sides { get; }
    }

    public sealed class C3CampaignFile
    {
        public C3CampaignFile(string name, string description, IReadOnlyList<C3MissionFile> missions, string id = "")
        {
            Name = name;
            Description = description;
            Missions = missions;
            Id = id ?? string.Empty;
        }

        public string Id { get; }
        public string Name { get; }
        public string Description { get; }
        public IReadOnlyList<C3MissionFile> Missions { get; }
    }

    // The original's battle and campaign catalogs (data/game/var/battles.cfg,
    // campaigns.cfg), in their own order, named from the locale table each
    // entry names, as the original's menus list them.
    public static class C3MissionFiles
    {
        // The localized title of a campaign mission or historical battle, by
        // its map's path or file name.
        public static string? MissionOrBattleName(string gameRoot, string locale, string mapPathOrName)
        {
            if (string.IsNullOrWhiteSpace(gameRoot) || string.IsNullOrWhiteSpace(mapPathOrName)) return null;
            string stem = Path.GetFileNameWithoutExtension(mapPathOrName.Trim());
            if (stem.Length == 0) return null;
            C3MissionsRow catalog = Catalog(gameRoot);
            var text = new Texts(gameRoot, locale);
            if (catalog.Battles != null)
            {
                foreach (C3MissionRow battle in catalog.Battles)
                {
                    if (string.Equals(Path.GetFileNameWithoutExtension(battle.MapPath), stem, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(battle.Name, stem, StringComparison.OrdinalIgnoreCase))
                    {
                        return Mission(gameRoot, battle, text.For(battle.LocalePath)).Name;
                    }
                }
            }
            if (catalog.Campaigns != null)
            {
                foreach (C3CampaignRow campaign in catalog.Campaigns)
                {
                    if (campaign.Missions == null) continue;
                    foreach (C3MissionRow mission in campaign.Missions)
                    {
                        if (string.Equals(Path.GetFileNameWithoutExtension(mission.MapPath), stem, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(mission.Name, stem, StringComparison.OrdinalIgnoreCase))
                        {
                            return Mission(gameRoot, mission, text.For(campaign.LocalePath), campaign.Name).Name;
                        }
                    }
                }
            }
            return null;
        }

        // Off the main thread. An install without the catalog has no battles.
        public static List<C3MissionFile> Battles(string gameRoot, string locale)
        {
            var battles = new List<C3MissionFile>();
            C3MissionsRow catalog = Catalog(gameRoot);
            if (catalog.Battles == null) return battles;
            var text = new Texts(gameRoot, locale);
            foreach (C3MissionRow battle in catalog.Battles)
            {
                C3MissionFile listed = Mission(gameRoot, battle, text.For(battle.LocalePath));
                battles.Add(new C3MissionFile(listed.Path, listed.Name, listed.Description, listed.Problem,
                    sides: Sides(battle, text)));
            }

            return battles;
        }

        // Each side the catalog names (C3MissionSideRow), by its map player.
        private static Dictionary<string, string> Sides(C3MissionRow battle, Texts text)
        {
            var sides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (battle.LocalePositionsPath.Length == 0) return sides;
            Func<string, string> names = text.For(battle.LocalePositionsPath);
            foreach (C3MissionSideRow side in battle.Sides ?? Array.Empty<C3MissionSideRow>())
            {
                string name = names(side.LocaleName);
                if (name.Length > 0) sides[side.Player] = name;
            }

            return sides;
        }

        // Off the main thread. The campaigns and missions the original's menu
        // lists, as the catalog resolves them (C3CampaignRow); progress: the
        // profile's, against which a lock the catalog names opens once its
        // mission is won.
        public static List<C3CampaignFile> Campaigns(string gameRoot, string locale,
            IReadOnlyDictionary<string, C3MissionProgressRecord>? progress = null)
        {
            var campaigns = new List<C3CampaignFile>();
            C3MissionsRow catalog = Catalog(gameRoot);
            if (catalog.Campaigns == null) return campaigns;
            var text = new Texts(gameRoot, locale);
            C3MissionProgressRecord Record(string missionId) =>
                progress != null && progress.TryGetValue(missionId.Trim(), out C3MissionProgressRecord record) ? record : default;

            // A lock names a mission of any campaign, an earlier one's included.
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (C3CampaignRow campaign in catalog.Campaigns)
            {
                Func<string, string> titles = text.For(campaign.LocalePath);
                foreach (C3MissionRow mission in campaign.Missions)
                    names[mission.Name] = Mission(gameRoot, mission, titles).Name;
            }

            foreach (C3CampaignRow campaign in catalog.Campaigns)
            {
                Func<string, string> campaignText = text.For(campaign.LocalePath);
                var missions = new List<C3MissionFile>();
                foreach (C3MissionRow mission in campaign.Missions)
                {
                    // A mission's text is in its campaign's table.
                    C3MissionFile listed = Mission(gameRoot, mission, campaignText, campaign.Name);
                    C3MissionProgressRecord record = Record(mission.Name);
                    string? lockId = campaign.LockedBy is { } campaignLock && !Record(campaignLock).Completed ? campaignLock
                        : mission.LockedBy is { } missionLock && !Record(missionLock).Completed ? missionLock
                        : null;
                    string? lockedBy = lockId == null || listed.Problem != null ? null
                        : names.TryGetValue(lockId, out string before) ? before : lockId;
                    missions.Add(new C3MissionFile(listed.Path, listed.Name, listed.Description, listed.Problem,
                        lockedBy: lockedBy, sides: listed.Sides, id: mission.Name, campaignId: campaign.Name,
                        completed: record.Completed, completedDifficulty: record.Completed ? record.HighestDifficulty : -1));
                }

                string name = campaignText(campaign.LocaleName);
                campaigns.Add(new C3CampaignFile(name.Length > 0 ? name : campaign.Name,
                    campaignText(campaign.LocaleDescr), missions, campaign.Name));
            }

            return campaigns;
        }

        // What the stage read of the original's battle and campaign catalogs;
        // one that did not map lists nothing and says why.
        private static C3MissionsRow Catalog(string gameRoot)
        {
            C3MissionsRow catalog = C3Assets.C3AssetSet.ForGameRoot(gameRoot).Of("missions").Missions;
            foreach (string? error in new[] { catalog.BattlesError, catalog.CampaignsError })
                if (error != null) Debug.LogWarning($"C3 lists nothing from a mission catalog: it cannot be read: {error}");
            return catalog;
        }

        private static C3MissionFile Mission(string gameRoot, C3MissionRow mission, Func<string, string> text, string campaignId = "")
        {
            string name = text(mission.LocaleName);
            string? problem = mission.MapFile == null ? $"{mission.MapPath} was not found." : null;
            string path = FullMapPath(mission.MapFile ?? Path.Combine(gameRoot, C3FileResolver.Normalise(mission.MapPath)));
            return new C3MissionFile(path, name.Length > 0 ? name : mission.Name, text(mission.LocaleDescr), problem,
                id: mission.Name, campaignId: campaignId);
        }

        internal static string FullMapPath(string path) => Path.GetFullPath(C3FileResolver.Normalise(path));

        // Resolves localized strings from per-mission and campaign text tables
        // for in-mission dialogs, answers and objectives.
        public sealed class TextResolver
        {
            private readonly Texts texts;
            private readonly string defaultTable;

            public TextResolver(string gameRoot, string locale, string defaultTable = "")
            {
                texts = new Texts(gameRoot, locale);
                this.defaultTable = defaultTable ?? string.Empty;
            }

            public bool TryResolve(string langTable, string langKey, out string value)
            {
                value = string.Empty;
                if (string.IsNullOrEmpty(langKey)) return false;
                string key = langKey.StartsWith("@", StringComparison.Ordinal) ? langKey[1..] : langKey;
                string table = string.IsNullOrWhiteSpace(langTable) ? defaultTable : langTable;
                if (!string.IsNullOrWhiteSpace(table))
                {
                    string resolved = texts.ResolveFromTable(table, key);
                    if (resolved.Length > 0)
                    {
                        value = resolved;
                        return true;
                    }
                    if (!string.Equals(table, defaultTable, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(defaultTable))
                    {
                        resolved = texts.ResolveFromTable(defaultTable, key);
                        if (resolved.Length > 0)
                        {
                            value = resolved;
                            return true;
                        }
                    }
                }
                return false;
            }

            public string Resolve(string langTable, string langKey) =>
                TryResolve(langTable, langKey, out string resolved) ? resolved : (langKey ?? string.Empty);
        }

        public static TextResolver CreateTextResolver(string gameRoot, string locale, string defaultTable = "") =>
            new(gameRoot, locale, defaultTable);

        // The text tables the catalog names, by path, in the locale and in
        // English for the keys the locale lacks; a key in neither reads empty.
        private sealed class Texts
        {
            private readonly C3MissionTextRow[] rows;
            private readonly int codePage, englishCodePage;
            private readonly string locale;
            private readonly Dictionary<string, Func<string, string>> tables = new(StringComparer.OrdinalIgnoreCase);

            public Texts(string gameRoot, string locale)
            {
                C3Assets.C3AssetSet assets = C3Assets.C3AssetSet.ForGameRoot(gameRoot);
                rows = assets.Of("missions").Missions.Tables;
                int CodePage(string name) => Array.Find(assets.Of("texts").Texts.Locales,
                    row => string.Equals(row.Locale, name, StringComparison.OrdinalIgnoreCase)).CodePage is > 0 and int found ? found : 1252;
                codePage = CodePage(locale);
                englishCodePage = CodePage(C3VanillaLocales.English);
                this.locale = locale;
            }

            public string ResolveFromTable(string tableName, string key)
            {
                string trimmed = tableName.Trim().Replace('\\', '/');
                if (trimmed.StartsWith("./", StringComparison.Ordinal)) trimmed = trimmed[2..];
                if (trimmed.StartsWith("/", StringComparison.Ordinal)) trimmed = trimmed[1..];
                if (trimmed.EndsWith(".lng", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    trimmed = trimmed[..^4];
                }

                string? matchedPath = FindTablePath(trimmed);
                if (matchedPath == null) return string.Empty;
                return For(matchedPath)(key);
            }

            private string? FindTablePath(string normalized)
            {
                string asMission = "data/locale/%lang%/missions/" + normalized + ".lng";
                string asRoot = "data/locale/%lang%/" + normalized + ".lng";
                string asDirect = normalized + ".lng";
                for (int i = 0; i < rows.Length; i++)
                {
                    if (!rows[i].Compiled) continue;
                    string path = rows[i].Path ?? string.Empty;
                    if (path.Equals(asMission, StringComparison.OrdinalIgnoreCase)) return path;
                }
                for (int i = 0; i < rows.Length; i++)
                {
                    if (!rows[i].Compiled) continue;
                    string path = rows[i].Path ?? string.Empty;
                    if (path.Equals(asRoot, StringComparison.OrdinalIgnoreCase) ||
                        path.Equals(asDirect, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(rows[i].Table, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        return path;
                    }
                }
                return null;
            }

            public Func<string, string> For(string localePath)
            {
                if (tables.TryGetValue(localePath, out Func<string, string> text)) return text;
                Dictionary<string, string> own = Table(localePath, locale);
                Dictionary<string, string> english = Table(localePath, C3VanillaLocales.English);
                string Raw(string key) => own.TryGetValue(key, out string value) ? value
                    : english.TryGetValue(key, out value) ? value
                    : string.Empty;
                // Some descriptions open with their campaign's, as
                // %include(missions;tutcam.description)%: a table beside this
                // one, and the original never nests them.
                text = key => Regex.Replace(Raw(key), @"%include\(([^;]+);([^)]+)\)%", include =>
                {
                    // The table of that name beside this one.
                    C3MissionTextRow own = Array.Find(rows, row => new C3AssetPath(row.Path).Equals(new C3AssetPath(localePath)));
                    string beside = Array.Find(rows, row => string.Equals(row.Group, own.Group, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(row.Table, include.Groups[1].Value, StringComparison.OrdinalIgnoreCase)).Path ?? string.Empty;
                    return new C3AssetPath(beside).Equals(new C3AssetPath(localePath))
                        ? Raw(include.Groups[2].Value)
                        : For(beside)(include.Groups[2].Value);
                }).Trim();
                tables[localePath] = text;
                return text;
            }

            // The text table beside the compiled .lng the catalog names; empty
            // when the locale ships none.
            private Dictionary<string, string> Table(string localePath, string tableLocale)
            {
                C3MissionTextRow table = Array.Find(rows, row => new C3AssetPath(row.Path).Equals(new C3AssetPath(localePath)) &&
                    string.Equals(row.Locale, tableLocale, StringComparison.OrdinalIgnoreCase));
                if (!table.Compiled)
                {
                    Debug.LogWarning($"C3 cannot read the mission text {localePath} ({tableLocale}): it was not found.");
                    return new Dictionary<string, string>();
                }

                try
                {
                    return C3UnitControlLocalization.ReadLocaleTable(table.File, tableLocale == locale ? codePage : englishCodePage);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or
                    UnauthorizedAccessException)
                {
                    Debug.LogWarning($"C3 cannot read the mission text {localePath} ({tableLocale}): {exception.Message}");
                    return new Dictionary<string, string>();
                }
            }
        }

    }

    // The original's battle and campaign catalogs, and the text tables
    // their names come from. A catalog the install lacks is null; one that
    // does not map has its error instead.
    [C3LuaRecord(Columns = true)]
    internal struct C3MissionsRow
    {
        public IReadOnlyList<C3MissionRow> Battles;
        public string BattlesError;
        public IReadOnlyList<C3CampaignRow> Campaigns;
        public string CampaignsError;
        public C3MissionTextRow[] Tables;
    }

    // A text table a catalog names, in one locale: the text file beside the
    // compiled table, where the locale ships one. Group is the folder the
    // tables a text may include sit in.
    [C3LuaRecord(Columns = true)]
    internal struct C3MissionTextRow
    {
        public string Path;
        public string Group;
        public string Table;
        public string Locale;
        public bool Compiled;
        public string File;
    }

    // A campaign the original's menu lists, with the missions it lists.
    // LockedBy names the mission the original makes the player win before
    // the campaign opens.
    [C3LuaRecord(Columns = true)]
    internal struct C3CampaignRow
    {
        public string Name;
        public string? LockedBy;
        public string LocaleName;
        public string LocaleDescr;
        public string LocalePath;
        public IReadOnlyList<C3MissionRow> Missions;
    }

    // A battle's entry, or a campaign mission's; a mission's text is in its
    // campaign's LocalePath. MapFile is the map, where the install has it.
    // LockedBy names the mission the original makes the player win first;
    // Sides are a battle's.
    [C3LuaRecord(Columns = true)]
    internal struct C3MissionRow
    {
        public string Name;
        public string LocaleName;
        public string LocaleDescr;
        public string LocalePath;
        public string MapPath;
        public string MapFile;
        public string LocalePositionsPath;
        public string? LockedBy;
        public C3MissionSideRow[] Sides;
    }

    // A battle's side the room names: its map player and the text key of
    // its name.
    [C3LuaRecord(Columns = true)]
    internal struct C3MissionSideRow
    {
        public string Player;
        public string LocaleName;
    }
}
