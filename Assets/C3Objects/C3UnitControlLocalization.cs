// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using C3Gameplay;
using C3Assets;
using C3UI.Controls;

namespace C3Objects
{
    internal sealed class C3UnitControlLocalization
    {
        private readonly IReadOnlyDictionary<string, string> units;
        private readonly IReadOnlyDictionary<string, string> misc;
        private readonly IReadOnlyDictionary<string, string> upgrades;
        private readonly IReadOnlyDictionary<string, string> descriptions;
        private readonly IReadOnlyDictionary<string, string> translatedText;

        private C3UnitControlLocalization(
            IReadOnlyDictionary<string, string> unitTable,
            IReadOnlyDictionary<string, string> miscTable,
            IReadOnlyDictionary<string, string> upgradeTable,
            IReadOnlyDictionary<string, string> descriptionTable,
            IReadOnlyDictionary<string, string>? translated = null)
        {
            units = unitTable;
            misc = miscTable;
            upgrades = upgradeTable;
            descriptions = descriptionTable;
            translatedText = translated ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        public static C3UnitControlLocalization Load(string gameRoot, string? localeOverride = null,
            C3Runtime.C3AddonSet? addons = null)
        {
            C3TextsRow texts = C3Assets.C3AssetSet.ForContent(gameRoot, addons ?? C3Runtime.C3AddonSet.Empty).Of("texts").Texts;
            C3LocaleRow locale = Array.Find(texts.Locales, row => string.Equals(row.Locale, localeOverride, StringComparison.OrdinalIgnoreCase));
            if (locale.Locale == null)
                locale = Array.Find(texts.Locales, row => string.Equals(row.Locale, texts.DefaultLocale, StringComparison.OrdinalIgnoreCase));
            if (locale.Locale == null)
            {
                throw new InvalidDataException(
                    $"The locale directory {texts.DefaultLocale} is missing");
            }

            Encoding encoding = C3LegacyCodePage.Get(locale.CodePage);
            var (descriptions, unitTable, miscTable, upgradeTable) = Tables(locale);
            // A key the locale lacks, such as a legacy addon's text shipped only
            // in English, shows the fallback locale's.
            C3LocaleRow fallback = Array.Find(texts.Locales,
                row => string.Equals(row.Locale, C3Runtime.C3SettingsValues.DefaultLocale, StringComparison.OrdinalIgnoreCase));
            if (fallback.Locale != null && !string.Equals(locale.Locale, fallback.Locale, StringComparison.OrdinalIgnoreCase))
            {
                var (fallbackDescriptions, fallbackUnits, fallbackMisc, fallbackUpgrades) = Tables(fallback);
                foreach (var pair in fallbackDescriptions) descriptions.TryAdd(pair.Key, pair.Value);
                foreach (var pair in fallbackUnits) unitTable.TryAdd(pair.Key, pair.Value);
                foreach (var pair in fallbackMisc) miscTable.TryAdd(pair.Key, pair.Value);
                foreach (var pair in fallbackUpgrades) upgradeTable.TryAdd(pair.Key, pair.Value);
            }
            var selectedText = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in descriptions) selectedText[pair.Key] = pair.Value;
            foreach (var pair in unitTable) selectedText[pair.Key] = pair.Value;
            foreach (var pair in miscTable) selectedText[pair.Key] = pair.Value;
            foreach (var pair in upgradeTable) selectedText[pair.Key] = pair.Value;
            Dictionary<string, string> englishText = string.Equals(locale.Locale, C3Runtime.C3VanillaLocales.English, StringComparison.OrdinalIgnoreCase)
                ? selectedText
                : LoadEnglishText(texts, locale, encoding);
            Dictionary<string, string> translated = new(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in englishText)
                if (selectedText.TryGetValue(pair.Key, out string localized)) translated[pair.Value] = localized;
            return new C3UnitControlLocalization(
                unitTable,
                miscTable,
                upgradeTable,
                descriptions,
                translated);
        }

        private static (Dictionary<string, string> Descriptions, Dictionary<string, string> Units, Dictionary<string, string> Misc,
            Dictionary<string, string> Upgrades) Tables(C3LocaleRow locale)
        {
            Encoding encoding = C3LegacyCodePage.Get(locale.CodePage);
            Dictionary<string, string> Table(string role) => ReadRole(locale, role, encoding);
            Dictionary<string, string> descriptions = Table("gui");
            foreach (var pair in Table("style")) descriptions[pair.Key] = pair.Value;
            // The original's tools and new tables. English ships its new table under
            // needloc, which is also the new_en fallback of the new text lookup.
            foreach (var pair in Table("tools")) descriptions.TryAdd(pair.Key, pair.Value);
            foreach (var pair in Table("new")) descriptions.TryAdd(pair.Key, pair.Value);
            foreach (var pair in Table("needloc new")) descriptions.TryAdd(pair.Key, pair.Value);
            if (Array.TrueForAll(locale.Tables, table => table.Role != "units" || table.File == null))
                throw new FileNotFoundException($"The {locale.Locale} locale has no unit text table.");
            Dictionary<string, string> unitTable = Table("units");
            Dictionary<string, string> miscTable = Table("misc");
            // English ships its misc table under needloc as well (locale/en/table.lib), e.g. log.alarm*.
            foreach (var pair in Table("needloc misc")) miscTable.TryAdd(pair.Key, pair.Value);
            Dictionary<string, string> upgradeTable = Table("upgrades");
            foreach (C3TextRow text in locale.Texts)
            {
                Dictionary<string, string> target = text.Table switch
                {
                    "units" => unitTable, "upgrades" => upgradeTable, "misc" => miscTable, "gui" => descriptions,
                    _ => throw new InvalidDataException($"The {locale.Locale} locale has a text for the unknown table '{text.Table}'.")
                };
                target[text.Key] = text.Text;
            }
            return (descriptions, unitTable, miscTable, upgradeTable);
        }

        public string Translate(string source) => translatedText.TryGetValue(source, out string value)
            ? ExpandIncludes(value) : source;

        public string TranslateKey(string key, string fallback)
        {
            string normalized = key.TrimStart('@');
            // A nation's name is the units table's entry under its id.
            return descriptions.TryGetValue(normalized, out string value) || misc.TryGetValue(normalized, out value) ||
                units.TryGetValue(normalized, out value)
                ? ExpandIncludes(value)
                : fallback;
        }

        private static Dictionary<string, string> LoadEnglishText(C3TextsRow texts, C3LocaleRow locale, Encoding encoding)
        {
            C3LocaleRow english = Array.Find(texts.Locales, row => string.Equals(row.Locale, C3Runtime.C3VanillaLocales.English, StringComparison.OrdinalIgnoreCase));
            Dictionary<string, string> result = english.Tables == null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : ReadRole(english, "gui", encoding);
            foreach (string file in texts.English)
                foreach (var pair in ReadOptionalTable(file, encoding)) result[pair.Key] = pair.Value;
            // English ships its new table (Season, Map Size, ...) under needloc.
            foreach (var pair in ReadRole(locale, "needloc new", encoding))
                result.TryAdd(pair.Key, pair.Value);
            return result;
        }

        public string TooltipDescription(string sid, int farmCapacity = 0)
        {
            string suffix = sid.Length > 3 ? sid[3..] : sid;
            string[] keys = { sid + ".ext", "%nat%" + suffix + ".ext", "%com%" + suffix + ".ext", "tooltip." + sid, "hint." + sid, sid };
            foreach (string key in keys)
            {
                if (units.TryGetValue(key, out string unitValue) && unitValue.Length > 0)
                    return FormatDescription(unitValue, farmCapacity);
                if (descriptions.TryGetValue(key, out string value) && value.Length > 0)
                    return FormatDescription(value, farmCapacity);
            }
            return string.Empty;
        }

        private string FormatDescription(string value, int farmCapacity)
        {
            string expanded = ExpandIncludes(value).Replace("%farm%",
                farmCapacity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Regex.Replace(expanded, @"%(def|pos|neg)%", string.Empty, RegexOptions.IgnoreCase).Trim();
        }

        // Stands in for an original style include until the text is split at it.
        private const char StyleMark = '\u0001';

        private string ExpandIncludes(string value) =>
            ExpandIncludes(value, new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Replace(StyleMark.ToString(), string.Empty);

        private string ExpandIncludes(string value, HashSet<string> active)
        {
            return Regex.Replace(value, @"%include\(([^;]+);([^)]+)\)%", match =>
            {
                string table = match.Groups[1].Value;
                string key = match.Groups[2].Value;
                // The original's style includes contain font/color commands, not
                // translated text; the only one, upgradevalue, turns the rest
                // of the line orange.
                if (table.Equals("style", StringComparison.OrdinalIgnoreCase)) return StyleMark.ToString();
                IReadOnlyDictionary<string, string> source = table.ToLowerInvariant() switch
                {
                    "units" => units,
                    "misc" => misc,
                    "upgrades" => upgrades,
                    "gui" => descriptions,
                    _ => throw new InvalidDataException($"Unknown localization table: {table}")
                };
                string reference = table + ";" + key;
                if (!active.Add(reference)) throw new InvalidDataException($"Cyclic localization include: {reference}");
                if (!source.TryGetValue(key, out string included))
                    throw new InvalidDataException($"Missing localization include: {reference}");
                string expanded = ExpandIncludes(included, active);
                active.Remove(reference);
                return expanded;
            }, RegexOptions.IgnoreCase);
        }

        public string ResearchName(C3Research research) => ResearchTitle(research).ToString();

        /// <summary>
        /// The research name split where the original's upgradevalue style starts:
        /// "Train woodworkers " and the orange "(repair all ships)".
        /// </summary>
        public C3TooltipName ResearchTitle(C3Research research) => ResearchTitle(research, null);

        /// <summary>
        /// The research's value as its name writes it, "+5" in "(attack +5)";
        /// empty when its name holds none.
        /// </summary>
        public string ResearchValue(C3Research research)
        {
            string marked = ResearchTitle(research, ValueMark).ToString();
            int at = marked.IndexOf(ValueMark, StringComparison.Ordinal);
            if (at < 0) return string.Empty;
            int start = at, end = at + ValueMark.Length;
            while (start > 0 && !char.IsWhiteSpace(marked[start - 1]) && marked[start - 1] != '(') start--;
            while (end < marked.Length && !char.IsWhiteSpace(marked[end]) && marked[end] != ')') end++;
            return marked[start..end].Replace(ValueMark, Value(research));
        }

        private const string ValueMark = "\u0002";

        private static string Value(C3Research research) => (research.EffectType == C3UpgradeEffectType.BuildTimePercent
            ? research.EffectValue / 100000
            : research.EffectValue).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// The research name with its value written as given ("…" for an
        /// upgrade chain's name), or the research's own.
        /// </summary>
        public C3TooltipName ResearchTitle(C3Research research, string? value)
        {
            // Drills and artillery upgrades share one name per tooltip type;
            // the rest try their own, national and common keys in upgrades,
            // then misc.
            string sid = research.Id.ResearchSid.ToString();
            string suffix = sid.Length > 3 ? sid[3..] : sid;
            string? name = null;
            if (research.TooltipType != 0)
                upgrades.TryGetValue("tooltiptype." + research.TooltipType, out name);
            else if (!upgrades.TryGetValue(sid, out name) &&
                !upgrades.TryGetValue("%nat%" + suffix, out name) &&
                !upgrades.TryGetValue("%com%" + suffix, out name) &&
                !misc.TryGetValue(sid, out name) &&
                !misc.TryGetValue("%nat%" + suffix, out name))
                misc.TryGetValue("%com%" + suffix, out name);
            if (name == null) return new C3TooltipName(sid);
            string text = ExpandIncludes(name, new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                .Replace("%value%", value ?? Value(research));
            int mark = text.IndexOf(StyleMark);
            return mark < 0
                ? new C3TooltipName(text)
                : new C3TooltipName(text[..mark], text[(mark + 1)..].Replace(StyleMark.ToString(), string.Empty));
        }

        public string DisplayName(C3UI.Localization.C3UiText text, string countrySid, string unitSid, string qualifier = "")
        {
            string unitName = UnitName(unitSid) + qualifier;
            if (string.IsNullOrEmpty(countrySid))
            {
                return unitName;
            }

            // The original names no mercenary-only nation but mis (tat, lit).
            string countryName = units.TryGetValue(
                countrySid,
                out string localizedCountry)
                ? localizedCountry
                : text.Country(countrySid);
            return unitName + " - " + countryName;
        }

        public string UnitName(string unitSid) => ExpandIncludes(LookupUnit(unitSid));

        private string LookupUnit(string sid)
        {
            if (units.TryGetValue(sid, out string value))
            {
                return value;
            }

            string unqualified = sid.Length > 3 ? sid[3..] : sid;
            if (units.TryGetValue("%nat%" + unqualified, out value) ||
                units.TryGetValue("%com%" + unqualified, out value) ||
                misc.TryGetValue(sid, out value) ||
                misc.TryGetValue("%nat%" + unqualified, out value) ||
                misc.TryGetValue("%com%" + unqualified, out value))
            {
                return value;
            }

            return sid;
        }

        private static Dictionary<string, string> ReadTable(
            string path,
            Encoding encoding)
        {
            Dictionary<string, string> result = new(
                StringComparer.OrdinalIgnoreCase);
            if (string.Equals(Path.GetExtension(path), ".lng", StringComparison.OrdinalIgnoreCase))
            {
                ReadCompiledTable(path, encoding, result);
                return result;
            }
            string? key = null;
            bool hasValue = false;
            foreach (string rawLine in File.ReadLines(path, encoding))
            {
                string line = rawLine.TrimEnd();
                if (line.TrimStart().StartsWith('@'))
                {
                    key = line.TrimStart()[1..];
                    hasValue = false;
                    continue;
                }

                if (key == null)
                {
                    continue;
                }

                if (line.Length == 0) continue;
                // Replace a repeated definition only when its first value arrives;
                // bare declarations leave earlier values and fallbacks intact.
                if (hasValue)
                    result[key] += "\n" + line;
                else
                    result[key] = line;
                hasValue = true;
            }

            return result;
        }

        // A text table as the original compiles it: a count, then each
        // text a length and its key=text, a separator byte after.
        private static void ReadCompiledTable(string path, Encoding encoding, Dictionary<string, string> result)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 4) throw new InvalidDataException($"The text table {path} is cut short.");
            int count = BitConverter.ToInt32(bytes, 0), at = 4;
            for (int index = 0; index < count; index++)
            {
                if (index > 0) at++;
                if (at + 4 > bytes.Length) throw new InvalidDataException($"The text table {path} is cut short.");
                int length = BitConverter.ToInt32(bytes, at);
                at += 4;
                if (length < 0 || length > bytes.Length - at) throw new InvalidDataException($"The text table {path} is cut short.");
                string entry = encoding.GetString(bytes, at, length);
                at += length;
                int equals = entry.IndexOf('=');
                if (equals <= 0) continue;
                // A text of several lines reads as the plain tables' do.
                string[] lines = entry[(equals + 1)..].Split('\n');
                for (int line = 0; line < lines.Length; line++) lines[line] = lines[line].TrimEnd();
                result[entry[..equals]] = string.Join("\n", lines);
            }
        }

        // The requested texts (all if no keys are given) in the locale tables of the base game
        // (layers empty) or of the layers alone (a legacy addon's), by key
        // and locale.
        internal static Dictionary<string, Dictionary<string, string>> TableTexts(string gameRoot,
            C3Runtime.C3AddonSet layers, IReadOnlyCollection<string>? keys)
        {
            var found = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (keys?.Count == 0) return found;
            var wanted = keys == null ? null : new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
            C3TextsRow texts = C3AssetSet.ForContent(gameRoot, layers).Of("texts").Texts;
            foreach (C3LocaleRow locale in texts.Locales)
                foreach (C3TextTableRow table in locale.Tables)
                {
                    if (table.File == null) continue;
                    bool layered = C3Runtime.C3FileResolver.Inside(layers.Select(addon => addon.Directory), table.File) != null;
                    if (layered != (layers.Count != 0)) continue;
                    foreach (var pair in ReadLayer(table.File, C3LegacyCodePage.Get(locale.CodePage)))
                    {
                        if (wanted != null && !wanted.Contains(pair.Key)) continue;
                        if (!found.TryGetValue(pair.Key, out Dictionary<string, string> byLocale))
                            found[pair.Key] = byLocale = new Dictionary<string, string>(StringComparer.Ordinal);
                        byLocale.TryAdd(locale.Locale, pair.Value);
                    }
                }
            return found;
        }

        // Another original text table, such as missions/missions.txt, in its
        // locale's codepage; empty when the file is missing.
        public static Dictionary<string, string> ReadLocaleTable(string? path, int codePage) =>
            ReadOptionalTable(path, C3LegacyCodePage.Get(codePage));

        // A table of every layer that has it, the topmost first: a key is
        // the topmost layer's that has it.
        private static Dictionary<string, string> ReadRole(C3LocaleRow locale, string role, Encoding encoding)
        {
            Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
            foreach (C3TextTableRow table in locale.Tables)
                if (table.Role == role)
                    foreach (var pair in ReadLayer(table.File, encoding)) result.TryAdd(pair.Key, pair.Value);
            return result;
        }

        // One layer's table, or none where it does not read: a mod's broken
        // table leaves the layers under it.
        private static Dictionary<string, string> ReadLayer(string? path, Encoding encoding)
        {
            try { return ReadOptionalTable(path, encoding); }
            catch (Exception exception) when (exception is InvalidDataException or IOException)
            {
                UnityEngine.Debug.LogWarning($"The text table {path} is left out: {exception.Message}");
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static Dictionary<string, string> ReadOptionalTable(
            string? path,
            Encoding encoding)
        {
            return path != null && File.Exists(path)
                ? ReadTable(path, encoding)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

    }
}
