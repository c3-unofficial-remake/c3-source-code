// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3UI.Assets;
using C3UI.Controls;
using C3UI.Controls.UnitControl;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using C3World;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The editor's research window (Players > Research): what a side has
    // researched at the start, by the buildings and units of a country that
    // offer it (the side's own at first), each in its unit-control panel as
    // the original lays it out (C3UnitControlGrid), one cell a chain of
    // levels. A click completes one level more, a right-click clears one;
    // nothing else is checked or brought along (C3WorldEditingClient.EditResearch).
    // A building's own research (a mine's level, a gate) is set on the
    // buildings of its kind selected in the editor.
    public sealed class C3ResearchPage : C3Flex
    {
        private const int Rows = C3UnitControlGrid.Rows;
        private const int SlotSize = 46;
        // The host selector is the panel's three rows high, as many columns
        // as its hosts take, at least enough for the footer beside the panel.
        private const int MinimumHostColumns = 3;
        // A chain with no level done yet.
        private const float NoneDoneIcon = 0.55f;
        // The HUD's mask over a command the side cannot use: research the
        // editor shows but never sets.
        private const float NotEditableMask = 0.75f;
        // No price in the editor is ever short.
        private static readonly C3PlayerResourceLedger Plenty = new()
        {
            Food = int.MaxValue, Wood = int.MaxValue, Stone = int.MaxValue,
            Gold = int.MaxValue, Iron = int.MaxValue, Coal = int.MaxValue
        };

        private readonly IReadOnlyList<WorldParticipant> sides;
        private readonly C3ResearchCatalog catalog;
        private readonly C3WorldCatalogs catalogs;
        private readonly C3UiAssetCatalog icons;
        private readonly C3UnitControlLocalization text;
        private readonly C3UiText uiText;
        private readonly C3Runtime.C3Process process;
        private readonly Func<PlayerSlotId, IReadOnlyList<C3ResearchId>> researched;
        // The country's hosts as HUD cells, three rows of as many columns as they take.
        private readonly C3Flex hosts = new() { name = "research-hosts", Direction = C3FlexDirection.Row, Wrap = true };
        private readonly VisualElement hostCells;
        private readonly List<IDisposable> hostBindings = new();
        private int selectedHost = -1;
        private readonly Label heading = new() { name = "research-heading" };
        private readonly C3Flex grid = new() { name = "research-grid", Direction = C3FlexDirection.Row, Wrap = true };
        private readonly VisualElement gridCells;
        private readonly Label count = new() { name = "research-count" };
        private readonly C3Tooltip tooltip = new();
        private readonly List<IDisposable> bindings = new();
        private (C3NationUnitId Id, bool Building)[] hostIds = Array.Empty<(C3NationUnitId, bool)>();
        // The selected host's panel stride (C3UnitControlGrid.Columns).
        private int columns = C3UnitControlGrid.MinimumColumns;
        // The editor's selection: each object's id, definition and own research level.
        private readonly Func<IReadOnlyList<(ulong Id, C3NationUnitId Definition, int Level)>> selection;
        private PlayerSlotId side;
        private string? country;

        internal C3ResearchPage(C3Runtime.C3Process process, C3UiText uiText, IReadOnlyList<WorldParticipant> sides, C3WorldCatalogs catalogs, C3UiAssetCatalog icons,
            C3UnitControlLocalization text, Func<PlayerSlotId, IReadOnlyList<C3ResearchId>> researched,
            Func<IReadOnlyList<(ulong Id, C3NationUnitId Definition, int Level)>> selection, PlayerSlotId side)
        {
            this.process = process;
            this.uiText = uiText;
            name = "research-page";
            this.sides = sides;
            this.catalogs = catalogs;
            catalog = catalogs.Research;
            this.icons = icons;
            this.text = text;
            this.researched = researched;
            this.selection = selection;

            // Its skins one under another below the window's header, metal between them.
            var top = new C3Skin();
            var choice = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset,
                Padding = new C3Insets(C3Space.Tight, C3Space.Inset) };
            choice.Add(FieldLabel("ui.editor.research_player", "Player"));
            List<string> slots = sides.Select(item => Slot(item.SlotId)).ToList();
            Player = new C3Select(string.Empty, slots)
            {
                name = "research-player", TranslateChoices = false,
                ChoiceLabels = sides.ToDictionary(item => Slot(item.SlotId), item => ((string?)null, item.DisplayName)),
                ChoiceFlag = slot => sides.FirstOrDefault(item => Slot(item.SlotId) == slot) is { } participant
                    ? C3PlayerColors.FlagOf(process, participant.Color) : null,
                style = { flexGrow = 1, flexBasis = 0 }
            };
            Player.RegisterValueChangedCallback(evt =>
            {
                if (sides.FirstOrDefault(item => Slot(item.SlotId) == evt.newValue) is { } participant) Show(participant.SlotId);
            });
            choice.Add(Player);
            choice.Add(FieldLabel("ui.editor.research_country", "Country"));
            List<string> countries = catalog.Definitions.Where(C3EconomyRules.Grantable)
                .Select(research => research.Id.NationSid.ToString()).Distinct().OrderBy(uiText.Country).ToList();
            Country = new C3Select(string.Empty, countries)
            {
                name = "research-country", TranslateChoices = false,
                ChoiceLabels = countries.ToDictionary(sid => sid, sid => ((string?)null, uiText.Country(sid))),
                style = { flexGrow = 1, flexBasis = 0 }
            };
            Country.RegisterValueChangedCallback(evt =>
            {
                country = evt.newValue;
                Show(this.side);
            });
            choice.Add(Country);
            top.Add(choice);
            Add(top);
            Add(new C3Rule());

            // The hosts beside the selected one's grid, each as tall as the other.
            var middle = new C3Flex { Direction = C3FlexDirection.Row };
            hostCells = Cells(MinimumHostColumns, hosts);
            middle.Add(hostCells);
            middle.Add(new C3Rule { Orientation = C3RuleOrientation.Vertical });
            gridCells = Cells(columns, grid);
            gridCells.name = "research-grid-cells";
            gridCells.style.alignSelf = UnityEngine.UIElements.Align.FlexStart;
            // A panel smaller than the hosts' rows sits on leather, top left.
            var panel = new C3Skin { style = { flexGrow = 1 } };
            panel.Add(gridCells);
            middle.Add(panel);
            Add(middle);
            Add(new C3Rule());

            var footer = new C3Skin();
            var bottom = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center,
                Gap = C3Space.Inset, Padding = new C3Insets(C3Space.Tight, C3Space.Inset) };
            bottom.Add(count);
            bottom.Add(new VisualElement { style = { flexGrow = 1 } });
            ClearCountry = new C3Button { name = "research-clear-country", Size = C3ButtonSize.Mini };
            ClearCountry.SetCaptionKey("ui.editor.research_clear_country", "Clear country");
            ClearCountry.clicked += () =>
            {
                C3ResearchId[] done = researched(this.side).Where(id => id.NationSid.ToString() == country).ToArray();
                if (done.Length > 0) Toggled?.Invoke(this.side, done, false);
            };
            bottom.Add(ClearCountry);
            Clear = new C3Button { name = "research-clear", Size = C3ButtonSize.Mini };
            Clear.SetCaptionKey("ui.editor.research_clear", "Clear all");
            Clear.clicked += () =>
            {
                IReadOnlyList<C3ResearchId> done = researched(this.side);
                if (done.Count > 0) Toggled?.Invoke(this.side, done.ToArray(), false);
            };
            bottom.Add(Clear);
            footer.Add(bottom);
            Add(footer);
            Show(side);
        }

        public C3Select Player { get; }
        public C3Select Country { get; }
        public new C3Button Clear { get; }
        public C3Button ClearCountry { get; }
        // The selected host's count, which the window's header shows.
        internal Label Heading => heading;
        public PlayerSlotId Shown => side;
        // A side's research to complete (true) or clear (false), as clicked.
        public event Action<PlayerSlotId, IReadOnlyCollection<C3ResearchId>, bool>? Toggled;
        // Selected buildings' own research level to set (C3EconomyRules.HostLevels).
        public event Action<IReadOnlyCollection<ulong>, int>? HostLevelSet;
        // Selected wall pieces to make gates.
        public event Action<IReadOnlyCollection<ulong>>? GateRequested;

        // The editor's selection changed: a selection of one kind of building
        // with research of its own shows that building, in its country.
        public void SelectionChanged()
        {
            C3NationUnitId[] kinds = selection().Select(item => item.Definition).Distinct()
                .Where(kind => catalog.Menu(kind).Any(id => catalog.TryGet(id, out C3Research? research) &&
                    research.Scope == C3ResearchScope.Host)).ToArray();
            if (kinds.Length == 1)
            {
                if (kinds[0].NationSid.ToString() != country)
                {
                    country = kinds[0].NationSid.ToString();
                    Show(side);
                }
                int index = Array.FindIndex(hostIds, host => host.Id.Equals(kinds[0]));
                if (index >= 0)
                {
                    SelectHost(index);
                    return;
                }
            }
            if (selectedHost >= 0 && selectedHost < hostIds.Length) SelectHost(selectedHost);
        }

        private static Label FieldLabel(string key, string fallback)
        {
            var label = new C3LocalizedLabel(key, fallback);
            label.AddToClassList("c3-field-label");
            return label;
        }

        private static string Slot(PlayerSlotId slot) => slot.Value.ToString(CultureInfo.InvariantCulture);

        // The side's research by the country's hosts and the selected one's
        // panel; another side starts at its own country; after an edit, the
        // same host again.
        public void Show(PlayerSlotId shown)
        {
            WorldParticipant? participant = sides.FirstOrDefault(item => item.SlotId == shown);
            int keep = shown == side && country != null ? selectedHost : -1;
            if (shown != side || country == null) country = participant?.CountrySid ?? string.Empty;
            side = shown;
            Player.SetValueWithoutNotify(Slot(shown));
            Country.SetValueWithoutNotify(country);
            HashSet<C3ResearchId> done = new(researched(shown));
            var editable = catalog.Definitions.Where(research => research.Id.NationSid.ToString() == country &&
                C3EconomyRules.Grantable(research)).Select(research => research.Id).ToHashSet();
            count.text = uiText.Key("ui.editor.research_count", "Researched: %count% of %total%")
                .Replace("%count%", done.Count(editable.Contains).ToString(CultureInfo.InvariantCulture))
                .Replace("%total%", editable.Count.ToString(CultureInfo.InvariantCulture));
            var offered = new List<(C3NationUnitId Id, bool Building, int Done)>();
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                var unit = catalogs.NationUnits.DefinitionAt(index);
                if (unit.Id.NationSid.ToString() != country || catalog.Menu(unit.Id).Count == 0) continue;
                offered.Add((unit.Id, unit.Definition.Building, catalog.Menu(unit.Id).Count(done.Contains)));
            }
            hostIds = offered.Select(item => (item.Id, item.Building)).ToArray();
            foreach (IDisposable binding in hostBindings) binding.Dispose();
            hostBindings.Clear();
            hosts.Clear();
            int hostColumns = Math.Max(MinimumHostColumns, (offered.Count + Rows - 1) / Rows);
            hosts.style.width = hostColumns * SlotSize;
            hostCells.style.width = hostColumns * SlotSize;
            for (int index = 0; index < offered.Count; index++)
            {
                (C3NationUnitId id, bool building, int doneCount) = offered[index];
                string name = text.UnitName(id.ObjectSid.ToString());
                var slot = new C3CommandSlot
                {
                    name = "research-host-" + id.ObjectSid,
                    focusable = false,
                    Source = icons.ResolveObjectIcon(id.ObjectSid.ToString(), building),
                    Count = doneCount > 0 ? doneCount.ToString(CultureInfo.InvariantCulture) : string.Empty
                };
                int at = index;
                slot.clicked += () => SelectHost(at);
                hostBindings.Add(tooltip.Bind(slot, () => C3TooltipContent.Text(name)));
                hosts.Add(slot);
            }
            if (hostIds.Length == 0)
            {
                heading.text = string.Empty;
                tooltip.Hide();
                grid.Clear();
                return;
            }
            SelectHost(Math.Clamp(keep < 0 ? 0 : keep, 0, hostIds.Length - 1));
        }

        public void SelectHost(int index)
        {
            selectedHost = index;
            for (int cell = 0; cell < hosts.childCount; cell++) ((C3CommandSlot)hosts[cell]).Selected = cell == index;
            C3NationUnitId host = hostIds[index].Id;
            // Its panel's stride; the grid shows the cells it uses (ShowCells).
            columns = C3UnitControlGrid.Columns(catalog, host);
            HashSet<C3ResearchId> done = new(researched(side));
            C3Research[] menu = catalog.Menu(host).Select(id => catalog.TryGet(id, out C3Research? research) ? research : null)
                .OfType<C3Research>().ToArray();
            C3Research[] editable = menu.Where(C3EconomyRules.Grantable).ToArray();
            // The side's research done, and the selected buildings' own levels.
            IReadOnlyList<C3Research> levels = C3EconomyRules.HostLevels(catalog, host);
            int[] selectedLevels = selection().Where(item => item.Definition.Equals(host)).Select(item => item.Level).ToArray();
            int doneCount = editable.Count(research => done.Contains(research.Id)) + (selectedLevels.Length > 0 ? selectedLevels.Min() : 0);
            heading.text = text.UnitName(host.ObjectSid.ToString()) + ": " +
                uiText.Key("ui.editor.research_host_count", "%count% of %total%")
                    .Replace("%count%", doneCount.ToString(CultureInfo.InvariantCulture))
                    .Replace("%total%", (editable.Length + levels.Count).ToString(CultureInfo.InvariantCulture));
            ShowCells(host, menu, done);
        }

        // The HUD's command cells to the content's edges: its unit panel's
        // background, whose cells start 11px and 1px in (C3UnitControl.uxml).
        private static VisualElement Cells(int columns, VisualElement content)
        {
            var cells = new VisualElement
                { style = { width = columns * SlotSize, minHeight = Rows * SlotSize, flexShrink = 0, overflow = Overflow.Hidden } };
            cells.Add(new C3Image
            {
                Source = "hud-material://unitpanel.rightbackground", HorizontalMode = C3ImageMode.Tile,
                VerticalMode = C3ImageMode.Tile, BackgroundSize = C3BackgroundSize.Native, pickingMode = PickingMode.Ignore,
                style = { position = Position.Absolute, left = -11, top = -1, right = 0, bottom = 0 }
            });
            cells.Add(content);
            return cells;
        }

        // The host's panel as the HUD lays it out (C3UnitControlGrid): what
        // it trains at its slots, and each chain of research levels sharing
        // a cell there, moved on to a free cell where production holds it.
        private void ShowCells(C3NationUnitId host, IReadOnlyList<C3Research> menu, HashSet<C3ResearchId> done)
        {
            tooltip.Hide();
            foreach (IDisposable binding in bindings) binding.Dispose();
            bindings.Clear();
            grid.Clear();
            // The HUD's placement (C3SelectionUiSystem): production first, then
            // research, a port's fleet repair taking its cell from what was there.
            var cells = new object?[Rows * columns];
            int Reserve(int preferred, bool keeps = false)
            {
                int free = C3UnitControlGrid.FreeCell(preferred, columns, cells.Length, cell => cells[cell] != null);
                if (free < 0 || free == preferred || !keeps) return free;
                cells[free] = cells[preferred];
                cells[preferred] = null;
                return preferred;
            }
            IReadOnlyList<C3ProductionOption> trained = catalogs.Production.TryGetMenu(host, out IReadOnlyList<C3ProductionOption>? options)
                ? options : Array.Empty<C3ProductionOption>();
            foreach (C3ProductionOption option in trained)
                if (option.HudSlot >= 0 && Reserve(C3UnitControlGrid.ProductionCell(option.HudSlot, columns)) is var cell and >= 0)
                    cells[cell] = option;
            bool port = catalogs.NationUnits.TryGet(host, out C3NationUnit definition) && definition.Definition.Usage == C3ObjectUsage.Port;
            foreach (var chain in menu.Where(research => research.Row is >= 0 and < Rows)
                         .GroupBy(research => C3UnitControlGrid.ResearchCell(research, columns, port)))
                if (Reserve(chain.Key, chain.Any(research => C3UnitControlGrid.KeepsCell(research, port))) is var cell and >= 0)
                    cells[cell] = chain.OrderBy(research => research.Level).ToArray();
            // The panel's three rows, as wide as the columns it uses; the
            // skin behind it fills the rest.
            int usedColumns = 1, usedRows = Rows;
            for (int cell = 0; cell < cells.Length; cell++)
                if (cells[cell] != null) usedColumns = Math.Max(usedColumns, cell % columns + 1);
            grid.style.width = usedColumns * SlotSize;
            gridCells.style.width = usedColumns * SlotSize;
            gridCells.style.height = usedRows * SlotSize;
            gridCells.style.minHeight = usedRows * SlotSize;
            var units = trained.Select(option => option.Product).ToHashSet();
            IReadOnlyList<C3Research> levels = C3EconomyRules.HostLevels(catalog, host);
            var selected = selection().Where(item => item.Definition.Equals(host)).ToArray();
            for (int row = 0; row < usedRows; row++)
            for (int column = 0; column < usedColumns; column++)
            {
                object? item = cells[row * columns + column];
                if (item is C3ProductionOption option)
                {
                    // The HUD's production tooltip: name, price, time, description.
                    string sid = option.Product.ObjectSid.ToString();
                    int farmCapacity = catalogs.NationUnits.TryGet(option.Product, out C3NationUnit product)
                        ? product.Definition.FarmCapacity : 0;
                    var portrait = new C3CommandSlot
                    {
                        name = "research-unit-" + sid,
                        focusable = false,
                        Source = "hud-material://icons.unit." + sid
                    };
                    bindings.Add(tooltip.Bind(portrait, () => UnitControlTooltips.Production(uiText, new C3TooltipName(text.UnitName(sid)),
                        option.Costs, Plenty, UnitControlTooltips.UnitTime(option.DurationSeconds),
                        text.TooltipDescription(sid, farmCapacity))));
                    grid.Add(portrait);
                }
                else if (item is C3Research[] chain)
                {
                    // A cell's research the side can set is its chain; one that
                    // acts once beside it (a ship's heal after its unlock) is not.
                    C3Research[] settable = chain.Where(C3EconomyRules.Grantable).ToArray();
                    grid.Add(settable.Length > 0 ? Chain(settable, units, done) : HostChain(chain, levels, selected));
                }
                else grid.Add(new VisualElement { style = { width = SlotSize, height = SlotSize } });
            }
        }

        // A chain's cell: its next level's icon, its levels done of all, framed
        // once all are done.
        private C3CommandSlot Chain(C3Research[] chain, HashSet<C3NationUnitId> units, HashSet<C3ResearchId> done)
        {
            int doneCount = chain.Count(research => done.Contains(research.Id));
            C3Research next = chain.FirstOrDefault(research => !done.Contains(research.Id)) ?? chain[^1];
            C3CommandSlot slot = Cell(chain, next, doneCount, editable: true);
            slot.PrimaryClicked += (_, _) =>
            {
                C3Research? more = chain.FirstOrDefault(research => !researched(side).Contains(research.Id));
                if (more != null) Toggled?.Invoke(side, new[] { more.Id }, true);
            };
            slot.SecondaryClicked += (_, _) =>
            {
                C3Research? less = chain.LastOrDefault(research => researched(side).Contains(research.Id));
                if (less != null) Toggled?.Invoke(side, new[] { less.Id }, false);
            };
            C3NationUnitId[] forUnits = Targets(next).Where(units.Contains).ToArray();
            string unitName = forUnits.Length > 0 ? text.UnitName(forUnits[0].ObjectSid.ToString()) : string.Empty;
            Tooltip(slot, next, unitName, LevelsDone(doneCount, chain.Length));
            return slot;
        }

        // A building's own research: set on the selected buildings of its
        // kind, a level for all of them at once from the lowest's; a gate
        // makes each selected piece one. Without such a selection, or for
        // research that acts once (heals, the balloon), masked.
        private C3CommandSlot HostChain(C3Research[] chain, IReadOnlyList<C3Research> levels,
            IReadOnlyList<(ulong Id, C3NationUnitId Definition, int Level)> selected)
        {
            ulong[] ids = selected.Select(item => item.Id).ToArray();
            bool laddered = chain.All(research => levels.Contains(research));
            bool gate = chain.All(research => research.Effect is C3ResearchEffect.BuildGate);
            bool editable = ids.Length > 0 && (laddered || gate);
            int level = selected.Count > 0 ? selected.Min(item => item.Level) : 0;
            int doneCount = laddered ? chain.Count(research => IndexOf(levels, research) < level) : 0;
            C3Research next = laddered ? chain.FirstOrDefault(research => IndexOf(levels, research) >= level) ?? chain[^1] : chain[0];
            C3CommandSlot slot = Cell(chain, next, doneCount, editable);
            if (editable && laddered)
            {
                slot.PrimaryClicked += (_, _) => { if (level < levels.Count) HostLevelSet?.Invoke(ids, level + 1); };
                slot.SecondaryClicked += (_, _) => { if (level > 0) HostLevelSet?.Invoke(ids, level - 1); };
            }
            else if (editable) slot.PrimaryClicked += (_, _) => GateRequested?.Invoke(ids);
            string line = editable ? laddered ? LevelsDone(doneCount, chain.Length)
                    : uiText.Key("ui.editor.research_gate", "A click makes each selected piece a gate.")
                : laddered || gate ? uiText.Key("ui.editor.research_select_host", "Select one or more of these buildings to set it.")
                : uiText.Key("ui.editor.research_not_editable", "Not set here: it acts once, when researched.");
            Tooltip(slot, next, string.Empty, line);
            return slot;
        }

        private static int IndexOf(IReadOnlyList<C3Research> levels, C3Research research)
        {
            for (int index = 0; index < levels.Count; index++)
                if (levels[index].Id.Equals(research.Id)) return index;
            return -1;
        }

        private string LevelsDone(int done, int total) =>
            uiText.Key("ui.editor.research_levels", "Levels done: %count% of %total%")
                .Replace("%count%", done.ToString(CultureInfo.InvariantCulture))
                .Replace("%total%", total.ToString(CultureInfo.InvariantCulture));

        // A chain's cell: its next level's icon and its levels done of all,
        // framed once all are done, masked where the editor cannot set it.
        private C3CommandSlot Cell(C3Research[] chain, C3Research next, int doneCount, bool editable)
        {
            var slot = new C3CommandSlot
            {
                name = "research-" + chain[0].Id.ResearchSid,
                focusable = false,
                Source = icons.ResolveResearchIcon(next.Id.ResearchSid.ToString()),
                Badge = doneCount.ToString(CultureInfo.InvariantCulture) + "/" + chain.Length.ToString(CultureInfo.InvariantCulture),
                Selected = doneCount == chain.Length,
                IconOpacity = doneCount == 0 ? NoneDoneIcon : 1f,
                MaskOpacity = editable ? 0f : NotEditableMask
            };
            slot.AddToClassList("c3-research-chain");
            return slot;
        }

        // Its tooltip as the HUD's command cells have theirs (UnitControlPresenter).
        private void Tooltip(C3CommandSlot slot, C3Research next, string unitName, string line)
        {
            string sid = next.Id.ResearchSid.ToString();
            C3TooltipContent Content()
            {
                C3TooltipName title = text.ResearchTitle(next);
                if (unitName.Length > 0) title = new C3TooltipName(unitName + ": " + title.Text, title.Qualifier);
                string description = text.TooltipDescription(sid);
                return UnitControlTooltips.Production(uiText, title, next.Costs, Plenty, string.Empty,
                    description.Length > 0 ? line + "\n" + description : line);
            }
            bindings.Add(tooltip.Bind(slot, Content));
        }

        private static IReadOnlyList<C3NationUnitId> Targets(C3Research research) => research.Effect switch
        {
            C3ResearchEffect.LifePercent life => life.TargetDefinitions,
            C3ResearchEffect.Shield shield => shield.TargetDefinitions,
            C3ResearchEffect.Healing healing => healing.TargetDefinitions,
            C3ResearchEffect.DefinitionStats stats => stats.TargetDefinitions,
            _ => Array.Empty<C3NationUnitId>()
        };
    }
}
