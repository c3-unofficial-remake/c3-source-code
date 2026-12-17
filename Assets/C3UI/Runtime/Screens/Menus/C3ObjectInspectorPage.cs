// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // Starts: the editor's start points, by side, which are no world objects.
    public enum C3InspectedKind { Units, Buildings, Scenery, Deposits, Starts }

    // A state the Inspector edits: its value across the objects (null where
    // they differ), its slider's range (none: a number box alone), and
    // whether it reads as a percent; or, for an enum, its values' names,
    // picked from a list.
    public sealed class C3InspectedField
    {
        public C3InspectedField(C3ObjectStateField field, string key, string text, float? value, float? maximum, bool percent = false,
            IReadOnlyList<(string Key, string Text)>? choices = null)
        {
            Choices = choices;
            Field = field;
            Key = key;
            Text = text;
            Value = value;
            Maximum = maximum;
            Percent = percent;
        }

        public C3ObjectStateField Field { get; }
        public string Key { get; }
        public string Text { get; }
        public float? Value { get; }
        public float? Maximum { get; }
        public bool Percent { get; }
        public IReadOnlyList<(string Key, string Text)>? Choices { get; }
    }

    // The selected objects of one kind: how many, their owner's side (null
    // where they differ, empty where they have none), what they read, each
    // the same across them or Mixed, and the states they edit.
    public sealed class C3InspectedGroup
    {
        public const string Mixed = "—";

        public C3InspectedGroup(C3InspectedKind kind, IReadOnlyList<ulong> ids, string? owner,
            IReadOnlyList<(string Key, string Text, string Value)> readings, IReadOnlyList<C3InspectedField> fields,
            bool walls = false)
        {
            Walls = walls;
            Kind = kind;
            Ids = ids;
            Owner = owner;
            Readings = readings;
            Fields = fields;
        }

        public C3InspectedKind Kind { get; }
        public IReadOnlyList<ulong> Ids { get; }
        public string? Owner { get; }
        public IReadOnlyList<(string Key, string Text, string Value)> Readings { get; }
        public IReadOnlyList<C3InspectedField> Fields { get; }
        // Whether wall pieces are among them, which can become gates.
        public bool Walls { get; }
    }

    // The editor's Inspector window: a panel per kind of selected object
    // under the palettes' heading and rule, the count at its right, its rows
    // the Environment window's; a number edits in the stock box beside its
    // slider. Every edit
    // applies to all the kind's selected objects at once: the owner of units
    // and buildings, and each state on its slider. The panels are rebuilt
    // when the selection changes; new values go into the rows in place, so a
    // drag or an open list carries on. Under them, every component the
    // objects have, each under a header that shows or hides its fields.
    // A component on the selected objects: on how many of them, and each
    // field's value, the same across them or Mixed; a nested struct's
    // fields follow it one level deeper. A field with a path edits: in a
    // number box, or picked from its choices (a bool's, an enum's names).
    public sealed class C3InspectedComponent
    {
        public C3InspectedComponent(string name, int count, object? tag,
            IReadOnlyList<(string Field, string Value, int Depth, string? Path, IReadOnlyList<string>? Choices)> fields)
        {
            Name = name;
            Count = count;
            Tag = tag;
            Fields = fields;
        }

        public string Name { get; }
        public int Count { get; }
        // What the edits name the component by.
        public object? Tag { get; }
        public IReadOnlyList<(string Field, string Value, int Depth, string? Path, IReadOnlyList<string>? Choices)> Fields { get; }
    }

    public sealed class C3ObjectInspectorPage : VisualElement
    {
        private static readonly IReadOnlyDictionary<C3InspectedKind, (string Key, string Text)> Titles =
            new Dictionary<C3InspectedKind, (string Key, string Text)>
        {
            [C3InspectedKind.Units] = ("ui.cheats.inspector_units", "Units"),
            [C3InspectedKind.Buildings] = ("ui.cheats.inspector_buildings", "Buildings"),
            [C3InspectedKind.Scenery] = ("ui.cheats.inspector_scenery", "Scenery"),
            [C3InspectedKind.Deposits] = ("ui.cheats.inspector_deposits", "Deposits"),
            [C3InspectedKind.Starts] = ("ui.cheats.inspector_starts", "Starts")
        };

        private readonly IReadOnlyList<(string Id, string Name)> sides;
        private readonly List<Action<C3InspectedGroup>> updates = new();
        private string? shown;
        // The open components section's rows, and what they show.
        private VisualElement? components;
        private string? componentsShown;
        // The component types whose fields show, across selections; the rest
        // show their header only, which keeps a long list readable.
        private readonly HashSet<string> Expanded;
        // The states Play edits on the running server (C3UIHost.OpenInspector).
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] PlayEdits = { "hitpoints", "amount", "stage", "regrowths" };

        internal C3ObjectInspectorPage(IReadOnlyList<(string Id, string Name)> sides, C3Runtime.C3SessionEditor editor)
        {
            name = "cheats-inspector";
            this.sides = sides;
            Expanded = editor.ExpandedComponents;
        }

        // A kind's objects and the side picked for all of them.
        public event Action<C3InspectedGroup, string>? OwnerChanged;
        // A kind's objects and the value a state's slider moved to.
        public event Action<C3InspectedGroup, C3ObjectStateField, float>? StateChanged;
        // A kind's objects whose straight wall pieces become gates.
        public event Action<C3InspectedGroup>? GateRequested;
        // A component's field set for every selected object: its path and the text typed or picked.
        public event Action<C3InspectedComponent, string, string>? ComponentFieldChanged;

        // In Play only the states Play edits stay on; the rest only read.
        public bool Playing { get; set; }

        public void Show(IReadOnlyList<C3InspectedGroup> groups, IReadOnlyList<C3InspectedComponent>? read = null)
        {
            string structure = Playing + string.Join("|", groups.Select(group => group.Kind + ":" + group.Walls + string.Join(",", group.Ids) + ":" +
                string.Join(",", group.Readings.Select(reading => reading.Key)) + ":" +
                string.Join(",", group.Fields.Select(field => field.Field + "/" + field.Maximum))));
            // A new selection starts at the top; otherwise the row at the
            // viewport's top keeps its place while rows change around it.
            (string Key, float Offset)? top = structure == shown ? TopRow() : null;
            if (structure != shown)
            {
                shown = structure;
                Build(groups);
                if (Scroll is { } scroll) scroll.scrollOffset = Vector2.zero;
            }
            for (int index = 0; index < groups.Count; index++) updates[index](groups[index]);
            string text = read == null ? "" : string.Join("|", read.Select(component => component.Name + component.Count + ":" +
                string.Join(",", component.Fields.Select(field => field.Depth + field.Field + "=" + field.Value + field.Path))));
            // None read this time: the rows shown stay.
            if (read == null || components == null || text == componentsShown) return;
            componentsShown = text;
            components.Clear();
            int total = groups.Sum(group => group.Ids.Count);
            foreach (C3InspectedComponent component in read)
            {
                // The count only where some of the objects lack it.
                bool open = Expanded.Contains(component.Name);
                var toggle = new C3ArtButton { name = "inspector-component-toggle", Art = open ? "unexpand" : "expand" };
                C3Flex header = C3EnvironmentPage.Row(Literal(component.Name), Literal(component.Count == total
                    ? "" : component.Count.ToString(CultureInfo.InvariantCulture), reading: true), toggle);
                header.userData = component.Name;
                header.AddToClassList("inspector-component");
                var body = new VisualElement { name = "inspector-component-fields" };
                components.Add(header);
                components.Add(body);
                C3InspectedComponent shownComponent = component;
                if (open) Fields(body, shownComponent);
                toggle.clicked += () =>
                {
                    (string Key, float Offset)? kept = TopRow();
                    if (!Expanded.Remove(shownComponent.Name)) Expanded.Add(shownComponent.Name);
                    bool opened = Expanded.Contains(shownComponent.Name);
                    toggle.Art = opened ? "unexpand" : "expand";
                    body.Clear();
                    if (opened) Fields(body, shownComponent);
                    KeepTop(kept);
                };
            }
            KeepTop(top);
        }

        // A component's field rows; an editable one's value is its editor.
        private void Fields(VisualElement body, C3InspectedComponent component)
        {
            foreach ((string field, string value, int depth, string? path, IReadOnlyList<string>? choices) in component.Fields)
            {
                Label title = Literal(field);
                title.style.marginLeft = NestedIndent * depth;
                VisualElement shown = Literal(value, reading: true);
                if (path != null && !Playing)
                {
                    string at = path;
                    if (choices != null)
                    {
                        var labels = new Dictionary<string, (string? Key, string Text)> { [string.Empty] = (null, C3InspectedGroup.Mixed) };
                        foreach (string choice in choices) labels[choice] = (null, choice);
                        var select = new C3Select(string.Empty, choices.ToList()) { name = "inspector-component-choice", ChoiceLabels = labels };
                        select.SetValueWithoutNotify(value == C3InspectedGroup.Mixed ? string.Empty : value);
                        select.RegisterValueChangedCallback(evt =>
                        {
                            if (evt.newValue.Length != 0) ComponentFieldChanged?.Invoke(component, at, evt.newValue);
                        });
                        shown = select;
                    }
                    else
                    {
                        var number = new C3Input { name = "inspector-component-number" };
                        number.AddToClassList("c3-cheats-stock");
                        number.Q<TextField>().isDelayed = true;
                        number.SetValueWithoutNotify(value);
                        number.RegisterValueChangedCallback(evt => ComponentFieldChanged?.Invoke(component, at, evt.newValue));
                        shown = number;
                    }
                }
                C3Flex row = C3EnvironmentPage.Row(title, shown);
                row.userData = component.Name + (path ?? "#" + field + depth);
                row.AddToClassList("inspector-component-field");
                body.Add(row);
            }
        }

        private ScrollView? Scroll => GetFirstAncestorOfType<ScrollView>();

        // The first component row the viewport shows, and how far below its top it starts.
        private (string Key, float Offset)? TopRow()
        {
            if (Scroll is not { } scroll || components == null) return null;
            float top = scroll.contentViewport.worldBound.yMin;
            foreach (VisualElement row in components.Query(className: "c3-environment-row").ToList())
                if (row.userData is string key && row.worldBound.yMax > top) return (key, row.worldBound.yMin - top);
            return null;
        }

        // Once the rows are laid out again, scrolls the kept row back to its place.
        private void KeepTop((string Key, float Offset)? kept)
        {
            if (kept is not { } at || Scroll is not { } scroll) return;
            void Restore(GeometryChangedEvent _)
            {
                scroll.contentContainer.UnregisterCallback<GeometryChangedEvent>(Restore);
                VisualElement? row = components?.Query(className: "c3-environment-row").Where(each => each.userData as string == at.Key).First();
                if (row == null) return;
                float delta = row.worldBound.yMin - scroll.contentViewport.worldBound.yMin - at.Offset;
                scroll.scrollOffset += new Vector2(0, delta / Mathf.Max(.01f, scroll.contentContainer.worldTransform.lossyScale.y));
            }
            scroll.contentContainer.RegisterCallback<GeometryChangedEvent>(Restore);
            // Rows that kept their heights move nothing: no later change is this one's.
            scroll.schedule.Execute(() => scroll.contentContainer.UnregisterCallback<GeometryChangedEvent>(Restore)).ExecuteLater(100);
        }

        private const float NestedIndent = 12f;

        private static Label Literal(string text, bool reading = false)
        {
            Label label = reading ? C3EnvironmentPage.Reading("inspector-component-value") : new Label();
            label.enableRichText = false;
            C3UiText.Literal(label, text);
            return label;
        }

        private void Build(IReadOnlyList<C3InspectedGroup> groups)
        {
            Clear();
            updates.Clear();
            // Not a gapped flex, whose gaps would set the rules' margins.
            var column = new VisualElement { name = "inspector-column" };
            Add(column);
            if (groups.Count == 0)
                column.Add(new C3LocalizedLabel("ui.cheats.inspector_none", "Nothing is selected.")
                    { name = "inspector-none", pickingMode = PickingMode.Ignore });
            foreach (C3InspectedGroup built in groups)
            {
                // The latest values of this kind's objects, which the rows read.
                C3InspectedGroup group = built;
                var header = new C3Flex
                {
                    name = "inspector-" + group.Kind.ToString().ToLowerInvariant(), Direction = C3FlexDirection.Row,
                    Justify = C3FlexJustify.SpaceBetween
                };
                if (column.childCount != 0) header.AddToClassList("c3-custom-game-rule-group");
                (string key, string title) = Titles[group.Kind];
                var heading = new C3LocalizedLabel(key, title) { pickingMode = PickingMode.Ignore };
                var count = new Label(group.Ids.Count.ToString(CultureInfo.InvariantCulture)) { pickingMode = PickingMode.Ignore };
                heading.AddToClassList("c3-custom-game-rule-heading");
                heading.AddToClassList("c3-section-title");
                count.AddToClassList("c3-custom-game-rule-heading");
                count.AddToClassList("c3-section-title");
                header.Add(heading);
                header.Add(count);
                column.Add(header);
                column.Add(new C3Rule());
                var rows = new List<Action>();
                if (group.Kind is C3InspectedKind.Units or C3InspectedKind.Buildings or C3InspectedKind.Starts)
                {
                    C3Select owner = Owner(() => group);
                    column.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.inspector_owner", "Owner"), owner));
                    // Mixed or none shows the dash, which no choice is.
                    rows.Add(() => owner.SetValueWithoutNotify(group.Owner ?? string.Empty));
                }
                if (group.Walls && !Playing)
                {
                    var gate = new C3Button { name = "inspector-make-gate", Size = C3ButtonSize.Mini };
                    gate.SetCaptionKey("ui.cheats.inspector_make_gate", "Make gate");
                    gate.clicked += () => GateRequested?.Invoke(group);
                    column.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.inspector_gate", "Gate"), gate));
                }
                for (int index = 0; index < group.Readings.Count; index++)
                {
                    int at = index;
                    (string readingKey, string label, _) = group.Readings[at];
                    Label reading = C3EnvironmentPage.Reading("inspector-" + readingKey[(readingKey.LastIndexOf('_') + 1)..]);
                    column.Add(C3EnvironmentPage.Row(new C3LocalizedLabel(readingKey, label), reading));
                    rows.Add(() => reading.text = group.Readings[at].Value);
                }
                for (int index = 0; index < group.Fields.Count; index++)
                {
                    int at = index;
                    C3InspectedField field = group.Fields[at];
                    if (field.Choices != null)
                    {
                        // An enum picks by name, as the owner does; mixed reads the dash.
                        var labels = new Dictionary<string, (string? Key, string Text)> { [string.Empty] = (null, C3InspectedGroup.Mixed) };
                        for (int choice = 0; choice < field.Choices.Count; choice++)
                            labels[choice.ToString(CultureInfo.InvariantCulture)] = field.Choices[choice];
                        var select = new C3Select(string.Empty, labels.Keys.Where(choice => choice.Length != 0).ToList())
                            { name = "inspector-" + field.Field.ToString().ToLowerInvariant(), ChoiceLabels = labels };
                        select.RegisterValueChangedCallback(evt =>
                        {
                            if (evt.newValue.Length != 0)
                                StateChanged?.Invoke(group, group.Fields[at].Field, int.Parse(evt.newValue, CultureInfo.InvariantCulture));
                        });
                        column.Add(C3EnvironmentPage.Row(new C3LocalizedLabel(field.Key, field.Text), select));
                        rows.Add(() => select.SetValueWithoutNotify(group.Fields[at].Value is { } picked
                            ? ((int)picked).ToString(CultureInfo.InvariantCulture) : string.Empty));
                        continue;
                    }
                    // Without a range, a number box alone: a position or a turn.
                    C3Slider? slider = field.Maximum is { } maximum
                        ? new C3Slider(string.Empty, 0f, maximum) { name = "inspector-" + field.Field.ToString().ToLowerInvariant() }
                        : null;
                    string id = "inspector-" + field.Field.ToString().ToLowerInvariant() + "-value";
                    // A percent reads beside its slider; a number edits in a
                    // stock box, on Enter or when it loses focus.
                    Label? reading = field.Percent ? C3EnvironmentPage.Reading(id) : null;
                    C3Input? number = field.Percent ? null : new C3Input { name = id };
                    bool typing = false;
                    if (number != null)
                    {
                        number.AddToClassList("c3-cheats-stock");
                        number.Q<TextField>().isDelayed = true;
                        number.RegisterCallback<FocusInEvent>(_ => typing = true);
                        number.RegisterCallback<FocusOutEvent>(_ => typing = false);
                        number.RegisterValueChangedCallback(evt =>
                        {
                            if (float.TryParse(evt.newValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float typed))
                                StateChanged?.Invoke(group, group.Fields[at].Field,
                                    group.Fields[at].Maximum is { } most ? Mathf.Clamp(typed, 0f, most) : typed);
                        });
                    }
                    void Show(string text)
                    {
                        if (reading != null) reading.text = text;
                        else if (!typing) number!.SetValueWithoutNotify(text);
                    }
                    slider?.RegisterValueChangedCallback(evt =>
                    {
                        Show(Text(group.Fields[at], evt.newValue));
                        StateChanged?.Invoke(group, group.Fields[at].Field, evt.newValue);
                    });
                    VisualElement box = (VisualElement?)reading ?? number!;
                    column.Add(slider != null
                        ? C3EnvironmentPage.Row(new C3LocalizedLabel(field.Key, field.Text), slider, box)
                        : C3EnvironmentPage.Row(new C3LocalizedLabel(field.Key, field.Text), box));
                    rows.Add(() =>
                    {
                        // Not under the pointer: a drag keeps its own value.
                        if (panel?.GetCapturingElement(PointerId.mousePointerId) is VisualElement held &&
                            slider?.Contains(held) == true) return;
                        C3InspectedField now = group.Fields[at];
                        slider?.SetValueWithoutNotify(now.Value ?? 0f);
                        Show(now.Value is { } value ? Text(now, value) : C3InspectedGroup.Mixed);
                    });
                }
                updates.Add(next =>
                {
                    group = next;
                    foreach (Action row in rows) row();
                });
            }
            if (Playing)
                column.Query<VisualElement>().Where(editor => editor is C3Select or C3Slider or C3Input &&
                        !PlayEdits.Any(edit => editor.name.StartsWith("inspector-" + edit, StringComparison.Ordinal)))
                    .ForEach(editor => editor.SetEnabled(false));
            components = null;
            componentsShown = null;
            if (groups.Count == 0) return;
            var section = new C3LocalizedLabel("ui.cheats.inspector_components", "All components")
                { name = "inspector-components-heading", pickingMode = PickingMode.Ignore };
            section.AddToClassList("c3-custom-game-rule-heading");
            section.AddToClassList("c3-section-title");
            section.AddToClassList("c3-custom-game-rule-group");
            column.Add(section);
            column.Add(new C3Rule());
            components = new VisualElement { name = "inspector-components" };
            column.Add(components);
        }

        private static string Text(C3InspectedField field, float value) => field.Percent
            ? Mathf.RoundToInt(value * 100f).ToString(CultureInfo.InvariantCulture) + "%"
            : field.Maximum == null ? value.ToString("0.#", CultureInfo.InvariantCulture)
            : Mathf.RoundToInt(value).ToString(CultureInfo.InvariantCulture);

        private C3Select Owner(Func<C3InspectedGroup> group)
        {
            var labels = new Dictionary<string, (string? Key, string Text)> { [string.Empty] = (null, C3InspectedGroup.Mixed) };
            var choices = new List<string>();
            foreach ((string id, string side) in sides)
            {
                choices.Add(id);
                labels[id] = (null, side);
            }
            var owner = new C3Select(string.Empty, choices) { name = "inspector-owner", ChoiceLabels = labels };
            owner.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue.Length != 0) OwnerChanged?.Invoke(group(), evt.newValue);
            });
            return owner;
        }
    }
}
