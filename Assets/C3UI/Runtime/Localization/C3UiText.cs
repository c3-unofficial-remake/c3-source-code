// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using C3Objects;
using C3Runtime;
using C3World;
using UnityEngine.UIElements;

namespace C3UI.Localization
{
    // UI strings keep their English source text and are re-applied when the
    // locale changes. Dynamic values such as counts remain untouched. One per
    // session: the match's content text and its stand-in names are its own;
    // the project and install text come from its process (C3UiTextCatalogs).
    public sealed class C3UiText : IDisposable
    {
        // An element's source; the element's own attach and detach callbacks
        // carry it, so it reaches the text of whichever root it lands under.
        private sealed class Binding
        {
            public string Source = string.Empty;
            public string? Key;
            // Shown as is before the text (a bot type's addon).
            public string Prefix = string.Empty;
            // The text of whoever built the element: it shows through it until
            // a session's root is above it, so never English first, and where
            // none ever is.
            public C3UiText? Owner;
            public C3UiText? Text;
        }

        private readonly C3Process process;
        // Bound elements while they are on a panel under this session's roots.
        private readonly Dictionary<TextElement, Binding> bindings = new();
        private C3UnitControlLocalization? catalog;
        private string? gameRoot;
        private C3AddonSet contentAddons = C3AddonSet.Empty;
        // Whether a match's content is in use: its interface data is then
        // the match's, never the menu's.
        private bool usesContent;
        // The locale of the loaded original catalog; project text follows it,
        // English until Configure loads one.
        private string locale = C3SettingsValues.DefaultLocale;
        // The locale the texts are read in.
        internal string Locale => locale;
        // The project text the bound elements show.
        private C3UiOverlayLocalization? shown;
        private int contentRequest;
        internal Task ContentLoaded { get; private set; } = Task.CompletedTask;

        private C3UiText(C3Process process, C3StreamerNames streamerNames)
        {
            this.process = process;
            StreamerNames = streamerNames;
        }

        // The interface text follows its process's locale until Dispose.
        public static C3UiText Create(C3Process process)
        {
            var text = new C3UiText(process, new C3StreamerNames(process.TextCatalogs));
            process.Settings.Changed += text.FollowLocale;
            return text;
        }


        // Streamer mode's stand-ins for this session's players.
        public C3StreamerNames StreamerNames { get; }

        public void Dispose()
        {
            process.Settings.Changed -= FollowLocale;
            contentRequest++;
        }

        // The text of the element's session: its nearest root's; null outside one.
        public static C3UiText? Of(VisualElement element) => C3UI.Controls.C3ControlsRoot.SessionOf(element)?.Text;

        public void Configure(string root)
        {
            gameRoot = root;
            process.TextCatalogs.RefreshProject();
            if (!string.IsNullOrWhiteSpace(root)) locale = Texts.Available(process.Settings.Current.Locale);
            Reload();
        }

        private void FollowLocale()
        {
            if (shown != null && shown != Texts) Reload();

            string current = Texts.Available(process.Settings.Current.Locale);
            if (locale == current || string.IsNullOrWhiteSpace(gameRoot)) return;
            locale = current;
            Reload();
        }

        // Adds the text of a match's content layers (the 18th-century ships).
        public void UseContent(C3AddonSet addons)
        {
            process.TextCatalogs.RefreshProject();
            contentAddons = addons;
            usesContent = true;
            Reload();
        }

        internal void UseRoomContent(C3AddonSet addons)
        {
            if (addons.Key == contentAddons.Key && addons.SequenceEqual(contentAddons)) return;
            contentAddons = addons;
            Reload();
        }

        private void Reload()
        {
            int request = ++contentRequest;
            if (string.IsNullOrWhiteSpace(gameRoot) || contentAddons.Count == 0 &&
                C3Assets.C3AssetSet.ContentReady(gameRoot, contentAddons))
            {
                ReloadReady();
                ContentLoaded = Task.CompletedTask;
                return;
            }
            Task loading = ContentLoaded = LoadContentAsync(gameRoot, locale, contentAddons, request);
            C3Background.Run("match settings text", () => loading, process.Lifetime);
        }

        private async Task LoadContentAsync(string root, string requestedLocale, C3AddonSet addons, int request)
        {
            C3UnitControlLocalization? ready = null;
            try
            {
                ready = await Task.Run(() => process.TextCatalogs.Load(root, requestedLocale, addons));
            }
            catch (Exception exception)
            {
                if (request != contentRequest) return;
                UnityEngine.Debug.LogWarning($"The {requestedLocale} text did not load, English shows instead: {exception}");
                locale = C3SettingsValues.DefaultLocale;
            }
            if (request != contentRequest) return;
            catalog = ready;
            RefreshBindings();
        }

        // Shows a source (Translate) through the text of the session the
        // element is under, now or once it attaches (before it is drawn);
        // until then through text, the builder's, English without one.
        public static void Apply(TextElement element, string source, C3UiText? text = null) =>
            Bind(element, new Binding { Source = source, Owner = text });

        public static void ApplyKey(TextElement element, string key, string fallback, C3UiText? text = null, string prefix = "") =>
            Bind(element, new Binding { Source = fallback, Key = key, Owner = text, Prefix = prefix });

        private static void Bind(TextElement element, Binding binding)
        {
            Unbind(element);
            element.RegisterCallback<AttachToPanelEvent, Binding>(Attached, binding);
            element.RegisterCallback<DetachFromPanelEvent, Binding>(Detached, binding);
            if (element.panel != null && Of(element) is { } text)
            {
                binding.Text = text;
                text.bindings[element] = binding;
            }
            element.text = Show(binding.Text ?? binding.Owner, binding);
        }

        private static void Unbind(TextElement element)
        {
            if (element.panel != null) Of(element)?.bindings.Remove(element);
            element.UnregisterCallback<AttachToPanelEvent, Binding>(Attached);
            element.UnregisterCallback<DetachFromPanelEvent, Binding>(Detached);
        }

        private static void Attached(AttachToPanelEvent evt, Binding binding)
        {
            if (evt.currentTarget is not TextElement element) return;
            binding.Text = Of(element);
            if (binding.Text != null) binding.Text.bindings[element] = binding;
            element.text = Show(binding.Text ?? binding.Owner, binding);
        }

        private static void Detached(DetachFromPanelEvent evt, Binding binding)
        {
            if (evt.currentTarget is TextElement element) binding.Text?.bindings.Remove(element);
            binding.Text = null;
        }

        private static string Show(C3UiText? text, Binding binding) => binding.Prefix + (binding.Key is { } key
            ? KeyOf(text, key, binding.Source)
            : TranslateOf(text, binding.Source));

        // Key and Translate through the text of the element's session; outside
        // one the text is English, without the original's catalog.
        public static string KeyOf(VisualElement element, string key, string fallback) => KeyOf(Of(element), key, fallback);

        public static string TranslateOf(VisualElement element, string source) => TranslateOf(Of(element), source);

        // A player colour's name for its flag's tooltip; empty where content names none.
        public static string PlayerColorOf(C3UiText? text, C3Process process, int index) =>
            PlayerColorOf(text, (text?.Interface ?? process.Interface).PlayerColorNames, index);

        public static string PlayerColorOf(C3UiText? text, IReadOnlyList<string> names, int index)
        {
            string key = index >= 0 && index < names.Count ? names[index] : string.Empty;
            return key.Length == 0 ? string.Empty : KeyOf(text, key, key);
        }

        private static string KeyOf(C3UiText? text, string key, string fallback) =>
            text?.Key(key, fallback) ?? C3UiOverlayLocalization.Get(C3SettingsValues.DefaultLocale, Unpinned(key), fallback);

        private static string TranslateOf(C3UiText? text, string source) => text?.Translate(source) ??
            (source.StartsWith('@') ? C3UiOverlayLocalization.Get(C3SettingsValues.DefaultLocale, Unpinned(source[1..]), source) : source);

        private static string Unpinned(string key) =>
            key.StartsWith(C3GameRoot.TextPrefix, StringComparison.Ordinal) ? key[C3GameRoot.TextPrefix.Length..] : key;

        // Sources starting with '@' are keys, the original's first, then this project's
        // ui.* tables; anything else is matched by English text.
        public string Translate(string source) => source.StartsWith('@')
            ? Key(source[1..], source)
            : catalog?.Translate(source) ?? source;

        // As Translate, with a room's labels (C3RoomOptions.Labels) other
        // than those shown now: a line about a room as it was.
        public string Translate(string source, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> labels) =>
            source.StartsWith('@')
                ? KeyWith(source[1..], source, Texts, catalog, labels)
                : catalog?.Translate(source) ?? source;

        // The original's first, except that a non-English locale's own project
        // entry for an original key wins: it fills a key that locale's original
        // files lack (the original then shows the English needloc text) or
        // fixes one.
        // A file refusal (C3ReplayFeed.VersionText, SingleVersionText) in
        // the UI's locale; any other message as it is.
        public string Refusal(string message)
        {
            System.Text.RegularExpressions.Match match = RefusalPattern.Match(message);
            if (match.Success)
                return string.Format(CultureInfo.InvariantCulture, Key("ui.file.version", C3ReplayFeed.VersionText),
                    match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value);
            match = SingleRefusalPattern.Match(message);
            return match.Success
                ? string.Format(CultureInfo.InvariantCulture, Key("ui.file.version_single", C3ReplayFeed.SingleVersionText),
                    match.Groups[1].Value, match.Groups[2].Value)
                : message;
        }

        private static readonly System.Text.RegularExpressions.Regex RefusalPattern = RefusalOf(C3ReplayFeed.VersionText);
        private static readonly System.Text.RegularExpressions.Regex SingleRefusalPattern = RefusalOf(C3ReplayFeed.SingleVersionText);

        private static System.Text.RegularExpressions.Regex RefusalOf(string text) => new("^" +
            System.Text.RegularExpressions.Regex.Escape(text)
                .Replace(@"\{0}", @"(-?\d+)").Replace(@"\{1}", @"(\d+)").Replace(@"\{2}", @"(\d+)") + "$");

        // A key behind C3GameRoot.TextPrefix reads the original's own text,
        // whatever a mod the match loads sets for it.
        public string Key(string key, string fallback)
        {
            C3UnitControlLocalization? original = catalog;
            if (key.StartsWith(C3GameRoot.TextPrefix, StringComparison.Ordinal))
            {
                key = key[C3GameRoot.TextPrefix.Length..];
                if (contentAddons.Count != 0 && !string.IsNullOrWhiteSpace(gameRoot))
                    original = process.TextCatalogs.Load(gameRoot!, locale, C3AddonSet.Empty);
            }
            return KeyWith(key, fallback, Texts, original);
        }

        internal string ReadyKey(string key, string fallback, C3UiOverlayLocalization? texts)
        {
            C3UnitControlLocalization? original = catalog;
            if (key.StartsWith(C3GameRoot.TextPrefix, StringComparison.Ordinal))
            {
                key = key[C3GameRoot.TextPrefix.Length..];
                if (contentAddons.Count != 0)
                    original = gameRoot == null ? null : process.TextCatalogs.ReadyBase(gameRoot, locale);
            }
            return KeyWith(key, fallback, texts, original);
        }

        internal string TranslateReady(string source, C3UiOverlayLocalization? texts) => source.StartsWith('@')
            ? ReadyKey(source[1..], source, texts)
            : catalog?.Translate(source) ?? source;

        private string KeyWith(string key, string fallback, C3UiOverlayLocalization? texts, C3UnitControlLocalization? original) =>
            KeyWith(key, fallback, texts, original, roomLabels);

        private string KeyWith(string key, string fallback, C3UiOverlayLocalization? texts, C3UnitControlLocalization? original,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> room)
        {
            return locale != C3SettingsValues.DefaultLocale && texts != null && texts.Own(locale).TryGetValue(key, out string own)
                ? own
                : texts?.Own(C3SettingsValues.DefaultLocale).ContainsKey(key) != true && room.TryGetValue(key, out var labels)
                    ? labels.TryGetValue(locale, out string label) ? label
                    : labels.TryGetValue(C3SettingsValues.DefaultLocale, out label) ? label : fallback
                : original?.TranslateKey(key, texts?.Text(locale, key, fallback) ?? fallback)
                    ?? texts?.Text(locale, key, fallback) ?? fallback;
        }

        // The labels the room shown sends (C3RoomOptions.Labels): the text
        // of its choices' keys this player's own texts lack.
        private IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> roomLabels =
            new Dictionary<string, IReadOnlyDictionary<string, string>>();

        public void UseRoomLabels(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? labels) =>
            roomLabels = labels ?? new Dictionary<string, IReadOnlyDictionary<string, string>>();

        // The process's project text, the enabled addons' included.
        internal C3UiOverlayLocalization Texts => process.TextCatalogs.Project;

        // Whether the key names a bot player name of the project text.
        private bool KnownBotName(string key) =>
            key.StartsWith(C3Bot.C3BotPlayerNames.Prefix, StringComparison.Ordinal) && Texts.Own(C3SettingsValues.DefaultLocale).ContainsKey(key);

        // A bot type as its server named it, localized when this client has
        // its key.
        public string BotName(C3BotType bot) => bot.Key is { } key ? Key(key, bot.Name) : bot.Name;

        // A bot country's player name (C3BotPlayerNames), else its bot type's: a
        // key this build lacks never shows raw.
        public string BotPlayerName(string? nameKey, C3BotType bot) =>
            nameKey != null && KnownBotName(nameKey) ? Key(nameKey, nameKey) : BotName(bot);

        // The name with the bot type after it: the tooltip of a named bot's
        // row in the Players window and the statistics, where a long name
        // would cut the type off.
        private string WithBotType(string name, string type) =>
            Key("ui.bot.player_type", "%name% (%type%)").Replace("%name%", name).Replace("%type%", type);

        // A match file's player as the live lists named it.
        internal string FilePlayerName(C3MatchFilePlayer player, C3SettingsValues settings)
        {
            if (player.nameKey.Length == 0 || !KnownBotName(player.nameKey))
                return StreamerNames.Display(player.name, settings);
            StreamerNames.HoldForBots(new[] { player.nameKey });
            return Key(player.nameKey, player.name);
        }

        // FilePlayerName with a named bot's type after it; null for others.
        internal string? FilePlayerTooltip(C3MatchFilePlayer player, C3SettingsValues settings) =>
            player.bot.Length == 0 || player.nameKey.Length == 0
                ? null
                : WithBotType(FilePlayerName(player, settings), FileBotLabel(player)!);

        // What every list calls a country: its players' names, else its
        // bot's; fallback, the world participant's name, for a bot of a map
        // that names its players. The generator's participants are record
        // keys ("player0"), never shown.
        // The names a scenario gives sides, shown in place of their players'
        // and of the sides' own (C3ScenarioPlayer); empty while none plays.
        public Dictionary<PlayerSlotId, string> SideNames { get; } = new();

        public string PlayerName(C3RosterView roster, PlayerSlotId slot, string fallback, C3SettingsValues settings)
        {
            if (SideNames.TryGetValue(slot, out string named)) return named;
            StreamerNames.HoldForBots(roster.Countries.Select(country => country.NameKey));
            string? names = null;
            foreach (C3RosterPlayer controller in roster.ControllersOf(slot))
                names = names == null
                    ? StreamerNames.Display(controller.Name, settings)
                    : names + ", " + StreamerNames.Display(controller.Name, settings);
            if (names != null) return names;
            if (BotOf(roster, slot) is not { Bot: { } bot } country) return fallback;
            if (country.NameKey != null && KnownBotName(country.NameKey) || C3Bot.C3BotPlayerNames.IsRecordKey(fallback))
                return BotPlayerName(country.NameKey, bot);
            return fallback;
        }

        // PlayerName with the bot type after a named bot's name; null for
        // others.
        public string? PlayerTooltip(C3RosterView roster, PlayerSlotId slot, string fallback, C3SettingsValues settings)
        {
            foreach (C3RosterPlayer _ in roster.ControllersOf(slot)) return null;
            return BotOf(roster, slot) is { Bot: { } bot, NameKey: { } key } && KnownBotName(key)
                ? WithBotType(PlayerName(roster, slot, fallback, settings), BotLabel(bot))
                : null;
        }

        // What every player list shows beside a bot country's name: the bot
        // as "<addon>: <type>", always with the addon, unlike the seat select
        // (BotPrefixes), and a built-in one as its type alone; null for a
        // country players control.
        public string? BotLabel(C3RosterView roster, PlayerSlotId slot)
        {
            foreach (C3RosterPlayer _ in roster.ControllersOf(slot)) return null;
            return BotOf(roster, slot) is { Bot: { } bot } ? BotLabel(bot) : null;
        }

        public string BotLabel(C3BotType bot) => (bot.Addon is { } addon ? AddonPrefix(addon) : string.Empty) + BotName(bot);

        // A match file's player as BotLabel names it.
        internal string? FileBotLabel(C3MatchFilePlayer player) =>
            player.bot.Length == 0
                ? null
                : (player.botAddon.Length != 0 ? AddonPrefix(player.botAddon) : string.Empty) +
                  (player.botKey.Length != 0 ? Key(player.botKey, player.bot) : player.bot);

        private static string AddonPrefix(string addon) => addon + ": ";

        private static C3RosterCountry? BotOf(C3RosterView roster, PlayerSlotId slot)
        {
            foreach (C3RosterCountry country in roster.Countries)
                if (country.Slot == slot && country.Bot != null) return country;
            return null;
        }

        // C3Select.ChoiceLabels for choices that are bot type ids: names may
        // repeat or look like keys, ids do not.
        public static Dictionary<string, (string? Key, string Text)> BotLabels(IEnumerable<C3BotType> bots)
        {
            var labels = new Dictionary<string, (string? Key, string Text)>();
            foreach (C3BotType bot in bots) labels[bot.Id] = (bot.Key, bot.Name);
            return labels;
        }

        // C3Select.ChoicePrefixes for the same choices: each named type's
        // addon name, when types of more than one addon, the built-in one
        // counted, are offered; else null.
        public static Dictionary<string, string>? BotPrefixes(IEnumerable<C3BotType> bots)
        {
            List<C3BotType> played = bots.Where(bot => bot.Id != C3BotTypes.Idle.Id).ToList();
            if (played.Select(bot => bot.Addon).Distinct().Count() < 2) return null;
            return played.Where(bot => bot.Addon != null).ToDictionary(bot => bot.Id, bot => AddonPrefix(bot.Addon!));
        }

        // Text shown as is in every locale (language endonyms); unbinds the
        // element so a locale change leaves it alone.
        public static void Literal(TextElement element, string text)
        {
            Unbind(element);
            element.text = text;
        }

        // A save's country: its nation, Random for one drawn at Start, or
        // while nobody played it yet the name its import gave it, a battle's
        // side (C3MatchImport).
        public string SavedCountry(C3World.C3SavedCountry country, bool unplayed) =>
            unplayed && country.Name.Length > 0 ? country.Name
            : country.Nation.Length == 0 ? RandomCountry : Country(country.Nation);

        // A nation drawn at Start, as Custom Game offers it.
        public string RandomCountry => Translate(Screens.CustomGame.C3CustomGamePlayerSlot.RandomChoice);

        public string Country(string sid) => CountryWith(sid, Key);

        internal string CountryReady(string sid, C3UiOverlayLocalization? texts) =>
            CountryWith(sid, (key, fallback) => ReadyKey(key, fallback, texts));

        private string CountryWith(string sid, Func<string, string, string> key)
        {
            string country = sid.Trim().ToLowerInvariant();
            // A nation the data labels is its label; any other's name is the
            // units table's entry under its id, and one no locale names
            // shows as a nation with its id.
            if (NationLabel(country) is { } label) return key(label, sid);
            return catalog?.UnitName(country) is not { } name ? sid
                : name != country ? name
                : key("ui.statistics.nation", "Nation") + " " + country.ToUpperInvariant();
        }

        // How the panels show the data's kinds; the engine's defaults with no
        // game root or data.
        internal C3InterfaceLooks Looks
        {
            get
            {
                if (string.IsNullOrWhiteSpace(gameRoot)) return DefaultLooks;
                try { return Interface.Looks; }
                catch (Exception exception) when (exception is C3GameplayDataException or System.IO.InvalidDataException or System.IO.IOException)
                {
                    return DefaultLooks;
                }
            }
        }

        [C3ProcessShared("constant table: the engine's defaults")]
        private static readonly C3InterfaceLooks DefaultLooks = new();

        // The interface data of the session's content: a match's own during
        // one; the menu's otherwise, or while the match's is not loaded.
        internal C3InterfaceData Interface =>
            usesContent && !string.IsNullOrWhiteSpace(gameRoot) && C3InterfaceData.Ready(gameRoot, contentAddons) is { } match
                ? match
                : process.Interface;

        // A resource's name in the current locale.
        public string ResourceLabel(C3ResourceKind kind)
        {
            C3ResourceView view = Looks.Resource(kind);
            return Key(view.Label, kind.ToString());
        }

        private string? NationLabel(string country)
        {
            if (string.IsNullOrWhiteSpace(gameRoot)) return null;
            try { return Interface.NationLabels.TryGetValue(country, out string? label) ? label : null; }
            catch (Exception exception) when (exception is C3GameplayDataException or System.IO.InvalidDataException or System.IO.IOException)
            {
                return null;
            }
        }

        // An original object's or research's display name in the current
        // locale; the SID while no original catalog is loaded.
        public string UnitName(string sid) => catalog?.UnitName(sid) ?? sid;

        public string ResearchName(C3Gameplay.C3Research research) =>
            catalog?.ResearchName(research) ?? research.Id.ResearchSid.ToString();

        public C3UI.Controls.C3TooltipName ResearchTitle(C3Gameplay.C3Research research) =>
            catalog?.ResearchTitle(research) ?? new C3UI.Controls.C3TooltipName(research.Id.ResearchSid.ToString());

        // An original object's or research's tooltip lines; empty without a catalog.
        public string TooltipDescription(string sid) => catalog?.TooltipDescription(sid) ?? string.Empty;

        private void ReloadReady()
        {
            if (!string.IsNullOrWhiteSpace(gameRoot))
            {
                try
                {
                    catalog = process.TextCatalogs.Load(gameRoot, locale, contentAddons);
                }
                catch (Exception exception)
                {
                    UnityEngine.Debug.LogWarning($"The {locale} text did not load, English shows instead: {exception}");
                    catalog = null;
                    locale = C3SettingsValues.DefaultLocale;
                }
            }
            RefreshBindings();
        }

        private void RefreshBindings()
        {
            shown = Texts;
            foreach (KeyValuePair<TextElement, Binding> binding in bindings.ToArray())
                binding.Key.text = Show(this, binding.Value);
            Refreshed?.Invoke();
        }

        // The texts were read again, as for another locale: what formats its
        // own lines, as the chat's, says them again.
        public event Action? Refreshed;

        // The culture of the text on screen, for collation.
        public CultureInfo Culture => CultureOf(Texts, locale);

        // A resource's name in a text: %resource% lowercased in the text's
        // culture, for a name inside a sentence, and %Resource% as written,
        // for a name that leads or a language that capitalises nouns.
        public string WithResource(string text, string name) =>
            text.Replace("%Resource%", name).Replace("%resource%", name.ToLower(Culture));

        // The bindings texts name as %key:<hotkey id>% (C3HotkeyInput.WithKeys).
        public C3HotkeyInput Hotkeys => process.Hotkeys;

        internal static CultureInfo CultureOf(string locale) => CultureOf(C3UiOverlayLocalization.Base, locale);

        private static CultureInfo CultureOf(C3UiOverlayLocalization texts, string locale)
        {
            try
            {
                return CultureInfo.GetCultureInfo(texts.Text(locale, C3UiOverlayLocalization.CultureKey, "en-US"));
            }
            catch (CultureNotFoundException)
            {
                return CultureInfo.InvariantCulture;
            }
        }
    }

    // The process's text: the project text with the enabled addons' texts
    // layers over it, for every reader of the process, and the install's
    // original text, by game root, locale and content layers, loaded once for
    // every session of the process.
    public sealed class C3UiTextCatalogs
    {
        private readonly C3GameInstallation install;
        private readonly C3Settings settings;
        private readonly Dictionary<string, (string Stamp, C3UnitControlLocalization Texts)> loaded = new();
        // The project text and what it was built for: the registry and the
        // settings' addon entries and order.
        private (C3AddonRegistry Registry, string? Addons, string? Order, C3UiOverlayLocalization Texts)? project;

        public C3UiTextCatalogs(C3GameInstallation install, C3Settings settings)
        {
            this.install = install;
            this.settings = settings;
        }

        // The project text for the addons enabled now; the text stage runs
        // again only when they change.
        internal C3UiOverlayLocalization Project => ReadProject(refresh: false);

        internal C3UiOverlayLocalization RefreshProject() => ReadProject(refresh: true);

        private C3UiOverlayLocalization ReadProject(bool refresh)
        {
            C3AddonRegistry registry;
            try { registry = refresh ? install.Addons : install.KnownAddons; }
            catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
            {
                if (refresh) UnityEngine.Debug.LogWarning($"The addons' texts could not be refreshed: {exception.Message}");
                lock (loaded) return project?.Texts ?? C3UiOverlayLocalization.Base;
            }

            C3SettingsValues current = settings.Current;
            lock (loaded)
            {
                if (!refresh && project is { } built && built.Registry == registry && built.Addons == current.Addons &&
                    built.Order == current.AddonOrder) return built.Texts;
                C3UiOverlayLocalization texts = C3UiOverlayLocalization.For(TextAddons(registry, current));
                project = (registry, current.Addons, current.AddonOrder, texts);
                return texts;
            }
        }

        // Runs the text stage for the addons these settings enable off the
        // calling thread, so Project finds it built once they apply.
        internal Task PrepareAsync(C3SettingsValues values)
        {
            C3AddonSet addons = TextAddons(install.Addons, values);
            return addons.Count == 0 && C3UiOverlayLocalization.IsBuilt(addons)
                ? Task.CompletedTask
                : LoadProjectAsync(addons);
        }

        internal Task<C3UiOverlayLocalization> LoadProjectAsync(C3AddonRegistry registry, C3SettingsValues values)
        {
            if (System.Threading.Monitor.TryEnter(loaded))
            {
                try
                {
                    if (project is { } built && built.Registry == registry && built.Addons == values.Addons &&
                        built.Order == values.AddonOrder) return Task.FromResult(built.Texts);
                }
                finally { System.Threading.Monitor.Exit(loaded); }
            }
            return LoadProjectAsync(TextAddons(registry, values));
        }

        private static Task<C3UiOverlayLocalization> LoadProjectAsync(C3AddonSet addons) =>
            Task.Run(() => C3UiOverlayLocalization.For(addons));

        private static C3AddonSet TextAddons(C3AddonRegistry registry, C3SettingsValues values) => new(registry.Enabled(values)
            .Where(addon => !addon.Manifest.Core && addon.Manifest.Texts != null));

        internal C3UnitControlLocalization? ReadyBase(string gameRoot, string locale)
        {
            if (!System.Threading.Monitor.TryEnter(loaded)) return null;
            try { return loaded.TryGetValue(gameRoot + "\n" + locale + "\n" + C3AddonSet.Empty.Key, out var cached) ? cached.Texts : null; }
            finally { System.Threading.Monitor.Exit(loaded); }
        }

        internal C3UnitControlLocalization Load(string gameRoot, string locale, C3AddonSet addons)
        {
            string key = gameRoot + "\n" + locale + "\n" + addons.Key;
            string stamp = addons.ContentStamp();
            lock (loaded)
                if (loaded.TryGetValue(key, out var cached) && cached.Stamp == stamp) return cached.Texts;
            C3UnitControlLocalization catalog = C3UnitControlLocalization.Load(gameRoot, locale, addons);
            lock (loaded)
            {
                if (loaded.TryGetValue(key, out var cached) && cached.Stamp == stamp) return cached.Texts;
                loaded[key] = (stamp, catalog);
                return catalog;
            }
        }
    }
}
