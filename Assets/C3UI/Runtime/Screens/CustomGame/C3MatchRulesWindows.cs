// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Gameplay;
using C3Lobby;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    // The metal of the match rules' popup and window: strips of skin between
    // metal rules over a framed list. Changes apply at once; without a
    // change, a room's member drafts its own and proposes it to the host
    // whole, and with neither it only shows.
    internal abstract class C3MatchRulesFrame : VisualElement
    {
        protected readonly C3Metal frame = new();
        protected readonly C3UiText text;

        protected C3MatchRulesFrame(C3UiText text, string name, float width, float height)
        {
            this.text = text;
            this.name = name;
            AddToClassList("c3-match-rules-window");
            styleSheets.Add(Styles());
            frame.style.width = width;
            frame.style.height = height;
            focusable = true;
            Add(frame);
        }

        // Its window, the paper a dialog layer scales (C3Layers.Open).
        public VisualElement Frame => frame;

        // The sheet every match rules row and window wears.
        public static StyleSheet Styles() => UnityEngine.Resources.Load<StyleSheet>("C3MatchRulesWindows")
            ?? throw new InvalidOperationException("C3MatchRulesWindows.uss is missing.");

        // A skin strip, under a metal rule unless it is the first; unpadded,
        // its control meets the metal.
        protected C3Flex Strip(string name, bool padded = true)
        {
            if (frame.childCount != 0) frame.Add(new C3Rule());
            var strip = new C3Flex
            {
                name = name, Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset,
                Padding = new C3Insets(padded ? C3Space.Inset : C3Space.None)
            };
            var skin = new C3Skin();
            skin.Add(strip);
            frame.Add(skin);
            return strip;
        }

        // The list on a skin, under a metal rule.
        protected C3Skin AddList(VisualElement list)
        {
            frame.Add(new C3Rule());
            var skin = new C3Skin { name = "list-skin" };
            skin.Add(list);
            frame.Add(skin);
            return skin;
        }

        protected C3Input Search(Action<string> changed)
        {
            var search = new C3Input { name = "search" };
            search.Q<TextField>().textEdition.placeholder = text.Key("ui.match.restrictions.search", "Search...");
            search.RegisterValueChangedCallback(evt => changed(evt.newValue.Trim()));
            search.style.flexGrow = 1;
            return search;
        }

        protected static Label Text(string value, string className)
        {
            var label = new Label(value);
            label.AddToClassList(className);
            return label;
        }

        // Propose: the draft to the host. Once the room relays it back
        // (Relayed), not again until it changes; a proposal the room dropped
        // (its chat allowance) may go again as it is.
        protected C3Button ProposeButton(Action clicked)
        {
            var button = new C3Button { name = "propose", Size = C3ButtonSize.Small };
            button.SetCaptionKey("ui.match.propose", "Propose");
            button.clicked += clicked;
            return button;
        }
    }

    // A room host's nation and team locks, and their changes.
    internal readonly struct C3PoolLocks
    {
        public C3PoolLocks(bool nations, bool teams, Action<bool> nationsChanged, Action<bool> teamsChanged) =>
            (Nations, Teams, NationsChanged, TeamsChanged) = (nations, teams, nationsChanged, teamsChanged);
        public bool Nations { get; }
        public bool Teams { get; }
        public Action<bool> NationsChanged { get; }
        public Action<bool> TeamsChanged { get; }
    }

    // The nations a Random seat draws from (ticked can be drawn), and the
    // host's nation and team locks: a popup under the Nation column's
    // heading, its search focused, closed by Escape or a click outside it.
    internal sealed class C3NationPoolPopup : C3MatchRulesFrame
    {
        private const float Width = 300, Height = 312;
        private readonly C3Table table = new() { name = "list", ShowHeader = false, ControlRows = false, Selectable = false };
        // The nations the match may be played as.
        private readonly IReadOnlyList<C3Nation> nations;
        private readonly Dictionary<C3Nation, C3Checkbox> rows = new();
        private readonly C3Checkbox all;
        private readonly C3Checkbox? lockNations, lockTeams;
        private readonly Label count = Text(string.Empty, "c3-match-rules-count");
        private readonly Label poolError = new() { name = "nation-pool-error" };
        private readonly Action<C3NationPool>? changed, proposed;
        private readonly C3Button? propose;
        private readonly VisualElement anchor;
        // The pool shown: the room's, or a member's draft of its own.
        private C3NationPool pool;
        private C3NationPool room;
        private C3NationPool? lastProposed;
        // Every nation unticked here, the pool stored as it was: a pool
        // draws one nation at least, so the popup holds the empty choice
        // until a nation is ticked again, and closed, the stored pool stays.
        private C3NationPool? emptied;

        // locks: a room host's only; proposed: another member's, without changed.
        public C3NationPoolPopup(C3UiText text, IReadOnlyList<C3Nation> nations, VisualElement anchor, C3NationPool pool,
            Action<C3NationPool>? changed, C3PoolLocks? locks, Action<C3NationPool>? proposed = null)
            : base(text, "nation-pool", Width, Height + (locks == null ? 0 : C3Size.Row + (float)C3Space.Tight) +
                (changed == null && proposed != null ? C3Size.Header : 0))
        {
            this.nations = nations;
            this.anchor = anchor;
            this.pool = room = pool;
            this.changed = changed;
            this.proposed = changed == null ? proposed : null;
            bool editable = changed != null || this.proposed != null;
            all = new C3Checkbox(text.Key("ui.match.restrictions.all_nations", "All nations")) { name = "pool-all" };
            C3Input search = Search(filter =>
            {
                C3Nation[] order = Ordered();
                for (int index = 0; index < order.Length; index++)
                    table.SetRowVisible(index, Name(order[index]).Contains(filter, StringComparison.CurrentCultureIgnoreCase));
            });
            Strip("pool-toolbar", padded: false).Add(search);
            // All nations ticks or clears every row; then the count.
            frame.Add(new C3Rule());
            var head = new C3Flex
            {
                name = "pool-head", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset, Grow = 1,
                Padding = new C3Insets(C3Space.None, C3Space.Inset)
            };
            var header = new C3SkinHeader();
            header.Add(head);
            frame.Add(header);
            head.Add(all);
            head.Add(count);
            table.Scroll.verticalScrollerVisibility = ScrollerVisibility.AlwaysVisible;
            poolError.text = text.Key("ui.match.nation_pool.too_large", "The pool is too large to send.");
            poolError.style.display = DisplayStyle.None;
            AddList(table).Add(poolError);
            if (locks is { } rule)
            {
                // One under the other: each label on one line in every locale,
                // and a click anywhere along its line ticks its box.
                C3Flex strip = Strip("pool-lock");
                strip.Direction = C3FlexDirection.Column;
                strip.Align = C3FlexAlign.Stretch;
                strip.Gap = C3Space.Tight;
                C3Checkbox Lock(string name, string key, string fallback, bool value, Action<bool> set)
                {
                    var box = new C3Checkbox(text.Key(key, fallback)) { name = name, value = value };
                    box.RegisterValueChangedCallback(evt => set(evt.newValue));
                    strip.Add(box);
                    return box;
                }
                lockNations = Lock("lock-nations", "ui.match.lock_nations", "Lock nations", rule.Nations, rule.NationsChanged);
                lockTeams = Lock("lock-teams", "ui.match.lock_teams", "Lock teams", rule.Teams, rule.TeamsChanged);
            }
            if (this.proposed != null)
            {
                C3Flex strip = Strip("pool-propose");
                strip.Justify = C3FlexJustify.End;
                propose = ProposeButton(() => this.proposed?.Invoke(this.pool));
                strip.Add(propose);
            }

            foreach (C3Nation nation in nations)
            {
                var row = new C3Checkbox(Name(nation)) { name = "pool-" + nation.Id };
                row.RegisterValueChangedCallback(_ => Pick());
                row.SetEnabled(editable);
                rows.Add(nation, row);
            }
            all.SetEnabled(editable);
            all.style.flexGrow = 1;
            all.RegisterValueChangedCallback(evt =>
            {
                foreach (C3Checkbox row in rows.Values) row.SetValueWithoutNotify(evt.newValue);
                Pick();
            });
            table.SetRows(Ordered(), new C3TableColumn<C3Nation>(() => new VisualElement(), 0, nation => rows[nation]));
            Show(pool, locks?.Nations ?? false, locks?.Teams ?? false);
            // A popup: over its window, Escape closes it first.
            C3Layers.Register(this, () =>
            {
                RemoveFromHierarchy();
                return true;
            }, window: false);
            RegisterCallback<AttachToPanelEvent>(evt =>
            {
                evt.destinationPanel.visualTree.RegisterCallback<PointerDownEvent>(Outside, TrickleDown.TrickleDown);
                // Typing filters at once, after the layer's own opening focus.
                schedule.Execute(() => search.Q<TextField>().Focus());
            });
            RegisterCallback<DetachFromPanelEvent>(evt =>
                evt.originPanel.visualTree.UnregisterCallback<PointerDownEvent>(Outside, TrickleDown.TrickleDown));
        }

        // A click on its anchor toggles it there.
        private void Outside(PointerDownEvent evt)
        {
            if (evt.target is VisualElement target && (Contains(target) || anchor.Contains(target))) return;
            RemoveFromHierarchy();
        }

        private C3Nation[] Ordered() => nations.OrderBy(Name, StringComparer.CurrentCulture).ToArray();

        private string Name(C3Nation nation) => text.Country(nation.Id);

        // This member's proposal, as the room relayed it.
        public void Relayed(C3NationPool proposal)
        {
            lastProposed = proposal;
            Draw();
        }

        // The room's pool and locks; a draft not yet the room's stays.
        public void Show(C3NationPool shown, bool nationsLocked, bool teamsLocked)
        {
            bool drafted = proposed != null && (!pool.Equals(room) || emptied != null);
            room = shown;
            if (!drafted)
            {
                if (!pool.Equals(shown)) poolError.style.display = DisplayStyle.None;
                pool = shown;
                if (!Equals(emptied, shown)) emptied = null;
            }
            lockNations?.SetValueWithoutNotify(nationsLocked);
            lockTeams?.SetValueWithoutNotify(teamsLocked);
            Draw();
        }

        private void Draw()
        {
            C3Nation[] drawable = emptied == null ? pool.Drawable(nations) : Array.Empty<C3Nation>();
            foreach ((C3Nation nation, C3Checkbox row) in rows) row.SetValueWithoutNotify(drawable.Contains(nation));
            all.SetValueWithoutNotify(drawable.Length == nations.Count);
            count.text = Count(text, drawable.Length, nations.Count);
            propose?.SetEnabled(emptied == null && !pool.Equals(room) && !Equals(pool, lastProposed));
        }

        public static string Count(C3UiText text, int drawable, int total) =>
            text.Key("ui.match.nation_pool.count", "%count% of %total%")
                .Replace("%count%", drawable.ToString(CultureInfo.CurrentCulture))
                .Replace("%total%", total.ToString(CultureInfo.CurrentCulture));

        // An empty selection keeps the stored pool until a nation is ticked again.
        private void Pick()
        {
            C3Nation[] included = rows.Where(row => row.Value.value).Select(row => row.Key).ToArray();
            emptied = included.Length == 0 ? pool : null;
            bool tooLarge = false;
            if (emptied == null)
            {
                IEnumerable<C3Nation> excluded = rows.Where(row => !row.Value.value).Select(row => row.Key);
                if (C3NationPool.ForSelection(included, excluded) is { } selected)
                {
                    pool = selected;
                    changed?.Invoke(pool);
                }
                else tooLarge = true;
            }
            if (changed != null) room = pool;
            Draw();
            poolError.style.display = tooLarge ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }

    // The match's bans and per-player limits. The one-click presets sit over
    // the tabs; buildings and units are two columns of named items (icon,
    // wrapping name, box, limit), each with the HUD's production tooltip, and
    // upgrades one chain a line under the building that researches it. All
    // nations edits every nation's version; a nation, its own
    // (C3MatchContentRules).
    internal sealed class C3RestrictionsWindow : C3MatchRulesFrame
    {
        // A line of the list: a building's heading, or its items or chain.
        private sealed class Line
        {
            public (string Name, string Icon, int Count)? Heading { get; set; }
            public C3RestrictionItem[] Items { get; set; } = Array.Empty<C3RestrictionItem>();
            public C3RestrictionChain? Chain { get; set; }
        }

        // Buildings or units per line; a chain takes one.
        private const int GridColumns = 2;
        // Target icons a chain shows; past them a count.
        private const int ShownTargets = 4;
        // The original's 40px icon art.
        private const float Icon = 40;
        private const float GridInset = Icon + 2 * (float)C3Space.Tight;
        // A heading's skin header and its rules; one after the first sits a gap below the line above.
        private const float HeadingHeight = C3Size.Header + C3Rule.Thickness;
        private readonly C3WorldCatalogs catalogs;
        private readonly C3RestrictionLists lists;
        // The nations the match may be played as, by sid.
        private readonly string[] nationSids;
        private readonly C3GroupedList list = new() { name = "list" };
        private readonly C3Tooltip hover = new();
        private readonly List<IDisposable> tooltips = new();
        private readonly Dictionary<C3RestrictionKind, C3Button> tabs = new();
        private readonly List<(C3MatchContentPreset Preset, C3Checkbox Box)> presets = new();
        private readonly Action<C3MatchContentRules>? changed, proposed;
        private readonly C3Button? propose;
        // Restrictions past what a room sends say so, and are not proposed.
        private readonly Label tooLarge = new() { name = "restrictions-too-large" };
        private readonly Label summary = Text(string.Empty, "c3-match-rules-summary");
        private readonly C3Select units = new() { name = "restrictions-unit", TranslateChoices = false };
        // The chains opened to show every target; all start closed.
        private readonly HashSet<C3RestrictionChain> expanded = new();
        // The rules shown: the room's, or a member's draft of its own.
        private C3MatchContentRules rules = C3MatchContentRules.Default;
        private C3MatchContentRules room = C3MatchContentRules.Default;
        private C3MatchContentRules? lastProposed;
        // The last change was too large to send and left the rules alone.
        private bool refused;
        private C3RestrictionKind kind = C3RestrictionKind.Units;
        private string filter = string.Empty;
        // Null: All nations.
        private string? nation;
        // The upgrades' target filter; null: all of them.
        private string? unit;
        private List<Line> lines = new();

        // proposed: another member's, without changed.
        public C3RestrictionsWindow(C3UiText text, IReadOnlyList<C3Nation> playable, C3WorldCatalogs catalogs,
            C3RestrictionLists lists, C3MatchContentRules content, Action<C3MatchContentRules>? changed,
            Action<C3MatchContentRules>? proposed = null)
            : base(text, "match-restrictions", 720, 714)
        {
            this.catalogs = catalogs;
            this.changed = changed;
            this.proposed = changed == null ? proposed : null;
            this.lists = lists;
            nationSids = playable.Select(each => each.Id).ToArray();
            // Over a darkened screen; the header drags it off its centre.
            AddToClassList("c3-match-rules-overlay");
            var header = new C3WindowHeader("ui.match.restrictions.title", "Match restrictions", frame, this);
            header.Close.name = "match-restrictions-close";
            header.Close.clicked += RemoveFromHierarchy;
            frame.Add(header);

            C3Flex nationStrip = Strip("restrictions-nation-strip");
            nationStrip.Add(Text(text.Key("customgame.text.nation", "Nation"), "c3-match-rules-strip-label"));
            string allNations = text.Key("ui.match.restrictions.all_nations", "All nations");
            var nations = new C3Select(string.Empty, nationSids.Select(text.Country).Prepend(allNations).ToList(), 0)
            {
                name = "restrictions-nation", TranslateChoices = false
            };
            nations.RegisterValueChangedCallback(_ =>
            {
                nation = nations.index <= 0 ? null : nationSids[nations.index - 1];
                ShowRows();
            });
            nationStrip.Add(nations);
            units.RegisterValueChangedCallback(evt =>
            {
                unit = units.index <= 0 ? null : evt.newValue;
                ShowRows();
            });
            nationStrip.Add(units);
            nationStrip.Add(new VisualElement { style = { flexGrow = 1 } });
            C3Input search = Search(value =>
            {
                filter = value;
                ShowRows();
            });
            search.style.flexGrow = 0;
            nationStrip.Add(search);

            // The presets in two columns, read down; the shorter column starts
            // level with the longer one.
            C3Flex presetStrip = Strip("restrictions-presets");
            presetStrip.Gap = C3Space.Block;
            presetStrip.Align = C3FlexAlign.Start;
            IReadOnlyList<C3MatchContentPreset> all = catalogs.Presets.Content;
            int perColumn = (all.Count + 1) / 2;
            for (int column = 0; column < 2; column++)
            {
                var stack = new C3Flex { Grow = 1, style = { flexBasis = 0 } };
                foreach (C3MatchContentPreset preset in all.Skip(column * perColumn).Take(perColumn))
                {
                    var box = new C3Checkbox(text.Key(preset.Key, preset.Key))
                        { name = "preset-" + preset.Key.Split('.').Last() };
                    box.SetEnabled(Editable);
                    box.RegisterValueChangedCallback(evt => Commit(rules.WithPreset(preset, evt.newValue, all)));
                    presets.Add((preset, box));
                    stack.Add(box);
                }
                presetStrip.Add(stack);
            }

            C3Flex toolbar = Strip("restrictions-toolbar");
            foreach (C3RestrictionKind each in Enum.GetValues(typeof(C3RestrictionKind)))
            {
                var tab = new C3Button { name = "tab-" + each.ToString().ToLowerInvariant(), Size = C3ButtonSize.Mini };
                if (each == C3RestrictionKind.Buildings) tab.SetCaptionKey("ui.match.restrictions.buildings", "Buildings");
                else if (each == C3RestrictionKind.Units) tab.SetCaptionKey("ui.match.restrictions.units", "Units");
                else tab.SetCaptionKey("ui.match.restrictions.upgrades", "Upgrades");
                tab.clicked += () =>
                {
                    kind = each;
                    ShowRows();
                };
                tabs.Add(each, tab);
                toolbar.Add(tab);
            }
            summary.style.flexGrow = 1;
            toolbar.Add(summary);
            AddList(list);

            C3Flex footer = Strip("restrictions-footer");
            footer.Justify = C3FlexJustify.SpaceBetween;
            var reset = new C3Button { name = "reset", Size = C3ButtonSize.Small };
            reset.SetCaptionKey("ui.match.restrictions.reset", "Reset to defaults");
            reset.clicked += () => Commit(C3MatchContentRules.Default);
            reset.SetEnabled(Editable);
            var done = new C3Button { name = "done", Size = C3ButtonSize.Small };
            done.SetCaptionKey("ui.match.restrictions.done", "Done");
            done.clicked += RemoveFromHierarchy;
            footer.Add(reset);
            // Done, then a member's Propose, the primary action, on the right.
            var actions = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            actions.Add(done);
            if (this.proposed != null)
            {
                propose = ProposeButton(() => this.proposed?.Invoke(rules));
                actions.Add(propose);
            }
            tooLarge.text = text.Key("ui.match.restrictions.too_large", "Too many restrictions to send.");
            tooLarge.style.display = DisplayStyle.None;
            footer.Add(tooLarge);
            footer.Add(actions);
            C3Layers.Register(this, () =>
            {
                RemoveFromHierarchy();
                return true;
            });
            RegisterCallback<DetachFromPanelEvent>(_ => hover.Hide());
            rules = content;
            Show(content);
        }

        // Whether its controls change anything: the rules, or a draft.
        private bool Editable => changed != null || proposed != null;

        // Every line built at once, as a test that reads them all needs.
        internal bool BuildsEveryRow
        {
            get => list.BuildsEveryLine;
            set => list.BuildsEveryLine = value;
        }

        // "N banned · M limited", or Default.
        public static string Summary(C3UiText text, C3MatchContentRules content) => content.Equals(C3MatchContentRules.Default)
            ? text.Key("ui.match.restrictions.default", "Default")
            : string.Join(" · ", new[]
            {
                (Key: "ui.match.restrictions.banned_count", Text: "%count% banned", Count: content.BanCount),
                (Key: "ui.match.restrictions.limited_count", Text: "%count% limited", Count: content.UnitLimits.Count)
            }.Where(part => part.Count != 0).Select(part => text.Key(part.Key, part.Text)
                .Replace("%count%", part.Count.ToString(CultureInfo.CurrentCulture))));

        // This member's proposal, as the room relayed it.
        public void Relayed(C3MatchContentRules proposal)
        {
            lastProposed = proposal;
            ShowRows();
        }

        // Another member's change; a draft not yet the room's stays.
        public void Show(C3MatchContentRules content)
        {
            if (rules.Equals(room)) rules = content;
            room = content;
            ShowRows();
        }

        // A change past what a room sends never reaches the rules: the rules
        // stay as they were and the window says so until the next edit.
        private void Commit(C3MatchContentRules content)
        {
            refused = changed != null && !C3LobbyProposal.FitsContent(content);
            if (!refused)
            {
                rules = content;
                if (changed != null)
                {
                    room = content;
                    changed(content);
                }
            }
            ShowRows();
        }

        // The playable nations among these versions.
        private List<string> Countries(IEnumerable<C3ContentEntry> entries) =>
            entries.Select(entry => entry.Country).Distinct().Where(nationSids.Contains).ToList();

        // Banned for the nation in view or, under All nations, for every one.
        private bool Banned(IReadOnlyCollection<C3ContentEntry> entries) => nation != null
            ? entries.Any(entry => entry.Country == nation && rules.Bans(entry))
            : Countries(entries) is { Count: > 0 } countries
                ? countries.All(country => entries.Any(entry => entry.Country == country && rules.Bans(entry)))
                : entries.Any(rules.Bans);

        // Under All nations, banned for some nations, not all: its box shows the dash.
        private bool Partly(IReadOnlyCollection<C3ContentEntry> entries) => nation == null && !Banned(entries) &&
            entries.Any(entry => nationSids.Contains(entry.Country) && rules.Bans(entry));

        // Every version in view allowed or banned. An every-nation entry other
        // rows share stays theirs: then each nation's own.
        private C3MatchContentRules Allowed(IReadOnlyCollection<C3ContentEntry> entries, bool allowed)
        {
            if (nation == null && !entries.Any(entry => lists.Shared.Contains((entry.Research, entry.All))))
                return rules.WithBannedEverywhere(entries, !allowed);
            C3MatchContentRules edited = rules;
            foreach (C3ContentEntry entry in entries.Where(entry => nation == null ? nationSids.Contains(entry.Country) : entry.Country == nation))
                edited = edited.WithBanned(entry, !allowed);
            return edited;
        }

        private int? Limit(C3RestrictionItem item) => nation != null
            ? item.Members.Where(member => member.Country == nation).Select(member => rules.Limit(nation, member.Sid)).FirstOrDefault(limit => limit != null)
            : item.Members.Select(member => rules.UnitLimits.TryGetValue(C3MatchContentRules.AllNations + "/" + member.Sid, out int all) ? all : (int?)null)
                .FirstOrDefault(limit => limit != null);

        // The banned research that keeps a level out of reach for every nation
        // in view, the first one's name; none when one of them can reach it.
        private string? Blocker(C3RestrictionLevel level)
        {
            string? first = null;
            foreach ((C3ContentEntry entry, C3ResearchId id) in level.Members.Where(member =>
                         nation == null ? nationSids.Contains(member.Entry.Country) : member.Entry.Country == nation))
            {
                if (!catalogs.Research.TryGet(id, out C3Research? research)) continue;
                if (C3EconomyRules.BlockedBy(catalogs.Research, research, catalogs.Research.Menu(lists.HostOf[id]), other =>
                        rules.Bans(new C3ContentEntry(true, other.NationSid.ToString(), other.ResearchSid.ToString()))) is not { } blocker)
                    return null;
                first ??= lists.LevelOf.TryGetValue(blocker, out C3RestrictionLevel? named) ? named.Name
                    : catalogs.Research.TryGet(blocker, out C3Research? unlisted) ? text.ResearchName(unlisted) : blocker.ResearchSid.ToString();
            }
            return first;
        }

        private void ShowRows()
        {
            foreach ((C3RestrictionKind each, C3Button tab) in tabs) tab.Checked = each == kind;
            foreach ((C3MatchContentPreset preset, C3Checkbox box) in presets)
            {
                C3ContentBanState state = rules.PresetState(preset);
                box.SetValueWithoutNotify(state == C3ContentBanState.Full);
                box.Mixed = state == C3ContentBanState.Partial;
            }
            summary.text = Summary(text, rules);
            bool fits = !refused && C3LobbyProposal.FitsContent(rules);
            tooLarge.style.display = fits ? DisplayStyle.None : DisplayStyle.Flex;
            propose?.SetEnabled(fits && !rules.Equals(room) && !rules.Equals(lastProposed));
            bool upgrades = kind == C3RestrictionKind.Upgrades;
            // The filter lists the nation's upgrade targets.
            units.style.display = upgrades ? DisplayStyle.Flex : DisplayStyle.None;
            string allUnits = text.Key("ui.match.restrictions.all_units", "For all");
            units.choices = lists.Chains.SelectMany(Targets).Distinct()
                .OrderBy(name => name, StringComparer.CurrentCulture).Prepend(allUnits).ToList();
            if (unit != null && !units.choices.Contains(unit)) unit = null;
            units.SetValueWithoutNotify(unit ?? allUnits);
            units.ChoiceLabels = units.choices.ToDictionary(choice => choice, choice => ((string?)null, choice == allUnits
                ? allUnits
                : text.Key("ui.match.restrictions.unit", "For: %unit%").Replace("%unit%", choice)));
            bool Matches(string name) => filter.Length == 0 || name.Contains(filter, StringComparison.CurrentCultureIgnoreCase);
            lines = new List<Line>();
            if (upgrades)
                foreach (var group in lists.Chains.Where(chain => (nation == null || chain.Countries.Contains(nation)) &&
                                 (unit == null || Targets(chain).Contains(unit)) && chain.Levels.Any(level => Matches(level.Name)))
                             .GroupBy(chain => chain.Building.Name))
                {
                    lines.Add(new Line { Heading = (group.Key, group.First().Building.Icon, group.Count()) });
                    lines.AddRange(group.Select(chain => new Line { Chain = chain }));
                }
            else
            {
                C3RestrictionItem[] shown = lists.Items.Where(item => item.Kind == kind &&
                    (nation == null || item.Members.Any(member => member.Country == nation)) && Matches(item.Name)).ToArray();
                // Units under the building that produces each: the picked
                // nation's, or the first in catalog order under All nations.
                var groups = new List<((string, string, int)? Heading, C3RestrictionItem[] Items)>();
                if (kind == C3RestrictionKind.Units)
                    foreach (var group in shown.GroupBy(Producer).OrderBy(group => lists.Producers.IndexOf(group.Key.Name)))
                        groups.Add(((group.Key.Name, group.Key.Icon, group.Count()), group.ToArray()));
                else groups.Add((null, shown));
                foreach (((string, string, int)? heading, C3RestrictionItem[] items) in groups)
                {
                    if (heading != null) lines.Add(new Line { Heading = heading });
                    for (int at = 0; at < items.Length; at += GridColumns)
                        lines.Add(new Line { Items = items.Skip(at).Take(GridColumns).ToArray() });
                }
            }
            hover.Hide();
            foreach (IDisposable binding in tooltips) binding.Dispose();
            tooltips.Clear();
            // An upgrade's line is its icon; the others' also hold a limit box.
            float row = Icon + 2 * (float)(upgrades ? C3Space.Hairline : C3Space.Inset);
            var heights = lines.Select((line, index) => line.Heading != null
                    ? index == 0 ? HeadingHeight : (float)C3Space.Gap + HeadingHeight + C3Rule.Thickness
                    : line.Chain is { } chain
                        ? row + (expanded.Contains(chain) ? GridHeight(chain) : 0) + (NamesNations(chain) ? C3Size.Line : 0)
                        : row)
                .ToList();
            // A heading's strip starts under its gap and rule, but the first's.
            var headings = lines.Select((line, index) => (line, index)).Where(each => each.line.Heading != null)
                .Select(each => (each.index, each.index == 0 ? 0f : (float)C3Space.Gap)).ToList();
            list.SetLines(heights, headings, Build, index =>
            {
                // On the list's own skin: the header art's edges are not
                // opaque, and the rows under it must not show through.
                var backing = new C3Skin();
                (string name, string icon, int count) = lines[index].Heading!.Value;
                backing.Add(Heading(name, icon, count, first: true));
                return backing;
            }, HeadingHeight);
        }

        // A line's content, as the list builds it.
        private VisualElement Build(int index)
        {
            Line line = lines[index];
            if (line.Heading is { } heading) return Heading(heading.Name, heading.Icon, heading.Count, index == 0);
            var cells = new C3Flex { Direction = C3FlexDirection.Row, Grow = 1, Padding = new C3Insets(C3Space.None, C3Space.Inset) };
            if (line.Chain is { } chain)
            {
                VisualElement cell = ChainCell(chain);
                if (expanded.Contains(chain))
                {
                    var open = new C3Flex { Grow = 1 };
                    cell.style.height = Icon + 2 * (float)C3Space.Hairline;
                    open.Add(cell);
                    open.Add(Grid(chain));
                    cell = open;
                }
                // A long name or one over its nations' line grows its line; an
                // opened line is as tall as its grid wants.
                else cell.RegisterCallback<GeometryChangedEvent>(_ => Fit(index, cell));
                cell.style.flexGrow = 1;
                cells.Add(cell);
                return cells;
            }
            for (int column = 0; column < GridColumns; column++)
            {
                // An exact share, padding included, whatever its name or a
                // short last line's empty places: the boxes line up.
                VisualElement cell = column < line.Items.Length ? ItemCell(line.Items[column]) : new VisualElement();
                cell.style.flexGrow = 0;
                cell.style.flexShrink = 0;
                cell.style.flexBasis = Length.Percent(100f / GridColumns);
                cells.Add(cell);
            }
            return cells;
        }

        private void Fit(int index, VisualElement cell)
        {
            float text = cell.Query<Label>().ToList().Where(label =>
                    label.ClassListContains("c3-match-rules-item-name") || label.ClassListContains("c3-match-rules-nations"))
                .Sum(label => float.IsNaN(label.layout.height) ? 0 : label.layout.height);
            float needed = text + 2 * (float)C3Space.Tight - cell.layout.height;
            if (needed >= 0.5f) list.Grow(index, cell.layout.height + needed);
        }

        private (string Name, string Icon) Producer(C3RestrictionItem item)
        {
            var made = item.Producers.FirstOrDefault(producer => producer.Country == nation);
            if (made.Name == null) made = item.Producers[0];
            return (made.Name, made.Icon);
        }

        private string GroupName(C3TargetGroup group) => group switch
        {
            C3TargetGroup.Infantry => text.Key("ui.match.restrictions.group.infantry", "Infantry"),
            C3TargetGroup.Cavalry => text.Key("ui.match.restrictions.group.cavalry", "Cavalry"),
            C3TargetGroup.Artillery => text.Key("ui.match.restrictions.group.artillery", "Artillery"),
            C3TargetGroup.Ships => text.Key("ui.match.restrictions.group.ships", "Ships"),
            C3TargetGroup.Peasants => text.Key("ui.match.restrictions.group.peasants", "Peasants"),
            _ => text.Key("ui.match.restrictions.group.buildings", "Buildings")
        };

        // Each target once, the nation's when one is picked.
        private List<(string Country, string Name, string Icon, C3TargetGroup Group)> ShownTargetsOf(C3RestrictionChain chain) =>
            chain.Targets.Where(target => nation == null || target.Country == nation)
                .GroupBy(target => target.Name).Select(group => group.First()).ToList();

        // The chain's target names, the nation's when one is picked.
        private IEnumerable<string> Targets(C3RestrictionChain chain) => ShownTargetsOf(chain).Select(target => target.Name);

        // A target's icon with its own unit's or building's tooltip.
        private C3Image TargetIcon((string Country, string Name, string Icon, C3TargetGroup Group) target, string className)
        {
            var art = new C3Image { Source = target.Icon, pickingMode = PickingMode.Position };
            art.AddToClassList(className);
            if (lists.ItemsByName.TryGetValue(target.Name, out C3RestrictionItem? item)) tooltips.Add(hover.Bind(art, TipOf(item.Tips)));
            else art.tooltip = target.Name;
            return art;
        }

        // The icons that fit a line of the opened grid, at their own size.
        private int GridIconsPerLine() => Math.Max(1, (int)((list.Scroll.contentViewport.layout.width - 2 * (float)C3Space.Inset - GridInset) /
            (Icon + 2 * (float)C3Space.Hairline)));

        private float GridHeight(C3RestrictionChain chain) => ShownTargetsOf(chain).GroupBy(target => target.Group).Sum(group =>
            C3Size.Line + (float)Math.Ceiling(group.Count() / (double)GridIconsPerLine()) * (Icon + 2 * (float)C3Space.Hairline)) + (float)C3Space.Tight;

        // Every target under the chain's name, by group, at the icons' own size.
        private VisualElement Grid(C3RestrictionChain chain)
        {
            var grid = new C3Flex { name = "target-grid", Padding = new C3Insets(C3Space.None, C3Space.Inset) };
            grid.style.paddingLeft = GridInset + (float)C3Space.Inset;
            foreach (var group in ShownTargetsOf(chain).GroupBy(target => target.Group).OrderBy(group => group.Key))
            {
                grid.Add(Text($"{GroupName(group.Key)} ({group.Count().ToString(CultureInfo.CurrentCulture)})", "c3-match-rules-group"));
                var icons = new VisualElement { name = "group-icons" };
                icons.AddToClassList("c3-match-rules-group-icons");
                foreach (var target in group) icons.Add(TargetIcon(target, "c3-match-rules-grid-icon"));
                grid.Add(icons);
            }
            return grid;
        }

        // A level's value, or its number where the levels read alike.
        private static string LevelText(C3RestrictionChain chain, int level) =>
            chain.Levels[level].Value is { Length: > 0 } value && chain.Levels.Select(each => each.Value).Distinct().Count() > 1
                ? value : (level + 1).ToString(CultureInfo.CurrentCulture);

        // Under All nations, a unique chain's line naming its nations.
        private bool NamesNations(C3RestrictionChain chain) => chain.Split && nation == null;

        private VisualElement Heading(string name, string icon, int count, bool first)
        {
            var heading = new C3Flex { Grow = 1 };
            heading.AddToClassList("c3-match-rules-heading");
            if (!first)
            {
                heading.style.marginTop = (float)C3Space.Gap;
                heading.Add(new C3Rule());
            }
            var header = new C3SkinHeader();
            header.Slot.style.justifyContent = Justify.FlexStart;
            var art = new C3Image { Source = icon };
            art.AddToClassList("c3-match-rules-heading-icon");
            header.Slot.Insert(0, art);
            header.Title = name;
            header.TitleLabel.style.flexGrow = 1;
            header.Add(Text((kind == C3RestrictionKind.Units
                    ? text.Key("ui.match.restrictions.unit_count", "Units: %count%")
                    : text.Key("ui.match.restrictions.upgrade_count", "Upgrades: %count%"))
                .Replace("%count%", count.ToString(CultureInfo.CurrentCulture)), "c3-match-rules-summary"));
            heading.Add(header);
            heading.Add(new C3Rule());
            return heading;
        }

        private static C3Flex CellOf()
        {
            var cell = new C3Flex
            {
                Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight,
                Padding = new C3Insets(C3Space.None, C3Space.Tight)
            };
            cell.AddToClassList("c3-match-rules-cell");
            return cell;
        }

        private static C3Image IconOf(string source, bool banned)
        {
            var icon = new C3Image { Source = source };
            icon.AddToClassList("c3-match-rules-icon");
            icon.EnableInClassList("c3-match-rules-banned", banned);
            return icon;
        }

        // Unticked is banned, the dash banned for some nations; locked, out
        // of reach behind a banned upgrade.
        private C3Checkbox AllowedBox(IReadOnlyCollection<C3ContentEntry> entries, bool banned, bool locked = false)
        {
            bool partly = !banned && !locked && Partly(entries);
            var allowed = new C3Checkbox(string.Empty) { value = !banned && !locked && !partly, Mixed = partly };
            allowed.AddToClassList("c3-match-rules-allowed");
            allowed.SetEnabled(Editable && !locked);
            allowed.RegisterValueChangedCallback(evt => Commit(Allowed(entries, evt.newValue)));
            return allowed;
        }

        // Blank or the original's own number keeps the original's limit.
        private C3Input LimitField(C3RestrictionItem item, bool banned)
        {
            string country = nation ?? C3MatchContentRules.AllNations;
            var limit = new C3Input
            {
                value = banned ? "0" : (Limit(item) ?? item.Original)?.ToString(CultureInfo.InvariantCulture) ?? string.Empty
            };
            limit.AddToClassList("c3-match-rules-limit");
            limit.Q<TextField>().isDelayed = true;
            limit.SetEnabled(Editable && !banned);
            limit.RegisterValueChangedCallback(evt =>
            {
                string digits = new(evt.newValue.Where(c => c is >= '0' and <= '9').ToArray());
                int? value = digits.Length == 0 ? null
                    : int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int count) ? count : int.MaxValue;
                C3MatchContentRules edited = rules;
                foreach (string sid in item.Members.Where(member => nation == null || member.Country == nation).Select(member => member.Sid).Distinct())
                    edited = edited.WithLimit(country, sid, value, item.Original);
                Commit(edited);
            });
            return limit;
        }

        // A building or unit: its icon, its name wrapping beside it, its box
        // and limit, all under its production tooltip.
        private VisualElement ItemCell(C3RestrictionItem item)
        {
            bool banned = Banned(item.Members);
            C3Flex cell = CellOf();
            tooltips.Add(hover.Bind(cell, TipOf(item.Tips)));
            cell.Add(IconOf(item.Icon, banned));
            Label name = Text(item.Name, "c3-match-rules-item-name");
            name.EnableInClassList("c3-match-rules-banned", banned);
            cell.Add(name);
            cell.Add(AllowedBox(item.Members, banned));
            cell.Add(LimitField(item, banned));
            return cell;
        }

        // An upgrade chain: its first level's icon and its name, its targets,
        // then a box per level under its value, each with its own tooltip.
        private VisualElement ChainCell(C3RestrictionChain chain)
        {
            C3RestrictionLevel first = chain.Levels[0];
            List<C3ContentEntry> Entries(C3RestrictionLevel level) => level.Members.Select(member => member.Entry).ToList();
            bool firstBanned = Banned(Entries(first));
            string? blocker = firstBanned ? null : Blocker(first);
            bool banned = firstBanned || blocker != null;
            C3Flex cell = CellOf();
            C3Image icon = IconOf(first.Icon, banned);
            cell.Add(icon);
            Label name = Text(chain.Title, "c3-match-rules-item-name");
            name.EnableInClassList("c3-match-rules-banned", banned);
            if (NamesNations(chain))
            {
                // Its nations on a line of their own under its name; all of them in its tooltip.
                var named = new C3Flex();
                named.AddToClassList("c3-match-rules-named");
                named.Add(name);
                string nations = string.Join(", ", Countries(Entries(first)).Select(text.Country).OrderBy(each => each, StringComparer.CurrentCulture));
                Label line = Text(nations, "c3-match-rules-nations");
                line.tooltip = nations;
                named.Add(line);
                cell.Add(named);
            }
            else cell.Add(name);
            // An upgrade's tooltip is its icon's and name's: between its boxes,
            // each with its own, the pointer finds none.
            icon.pickingMode = PickingMode.Position;
            tooltips.Add(hover.Bind(icon, TipOf(first.Tips, blocker)));
            tooltips.Add(hover.Bind(name, TipOf(first.Tips, blocker)));
            // What it applies to: up to four icons, else three and the rest's count.
            var targets = ShownTargetsOf(chain);
            int shown = targets.Count > ShownTargets ? ShownTargets - 1 : targets.Count;
            var strip = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Hairline };
            strip.AddToClassList("c3-match-rules-targets");
            foreach (var target in targets.Take(shown)) strip.Add(TargetIcon(target, "c3-match-rules-target"));
            if (targets.Count > shown)
            {
                // The count and the arrow open the line to every target, and close it.
                bool open = expanded.Contains(chain);
                void Toggle()
                {
                    if (!expanded.Remove(chain)) expanded.Add(chain);
                    ShowRows();
                }
                Label more = Text("+" + (targets.Count - shown).ToString(CultureInfo.CurrentCulture), "c3-match-rules-strip-label");
                more.RegisterCallback<ClickEvent>(_ => Toggle());
                strip.Add(more);
                var arrow = new C3ArtButton { name = "expand-targets", Art = open ? "unexpand" : "expand" };
                arrow.clicked += Toggle;
                strip.Add(arrow);
            }
            cell.Add(strip);
            // A single upgrade's box and a chain's first level's would repeat
            // its icon's and name's tooltip: they have none.
            if (chain.Levels.Length == 1) cell.Add(Box(Entries(first), banned, blocker, null));
            else
                for (int level = 0; level < chain.Levels.Length; level++)
                {
                    C3RestrictionLevel each = chain.Levels[level];
                    bool own = Banned(Entries(each));
                    string? reach = own ? null : Blocker(each);
                    bool off = own || reach != null;
                    var column = new C3Flex { Align = C3FlexAlign.Center };
                    column.AddToClassList("c3-match-rules-level");
                    Label value = Text(LevelText(chain, level), "c3-match-rules-level-value");
                    value.EnableInClassList("c3-match-rules-banned", off);
                    tooltips.Add(hover.Bind(value, TipOf(each.Tips, reach)));
                    column.Add(value);
                    column.Add(Box(Entries(each), off, reach, level > 0 ? each.Tips : null));
                    cell.Add(column);
                }
            return cell;
        }

        // Its own ban stays as it was; out of reach, the box says what blocks it.
        private VisualElement Box(List<C3ContentEntry> entries, bool banned, string? blocker,
            Dictionary<string, Func<C3TooltipContent>>? tips)
        {
            C3Checkbox box = AllowedBox(entries, banned, blocker != null);
            VisualElement shown = box;
            if (blocker != null)
            {
                shown = new VisualElement { name = "blocked" };
                shown.Add(box);
            }
            if (tips != null) tooltips.Add(hover.Bind(shown, TipOf(tips, blocker)));
            return shown;
        }

        // The picked nation's own tooltip, else the first's; out of reach,
        // with the ban that keeps it there.
        private Func<C3TooltipContent> TipOf(Dictionary<string, Func<C3TooltipContent>> tips, string? blocker = null)
        {
            Func<C3TooltipContent> tip = nation != null && tips.TryGetValue(nation, out var own) ? own : tips.Values.First();
            return blocker == null ? tip : () =>
            {
                C3TooltipContent shown = tip();
                return new C3TooltipContent(shown.Title, shown.Hotkey, shown.Costs, shown.Description, shown.Requirements,
                    text.Key("ui.match.restrictions.blocked", "Out of reach: %upgrade% is banned").Replace("%upgrade%", blocker),
                    shown.Notes);
            };
        }
    }
}
