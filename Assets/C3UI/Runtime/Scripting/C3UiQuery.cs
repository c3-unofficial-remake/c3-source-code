// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using C3UI.Controls;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Scripting
{
    // Finds and drives a session's interface as a script or a test does,
    // by what the player sees: element names and the controls' roles and
    // shown names are the contract, never what C# draws inside them. Each action goes through the path the player's own
    // input takes and only where the player could take it: a hidden,
    // disabled or covered control refuses, saying why.
    public sealed class C3UiQuery
    {
        private readonly Func<IEnumerable<VisualElement>> roots;

        // root: one panel's whole tree, so a popup over its frame is found too.
        public C3UiQuery(Func<VisualElement?> root) : this(() => root() is { } tree ? new[] { tree } : Array.Empty<VisualElement>())
        {
        }

        // roots: every panel's tree, the one drawn over the others first.
        public C3UiQuery(Func<IEnumerable<VisualElement>> roots)
        {
            this.roots = roots;
        }

        // The element a selector names, or null. Its steps,
        // split by "/", each lie under the last: "x" the first element named
        // x, ".x" the first of class x, "#n" the n-th child from 0, ".." the
        // parent, and "role[name]" the first shown control of that role whose
        // shown name is name. A selector, "@" and data ends at the first
        // element under it that carries that data (a "@" or "\" in the data
        // goes behind a "\").
        public VisualElement? Find(string selector)
        {
            if (selector.Length == 0) return null;
            int at = DataMark(selector);
            if (at < 0) return Path(selector);
            string data = Unescape(selector[(at + 1)..]);
            IEnumerable<VisualElement> from = at == 0 ? roots() : Find(selector[..at]) is { } found ? new[] { found } : Array.Empty<VisualElement>();
            foreach (VisualElement scope in from)
                if (scope.Query<VisualElement>().Where(each => each != scope && Data(each) == data).First() is { } carrying)
                    return carrying;
            return null;
        }

        // The selector of the first element that carries data, under within or anywhere.
        public static string DataSelector(string data, string? within) => (within ?? string.Empty) + "@" + Escape(data);

        public VisualElement? Named(string name) => Path(name);

        // The first element under the named one that carries this data.
        public VisualElement? WithData(string name, string data) => Find(DataSelector(data, name));

        // Ids repeat (the main menu's Addons button and the Addons window), so
        // each step tries every element it names: the first whole path that
        // ends on a shown element wins, else the first that ends at all.
        private VisualElement? Path(string path)
        {
            string[] steps = Steps(path);
            VisualElement? hidden = null;
            foreach (VisualElement root in roots())
                foreach (VisualElement found in Walk(root, steps, 0))
                {
                    if (Shown(found)) return found;
                    hidden ??= found;
                }
            return hidden;
        }

        private static IEnumerable<VisualElement> Walk(VisualElement at, string[] steps, int index)
        {
            if (index == steps.Length)
            {
                yield return at;
                yield break;
            }
            foreach (VisualElement next in Step(at, steps[index]))
                foreach (VisualElement found in Walk(next, steps, index + 1))
                    yield return found;
        }

        private static IEnumerable<VisualElement> Step(VisualElement from, string step)
        {
            if (step == "..")
            {
                if (from.hierarchy.parent is { } parent) yield return parent;
            }
            else if (step.StartsWith('#') && int.TryParse(step[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int child))
            {
                if (child < from.childCount) yield return from[child];
            }
            else if (step.StartsWith('.'))
            {
                foreach (VisualElement each in from.Query<VisualElement>(className: step[1..]).ToList())
                    if (each != from) yield return each;
            }
            else if (RoleStep(step) is { } wanted)
            {
                foreach (VisualElement each in from.Query<VisualElement>().ToList())
                    if (each != from && Role(each) == wanted.Role && Shown(each) && Matches(each, wanted.Name)) yield return each;
            }
            else
            {
                foreach (VisualElement each in from.Query<VisualElement>(step).ToList())
                    if (each != from) yield return each;
            }
        }

        // A selector that finds this element again and no other: its id where
        // that is enough, else its role and name, else the nearest ancestor
        // that does (or the panel's tree) and the child indices down from it;
        // null where none does.
        public string? SelectorOf(VisualElement element)
        {
            if (!string.IsNullOrEmpty(element.name) && Find(element.name) == element) return element.name;
            if (Role(element) is { } role && Name(element) is { } name && !name.Contains('/') && !name.Contains('@') &&
                !name.Contains(']') && Find($"{role}[{name}]") == element) return $"{role}[{name}]";
            var indices = new List<string>();
            for (VisualElement at = element; at.parent is { } parent; at = parent)
            {
                int index = parent.IndexOf(at);
                if (index < 0) return null;
                indices.Insert(0, "#" + index.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(parent.name) && Find(parent.name) == parent)
                {
                    string selector = parent.name + "/" + string.Join("/", indices);
                    return Find(selector) == element ? selector : null;
                }
                // A panel's whole tree: the indices from it, where no other panel's lead elsewhere first.
                if (parent.parent == null)
                {
                    string fromRoot = string.Join("/", indices);
                    return Find(fromRoot) == element ? fromRoot : null;
                }
            }
            return null;
        }

        // A path's steps: a "/" inside a role step's brackets is its name's.
        private static string[] Steps(string path)
        {
            var steps = new List<string>();
            int start = 0, depth = 0;
            for (int index = 0; index < path.Length; index++)
            {
                if (path[index] == '[') depth++;
                else if (path[index] == ']' && depth > 0) depth--;
                else if (path[index] == '/' && depth == 0)
                {
                    steps.Add(path[start..index]);
                    start = index + 1;
                }
            }
            steps.Add(path[start..]);
            return steps.ToArray();
        }

        private static (string Role, string Name)? RoleStep(string step)
        {
            int open = step.IndexOf('[');
            if (open <= 0 || !step.EndsWith(']')) return null;
            string role = step[..open];
            return Roles.Contains(role) ? (role, step[(open + 1)..^1]) : null;
        }

        // The last "@" no "\" escapes: what lies before it may be a selector with data too.
        private static int DataMark(string selector)
        {
            for (int index = selector.Length - 1; index >= 0; index--)
            {
                if (selector[index] != '@') continue;
                int escapes = 0;
                while (index - escapes > 0 && selector[index - escapes - 1] == '\\') escapes++;
                if (escapes % 2 == 0) return index;
            }
            return -1;
        }

        private static string Escape(string data) => data.Replace("\\", "\\\\").Replace("@", "\\@");

        private static string Unescape(string data)
        {
            var text = new StringBuilder(data.Length);
            for (int index = 0; index < data.Length; index++)
                if (data[index] != '\\' || index + 1 == data.Length) text.Append(data[index]);
                else text.Append(data[++index]);
            return text.ToString();
        }

        // The roles a control plays, as a selector's role step names them.
        public static readonly IReadOnlyCollection<string> Roles = new HashSet<string>
        {
            "button", "checkbox", "select", "option", "slider", "field", "table", "list", "row", "cell", "scroll", "label"
        };

        // What the player sees the element as, or null for a part of a
        // control (a select's trigger, an input's text box) or a plain box.
        public static string? Role(VisualElement element)
        {
            if (C3UiCells.Takes(element)) return "cell";
            if (element.parent is C3SelectableList list && !element.ClassListContains("c3-selectable-list-heading") && list.Selectable)
                return "row";
            switch (element)
            {
                case Toggle: return "checkbox";
                case C3Select or DropdownField: return "select";
                case BaseSlider<float> or BaseSlider<int>: return InsideControl(element) ? null : "slider";
                case C3Input: return "field";
                case TextField: return InsideControl(element) ? null : "field";
                case C3Table: return "table";
                case C3SelectableList when element.parent is not C3Table && element.GetFirstAncestorOfType<C3Table>()?.Rows != element: return "list";
                case Scroller: return null;
                case ScrollView: return "scroll";
                case Button when element.ClassListContains("c3-select-option"): return "option";
                case Button: return InsideControl(element) ? null : "button";
                case Label: return InsideControl(element) ? null : "label";
                default: return null;
            }
        }

        // Inside a control that answers for it (a select's trigger, an
        // input's text box, a button's caption).
        private static bool InsideControl(VisualElement element)
        {
            for (VisualElement? at = element.parent; at != null; at = at.parent)
                if (at is Button or Toggle or C3Select or DropdownField or C3Input or TextField or BaseSlider<float> or BaseSlider<int> or Scroller)
                    return true;
            return false;
        }

        // The name the player reads it by: its own text or label, else the
        // label beside it in its row, else its tooltip; null for none.
        public static string? Name(VisualElement element)
        {
            string? own = element switch
            {
                Button button when button.ClassListContains("c3-select-option") => button.Q<Label>("label")?.text,
                C3Button button => Text(button.Caption) ?? FirstLabel(button),
                Button button => Text(button.text) ?? FirstLabel(button),
                Toggle toggle => Text(toggle.label) ?? Text(toggle.text),
                C3Input input => Text(input.label),
                BaseField<string> field => Text(field.label),
                BaseField<float> field => Text(field.label),
                BaseField<int> field => Text(field.label),
                Label label => Text(label.text),
                _ when element.parent is C3SelectableList => FirstLabel(element),
                _ => null
            };
            return own ?? (element is Label ? null : Beside(element)) ?? Text(element.tooltip);
        }

        private static string? Text(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

        private static string? FirstLabel(VisualElement element) =>
            element.Query<Label>().Where(label => !string.IsNullOrWhiteSpace(label.text)).First()?.text.Trim();

        // The label that names a control in a settings or rules row: the
        // nearest one before it among its own and its parents' siblings.
        private static string? Beside(VisualElement element)
        {
            if (element is not (Toggle or C3Select or DropdownField or C3Input or TextField or BaseSlider<float> or BaseSlider<int>))
                return null;
            VisualElement child = element;
            for (int depth = 0; depth < 2 && child.parent is { } parent; depth++, child = parent)
                for (int index = parent.IndexOf(child) - 1; index >= 0; index--)
                {
                    VisualElement before = parent[index];
                    if (Role(before) is not (null or "label")) return null;
                    if (before is Label { text: { Length: > 0 } text }) return Text(text);
                    if (before.Query<Label>().Where(label => !string.IsNullOrWhiteSpace(label.text)).Last() is { } inside)
                        return Text(inside.text);
                }
            return null;
        }

        // Whether name names the element: its shown name, any text a row
        // shows, or what an option or cell carries, ignoring case.
        public static bool Matches(VisualElement element, string name)
        {
            string wanted = name.Trim();
            if (Same(Name(element), wanted) || Same(Data(element), wanted)) return true;
            return Role(element) == "row" && element.Query<Label>().Where(label => Same(label.text, wanted)).First() != null;
        }

        private static bool Same(string? text, string wanted) =>
            text != null && string.Equals(text.Trim(), wanted, StringComparison.OrdinalIgnoreCase);

        // What it carries and never shows: a cell's command, an option's choice.
        public static string? Data(VisualElement element) =>
            C3UiData.Of(element) ?? (element is Button { userData: string choice } && element.ClassListContains("c3-select-option") ? choice : null);

        // The text it shows (an input's value, a select's choice); null where there is none.
        public static string? Text(VisualElement? named) => named switch
        {
            Label label => label.text,
            C3Input input => input.value,
            TextField field => field.value,
            C3Select select => select.Q<Label>("value")?.text,
            { } element => element.Q<Label>()?.text,
            null => null
        };

        public bool Shown(string name) => Shown(Find(name));

        // Whether it shows: on a panel, and neither it nor what holds it hidden.
        public static bool Shown(VisualElement? named)
        {
            if (named is not { panel: not null } element) return false;
            for (VisualElement? at = element; at != null; at = at.hierarchy.parent)
                if (at.resolvedStyle.display == DisplayStyle.None || at.resolvedStyle.visibility == Visibility.Hidden) return false;
            return true;
        }

        public static Rect? Bounds(VisualElement? named) =>
            named is not { panel: not null } element || float.IsNaN(element.worldBound.width) ? null : element.worldBound;

        // Why the player could not press it now, null when they could: it
        // must show, take input, and be what the pointer meets at its middle,
        // not something over it or scrolled out of its view.
        public static string? Unreachable(VisualElement? element, string selector)
        {
            if (element == null) return $"the interface shows no {selector}";
            if (!Shown(element)) return $"{selector} is hidden";
            if (!element.enabledInHierarchy) return $"{selector} is disabled";
            if (C3ControlsRoot.SessionOf(element)?.Ui is { IsLoadingScreenActive: true }) return "a loading screen shows";
            if (Bounds(element) is not { } bounds || bounds.width <= 0 || bounds.height <= 0) return $"{selector} has no size";
            VisualElement? met = element.panel.Pick(bounds.center);
            if (met != null && met != element && !element.Contains(met) && !Inside(element, met))
                return $"{selector} is covered by {Describe(met)} or out of its view";
            if (Over(element, bounds.center) is { } over) return $"{selector} is covered by {Describe(over)}";
            return null;
        }

        // What a panel drawn over the element's own shows at its point, as
        // the pointer meets it there (C3UiPointer): a menu or a dialog over
        // the HUD. A panel's own roots, which take no press, do not count.
        private static VisualElement? Over(VisualElement element, Vector2 point)
        {
            IPanel own = element.panel;
            if (C3ControlsRoot.SessionOf(element)?.Ui is not { } ui) return null;
            float order = SortingOrder(own);
            Vector2 screen = point * own.scaledPixelsPerPoint;
            foreach (VisualElement tree in ui.Panels)
            {
                IPanel? panel = tree.panel;
                if (panel == null || panel == own || SortingOrder(panel) <= order) continue;
                float scale = panel.scaledPixelsPerPoint;
                if (panel.Pick(scale > 0 ? screen / scale : screen) is { } picked && !IsRoot(picked)) return picked;
            }
            return null;
        }

        private static bool IsRoot(VisualElement picked) =>
            picked.hierarchy.parent == null || picked is C3ControlsRoot || picked is TemplateContainer ||
            picked.hierarchy.parent.hierarchy.parent == null;

        private static float SortingOrder(IPanel panel) =>
            panel is IRuntimePanel { panelSettings: { } settings } ? settings.sortingOrder : 0;

        // An element a control draws in its own frame (a select's popup is the select's own).
        private static bool Inside(VisualElement element, VisualElement met) => element is C3Select { IsOpen: true } && Popup(met);

        private static bool Popup(VisualElement element)
        {
            for (VisualElement? at = element; at != null; at = at.hierarchy.parent)
                if (at.ClassListContains("c3-select-popup")) return true;
            return false;
        }

        private static string Describe(VisualElement element)
        {
            for (VisualElement? at = element; at != null; at = at.hierarchy.parent)
                if (!string.IsNullOrEmpty(at.name)) return at.name;
            return element.GetType().Name;
        }

        // A press as the player's click: a cell with the button (0 left,
        // 1 right, 2 middle), modifiers and clicks; a checkbox flips; a select
        // opens or closes its list; a row is chosen, and a second click
        // activates it as Enter does; an input takes the keyboard; anything
        // else submits. Null when it took the press, else why not.
        public static string? Press(VisualElement? element, string selector, int button = 0,
            EventModifiers modifiers = EventModifiers.None, int clicks = 1)
        {
            if (Unreachable(element, selector) is { } why) return why;
            VisualElement target = element!;
            if (C3UiCells.Takes(target))
            {
                C3UiCells.Press(target, button, modifiers, clicks);
                return null;
            }
            if (button != 0 || modifiers != EventModifiers.None) return $"{selector} takes only a plain left press";
            switch (target)
            {
                case Toggle toggle:
                    for (int click = 0; click < clicks; click++) toggle.value = !toggle.value;
                    return null;
                case C3Select select:
                    for (int click = 0; click < clicks; click++) Submit(select.Q<Button>(className: "c3-select-trigger") ?? (VisualElement)select);
                    return null;
                case C3Input input:
                    input.FocusInput();
                    return null;
                case TextField field:
                    field.Focus();
                    return null;
            }
            if (Role(target) == "row" && target.parent is C3SelectableList list)
            {
                list.Select(list.IndexOf(target));
                list.Focus();
                if (clicks > 1) Key(list, KeyCode.Return);
                return null;
            }
            if (clicks > 1) return $"{selector} takes a single press";
            Submit(target);
            return null;
        }

        // A press for a test that lays out no panel: only an enabled element
        // takes it, wherever it lies.
        public static bool Press(VisualElement? named, int button)
        {
            if (named is not { enabledInHierarchy: true } element) return false;
            if (C3UiCells.Takes(element)) C3UiCells.Press(element, button);
            else if (element is C3Input input) input.FocusInput();
            else Submit(element);
            return true;
        }

        private static void Submit(VisualElement element)
        {
            using var submit = NavigationSubmitEvent.GetPooled();
            submit.target = element;
            element.SendEvent(submit);
        }

        private static void Key(VisualElement element, KeyCode key)
        {
            using var down = KeyDownEvent.GetPooled('\0', key, EventModifiers.None);
            down.target = element;
            element.SendEvent(down);
        }

        // Picks a choice as the player does: a select's list opens and its
        // option is pressed, by its choice or the text it shows; a list's or
        // table's row by any text it shows. Null once picked, else why not.
        public static string? Select(VisualElement? element, string selector, string choice)
        {
            if (Unreachable(element, selector) is { } why) return why;
            switch (element)
            {
                case C3Select select:
                {
                    if (!select.IsOpen && Press(select, selector) is { } closed) return closed;
                    VisualElement? popup = select.panel?.visualTree.Query<VisualElement>(className: "c3-select-popup").Last();
                    Button? option = popup?.Query<Button>(className: "c3-select-option").Where(each => Matches(each, choice)).First();
                    if (option == null)
                    {
                        Press(select, selector);
                        return $"{selector} offers no {choice}: {string.Join(", ", select.choices)}";
                    }
                    if (!option.enabledInHierarchy)
                    {
                        Press(select, selector);
                        return $"{selector} offers {choice} disabled";
                    }
                    (option.parent?.parent as ScrollView ?? option.GetFirstAncestorOfType<ScrollView>())?.ScrollTo(option);
                    Submit(option);
                    return null;
                }
                case C3Table table:
                    return Select(table.Rows, selector, choice);
                case C3SelectableList list:
                {
                    VisualElement? row = list.Children().FirstOrDefault(each => Role(each) == "row" && Matches(each, choice));
                    if (row == null) return $"{selector} lists no {choice}";
                    list.GetFirstAncestorOfType<ScrollView>()?.ScrollTo(row);
                    return Press(row, selector + "/row[" + choice + "]");
                }
                default:
                    return $"{selector} offers no choices";
            }
        }

        // Types text into an input as the player does: it takes the
        // keyboard, and its text becomes text. Null once typed, else why not.
        public static string? Fill(VisualElement? element, string selector, string text)
        {
            if (Unreachable(element, selector) is { } why) return why;
            switch (element)
            {
                case C3Input input:
                    input.FocusInput();
                    input.value = Limited(input.Q<TextField>(), text);
                    return null;
                case TextField field:
                    field.Focus();
                    field.value = Limited(field, text);
                    return null;
                default:
                    return $"{selector} takes no typing";
            }
        }

        // As much of the text as the field takes, as typing stops at its limit.
        private static string Limited(TextField? field, string text) =>
            field is { maxLength: > 0 } limited && text.Length > limited.maxLength ? text[..limited.maxLength] : text;

        // Sets a checkbox on or off, pressing it only when it is not so already.
        public static string? Check(VisualElement? element, string selector, bool on)
        {
            if (Unreachable(element, selector) is { } why) return why;
            if (element is not Toggle toggle) return $"{selector} is no checkbox";
            if (toggle.value != on) toggle.value = on;
            return null;
        }

        // Drags a slider to value, held within its range.
        public static string? Slide(VisualElement? element, string selector, float value)
        {
            if (Unreachable(element, selector) is { } why) return why;
            switch (element)
            {
                case BaseSlider<float> slider:
                    slider.value = Mathf.Clamp(value, Mathf.Min(slider.lowValue, slider.highValue), Mathf.Max(slider.lowValue, slider.highValue));
                    return null;
                case BaseSlider<int> slider:
                    slider.value = Mathf.Clamp(Mathf.RoundToInt(value), Mathf.Min(slider.lowValue, slider.highValue), Mathf.Max(slider.lowValue, slider.highValue));
                    return null;
                default:
                    return $"{selector} is no slider";
            }
        }

        // Scrolls the view that holds the element until it shows, as the
        // player's wheel does; a scroll view itself goes to a fraction of
        // its length, 0 its top and 1 its end. Null once there, else why not.
        public static string? Scroll(VisualElement? element, string selector, float? fraction)
        {
            if (element == null) return $"the interface shows no {selector}";
            if (fraction is { } part)
            {
                if (element is not ScrollView view) return $"{selector} does not scroll";
                if (Unreachable(view, selector) is { } refused) return refused;
                Scroller scroller = view.verticalScroller;
                scroller.value = Mathf.Lerp(scroller.lowValue, scroller.highValue, Mathf.Clamp01(part));
                return null;
            }
            ScrollView? holder = element.GetFirstAncestorOfType<ScrollView>();
            if (holder == null) return $"{selector} lies in no scroll view";
            if (Unreachable(holder, selector) is { } closed) return closed;
            holder.ScrollTo(element);
            return null;
        }

        // A control as the player reads it.
        public sealed class State
        {
            public string? Role;
            public string? Name;
            public string? Id;
            public string? Text;
            public string? Value;
            public bool? Checked;
            public float? Number;
            public int? Selected;
            public bool? Chosen;
            public IReadOnlyList<string>? Choices;
            public bool Shown;
            public bool Enabled;
            public bool Reachable;
            public bool Focused;
            public bool Open;
        }

        public static State Read(VisualElement element) => new()
        {
            Role = Role(element),
            Name = Name(element),
            Id = string.IsNullOrEmpty(element.name) ? null : element.name,
            Text = Text(element),
            Value = element switch
            {
                C3Select select => select.value,
                DropdownField dropdown => dropdown.value,
                C3Input input => input.value,
                TextField field => field.value,
                _ => Data(element)
            },
            Checked = element switch
            {
                Toggle toggle => toggle.value,
                C3Button button => button.Checked,
                _ => null
            },
            Number = element switch
            {
                BaseSlider<float> slider => slider.value,
                BaseSlider<int> slider => slider.value,
                ScrollView view => view.verticalScroller.highValue > view.verticalScroller.lowValue
                    ? Mathf.InverseLerp(view.verticalScroller.lowValue, view.verticalScroller.highValue, view.verticalScroller.value)
                    : 0f,
                _ => null
            },
            Selected = element switch
            {
                C3Table table => table.selectedIndex,
                C3SelectableList list => list.selectedIndex,
                _ => null
            },
            Choices = element switch
            {
                C3Select select => select.choices.ToArray(),
                DropdownField dropdown => dropdown.choices.ToArray(),
                _ => null
            },
            Chosen = element.parent is C3SelectableList rows && Role(element) == "row" ? rows.selectedIndex == rows.IndexOf(element) : null,
            Shown = Shown(element),
            Enabled = element.enabledInHierarchy,
            Reachable = Unreachable(element, string.Empty) == null,
            Focused = element.focusController?.focusedElement is VisualElement focused && (focused == element || element.Contains(focused)),
            Open = element is C3Select { IsOpen: true }
        };

        // The shown controls under within, or under every panel, in the
        // order they lie, each with its role, its name and its id.
        public IReadOnlyList<(VisualElement Element, string Role, string? Name)> Controls(VisualElement? within, string? role)
        {
            var found = new List<(VisualElement, string, string?)>();
            foreach (VisualElement scope in within != null ? new[] { within } : roots())
                scope.Query<VisualElement>().ForEach(each =>
                {
                    if (each == scope || Role(each) is not { } kind || kind == "label" && role != "label") return;
                    if (role != null && kind != role || !Shown(each)) return;
                    found.Add((each, kind, Name(each)));
                });
            return found;
        }
    }
}
