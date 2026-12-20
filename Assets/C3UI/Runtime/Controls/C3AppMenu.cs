// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    [Flags]
    public enum C3AppMenuChord { None = 0, Control = 1, Shift = 2, Alt = 4 }

    public enum C3AppMenuSide { Left, Right }

    // A row of a menu list. Its control carries the caption, the check and
    // enabled states and the action: a button runs, or opens Submenu beside
    // it; a checkbox toggles; a C3Rule is a separator. Pressed is what the
    // key does, by default what a click does.
    public sealed class C3AppMenuItem
    {
        public C3AppMenuItem(VisualElement item, string shortcut = "", Key key = Key.None,
            C3AppMenuChord chord = C3AppMenuChord.None)
        {
            Item = item;
            Shortcut = shortcut;
            Key = key;
            Chord = chord;
        }

        public VisualElement Item { get; }
        public string Shortcut { get; }
        public Key Key { get; }
        public C3AppMenuChord Chord { get; }
        public VisualElement? Submenu { get; set; }
        public Action? Pressed { get; set; }
    }

    // A menu bar across the top: the header strip with metal on its bottom
    // and right, titles whose lists drop under them as Custom Game's list
    // popups do, and the caller's own elements, in a left and a right group.
    // With », the menus that do not fit fold into it by their fold order, and
    // then the elements that may hide hide, the last first.
    public class C3AppMenu : VisualElement
    {
        public C3AppMenu(bool macOS)
        {
            this.macOS = macOS;
            focusable = true;
            AddToClassList("c3-app-menu");
            styleSheets.Add(Resources.Load<StyleSheet>("C3AppMenu"));
            // Escape closes an open menu, then asks the caller.
            C3Layers.Register(this, () =>
            {
                if (openMenu == null) return Escape?.Invoke() ?? false;
                Close();
                return true;
            });
            var frame = new C3Metal { name = "app-menu-frame" };
            Add(frame);
            var strip = new C3SkinHeader { name = "app-menu-strip" };
            strip.AddToClassList("c3-app-menu-strip");
            strip.TitleLabel.style.display = DisplayStyle.None;
            frame.Add(strip);
            slot = strip.contentContainer;
            spacer = new VisualElement { pickingMode = PickingMode.Ignore, style = { flexGrow = 1 } };
            slot.Add(spacer);
            schedule.Execute(Shortcuts).Every(0);
            schedule.Execute(Fit).Every(0);
            // In the layout pass that changed the strip: an overflow folds
            // before the frame that would show it is drawn.
            slot.RegisterCallback<GeometryChangedEvent>(_ => Fit());
            // A press anywhere else closes the open menu; a title's press ends on its release.
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                attachedTo?.TopBars.Remove(this);
                attachedTo = C3ControlsRoot.SessionOf(this)?.Ui;
                attachedTo?.TopBars.Add(this);
                panel.visualTree.RegisterCallback<PointerDownEvent>(OnPointerDown, TrickleDown.TrickleDown);
                panel.visualTree.RegisterCallback<PointerMoveEvent>(OnPointerMove, TrickleDown.TrickleDown);
                panel.visualTree.RegisterCallback<PointerUpEvent>(OnPointerUp, TrickleDown.TrickleDown);
            });
            RegisterCallback<DetachFromPanelEvent>(evt =>
            {
                attachedTo?.TopBars.Remove(this);
                attachedTo = null;
                evt.originPanel.visualTree.UnregisterCallback<PointerDownEvent>(OnPointerDown, TrickleDown.TrickleDown);
                evt.originPanel.visualTree.UnregisterCallback<PointerMoveEvent>(OnPointerMove, TrickleDown.TrickleDown);
                evt.originPanel.visualTree.UnregisterCallback<PointerUpEvent>(OnPointerUp, TrickleDown.TrickleDown);
            });
        }

        private readonly bool macOS;
        private readonly VisualElement slot;
        private readonly VisualElement spacer;
        // The session whose top bars list this one while it is on a panel.
        private C3SessionUi? attachedTo;

        // What Escape does with every menu closed; true when it took the press.
        public Func<bool>? Escape { get; set; }
        // Before a menu opens: the caller marks its rows.
        public event Action? Opening;

        public VisualElement? OpenMenu => openMenu;
        public VisualElement? OpenSubmenu => openSubmenu;
        // The folded menu open beside its row in ».
        public VisualElement? OpenFolded => openFolded;
        public C3Button? OverflowTitle => overflow;

        // A title on the strip and its list under it. A higher fold order
        // folds later; within one, the last folds first.
        public VisualElement Menu(string name, string key, string fallback, IEnumerable<C3AppMenuItem> items,
            C3AppMenuSide side = C3AppMenuSide.Left, int foldOrder = 0)
        {
            var title = new C3Button { name = name };
            title.SetCaptionKey(key, fallback);
            Plain(title);
            title.AddToClassList("c3-app-menu-title");
            title.Insert(0, Hover());
            VisualElement list = List(name + "-list");
            foreach (C3AppMenuItem item in items) list.Add(Row(item));
            title.clicked += () =>
            {
                if (openMenu == list) Close();
                else Open(title, list);
            };
            // As a select: the press opens the list, and its release picks the row under it (OnPointerUp).
            title.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                evt.StopImmediatePropagation();
                pressing = evt.pointerId;
                if (openMenu == list) Close();
                else Open(title, list);
            }, TrickleDown.TrickleDown);
            // With a menu open, the pointer moving onto another title opens that one.
            title.RegisterCallback<PointerEnterEvent>(_ =>
            {
                if (openMenu != null && openMenu != list) Open(title, list);
            });
            titles.Add(title);
            menuTitles[list] = title;
            foldOrders[title] = foldOrder;
            Place(title, side);
            return list;
        }

        public C3Button Title(VisualElement list) => menuTitles[list];

        // A list of rows that opens beside the row whose Submenu it is.
        public VisualElement List(string name)
        {
            var list = new VisualElement { name = name };
            list.AddToClassList("c3-app-menu-list");
            list.style.display = DisplayStyle.None;
            Add(list);
            return list;
        }

        // Takes away a list List made, and the rows that opened it.
        public void Forget(VisualElement list)
        {
            if (openSubmenu == list) CloseSubmenu();
            foreach (C3Button opener in submenus.Where(pair => pair.Value == list).Select(pair => pair.Key).ToList())
                submenus.Remove(opener);
            list.RemoveFromHierarchy();
        }

        // A list's row: a button runs its item and closes the menu, or opens
        // its submenu beside it; another control sits in it.
        public VisualElement Row(C3AppMenuItem item)
        {
            VisualElement control = item.Item;
            if (control is C3Rule) return control;
            if (item.Submenu != null && control is C3Button opener) submenus[opener] = item.Submenu;
            var row = control;
            if (control is C3Button button)
            {
                Plain(button);
                button.clicked += () =>
                {
                    if (submenus.TryGetValue(button, out VisualElement submenu)) OpenBeside(button, submenu);
                    else Close();
                };
            }
            else
            {
                row = new VisualElement();
                row.Add(control);
            }
            StyleRow(row);
            var selected = new C3Image { Source = "hud-material://combobox.list.selected", pickingMode = PickingMode.Ignore };
            selected.AddToClassList("c3-fill");
            selected.AddToClassList("c3-select-option-selected-background");
            row.Insert(0, selected);
            row.Add(Shortcut(item.Shortcut));
            // The submenu's arrow in a column of its own, so the shortcuts line up;
            // ‣, as the bundled fonts have no ▸.
            var arrow = new Label(item.Submenu != null ? "‣" : string.Empty) { pickingMode = PickingMode.Ignore };
            arrow.AddToClassList("c3-app-menu-arrow");
            row.Add(arrow);
            // The pointer onto a row opens its submenu, or closes another row's.
            row.RegisterCallback<PointerEnterEvent>(_ =>
            {
                if (control is C3Button hovered && submenus.TryGetValue(hovered, out VisualElement submenu)) OpenBeside(hovered, submenu);
                else if (openSubmenu != null && openSubmenu != row.parent) CloseSubmenu();
            });
            if (item.Key != Key.None) shortcuts.Add((item.Key, item.Chord, control, item.Pressed ?? Click(control)));
            return row;
        }

        // A button on the strip styled as a title, with its shortcut beside its caption.
        public C3Button Command(C3Button button, string shortcut, Key key, C3AppMenuChord chord,
            C3AppMenuSide side = C3AppMenuSide.Left)
        {
            Plain(button);
            button.AddToClassList("c3-app-menu-title");
            button.Insert(0, Hover());
            button.Add(Shortcut(shortcut));
            Place(button, side);
            if (key != Key.None) shortcuts.Add((key, chord, button, Click(button)));
            return button;
        }

        // The caller's element on the strip. One that hides may be hidden
        // when every menu is folded, and the menu owns its display.
        public void Place(VisualElement element, C3AppMenuSide side = C3AppMenuSide.Left, bool hides = false)
        {
            if (side == C3AppMenuSide.Left) slot.Insert(slot.IndexOf(spacer), element);
            else slot.Add(element);
            element.RegisterCallback<GeometryChangedEvent>(_ => Fit());
            if (hides) hiding.Add(element);
            folds = null;
        }

        public C3Rule Divider(C3AppMenuSide side = C3AppMenuSide.Left)
        {
            var rule = new C3Rule { Orientation = C3RuleOrientation.Vertical };
            Place(rule, side);
            return rule;
        }

        // », here on the strip; its rows open the menus that do not fit
        // beside it, with their own rows and keys.
        public C3Button Overflow(string name, C3AppMenuSide side = C3AppMenuSide.Left)
        {
            overflowList = Menu(name, string.Empty, "»", Array.Empty<C3AppMenuItem>(), side);
            overflow = titles[^1];
            overflow.Caption = "»";
            overflow.style.display = DisplayStyle.None;
            return overflow;
        }

        // A shortcut as the keys read it: on macOS Ctrl is Command and Alt
        // is Option (C3ControlKey.EditChordHeld). Words, not ⌘ and ⌥: the
        // bundled Libertinus fonts lack those glyphs.
        public static string Keys(string text, bool macOS) => macOS
            ? text.Replace("Ctrl+", "Cmd+").Replace("Alt+", "Opt+")
            : text;

        public void Close()
        {
            CloseSubmenu();
            if (openFolded != null) openFolded.style.display = DisplayStyle.None;
            openFolded = null;
            if (openMenu != null) openMenu.style.display = DisplayStyle.None;
            openMenu = null;
            foreach (C3Button title in titles) title.Checked = false;
        }

        private readonly List<(Key Key, C3AppMenuChord Chord, VisualElement Item, Action? Pressed)> shortcuts = new();
        private readonly List<C3Button> titles = new();
        private readonly Dictionary<VisualElement, C3Button> menuTitles = new();
        private readonly Dictionary<C3Button, int> foldOrders = new();
        private readonly Dictionary<C3Button, VisualElement> submenus = new();
        private readonly List<VisualElement> hiding = new();
        private VisualElement? openMenu, openSubmenu, openFolded, overflowList;
        private C3Button? overflow;

        // The key on a control does what a click does.
        private static Action? Click(VisualElement control) => control switch
        {
            C3Checkbox box => () => box.value = !box.value,
            UnityEngine.UIElements.Button button => () =>
            {
                using var submit = NavigationSubmitEvent.GetPooled();
                submit.target = button;
                button.SendEvent(submit);
            },
            _ => null
        };

        private void OpenBeside(C3Button row, VisualElement submenu)
        {
            // A folded menu opens beside its row in », its own submenus beside it.
            bool folded = menuTitles.ContainsKey(submenu);
            if ((folded ? openFolded : openSubmenu) == submenu) return;
            CloseSubmenu();
            if (folded)
            {
                if (openFolded != null) openFolded.style.display = DisplayStyle.None;
                openFolded = submenu;
            }
            else openSubmenu = submenu;
            // In the bar's own units, as Open.
            Vector2 at = this.WorldToLocal(new Vector2(row.worldBound.xMax, row.worldBound.yMin));
            submenu.style.left = at.x;
            submenu.style.top = at.y;
            submenu.style.display = DisplayStyle.Flex;
            submenu.BringToFront();
            // A list longer than the room under its row moves up to end at
            // the screen's bottom, once it has its height.
            submenu.RegisterCallback<GeometryChangedEvent>(FitOnScreen);
        }

        private void FitOnScreen(GeometryChangedEvent evt)
        {
            var submenu = (VisualElement)evt.target;
            submenu.UnregisterCallback<GeometryChangedEvent>(FitOnScreen);
            if (panel == null) return;
            float bottom = this.WorldToLocal(new Vector2(0, panel.visualTree.worldBound.yMax)).y;
            if (submenu.layout.yMax > bottom) submenu.style.top = Mathf.Max(0, bottom - submenu.layout.height);
        }

        private void CloseSubmenu()
        {
            if (openSubmenu != null) openSubmenu.style.display = DisplayStyle.None;
            openSubmenu = null;
        }

        internal static void StyleRow(VisualElement row)
        {
            row.AddToClassList("c3-select-option");
            row.AddToClassList("c3-app-menu-row");
            row.Insert(0, Hover());
        }

        // A button without its art: the menu's titles and rows are the list's.
        private static void Plain(C3Button button)
        {
            button.Size = C3ButtonSize.Plain;
        }

        // The list's hover strip, shown on hover and on an open title.
        private static C3Image Hover()
        {
            var hover = new C3Image { Source = "hud-material://combobox.list.hover", pickingMode = PickingMode.Ignore };
            hover.AddToClassList("c3-fill");
            hover.AddToClassList("c3-select-option-hover-background");
            return hover;
        }

        private Label Shortcut(string text)
        {
            var label = new Label(Keys(text, macOS)) { pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-app-menu-shortcut");
            return label;
        }

        private void Open(C3Button title, VisualElement list)
        {
            Close();
            openMenu = list;
            title.Checked = true;
            // A folded menu opens under ».
            C3Button anchor = folded.Contains(title) && overflow != null ? overflow : title;
            // In the bar's own units: a scaled HUD's world units differ.
            Vector2 under = this.WorldToLocal(new Vector2(anchor.worldBound.xMin, anchor.worldBound.yMax));
            list.style.left = under.x;
            list.style.top = under.y;
            Opening?.Invoke();
            foreach (Fold fold in folds ?? new List<Fold>())
                if (fold.Row != null) fold.Row.Caption = ((C3Button)fold.Element).Caption;
            list.style.display = DisplayStyle.Flex;
            list.BringToFront();
        }

        // The title of the menu a shortcut's item is in shows briefly, as macOS's menu bar does.
        private void Flash(VisualElement item)
        {
            for (VisualElement? list = item.parent; list != null; list = list.parent)
                if (menuTitles.TryGetValue(list, out C3Button title))
                {
                    if (openMenu != null) return;
                    // A folded menu's key flashes ».
                    if (folded.Contains(title) && overflow != null) title = overflow;
                    title.Checked = true;
                    schedule.Execute(() => title.Checked = openMenu == list).StartingIn(FlashMilliseconds);
                    return;
                }
        }

        private const long FlashMilliseconds = 150;

        private void OnPointerDown(PointerDownEvent evt)
        {
            pressing = -1;
            if (openMenu != null && evt.target is VisualElement target && !Contains(target)) Close();
        }

        // The pointer whose press on a title opened the menu, until its release.
        private int pressing = -1;

        private void OnPointerMove(PointerMoveEvent evt)
        {
            // A release the bar never saw.
            if (evt.pointerId == pressing && (evt.pressedButtons & 1) == 0) pressing = -1;
        }

        // The release over a row runs it as a click would; anywhere else it leaves the menu open.
        private void OnPointerUp(PointerUpEvent evt)
        {
            if (evt.pointerId != pressing || evt.button != 0) return;
            pressing = -1;
            VisualElement? row = openMenu == null ? null : evt.target as VisualElement;
            while (row != null && !row.ClassListContains("c3-app-menu-row")) row = row.parent;
            if (row == null || !row.enabledInHierarchy) return;
            evt.StopImmediatePropagation();
            if (row is C3Button button) Click(button)!();
            else if (row.Q<C3Checkbox>() is { } box) box.value = !box.value;
        }

        // The shortcuts, unless a text field has the keyboard: a press into
        // the bar focuses its first title, a button, which does not.
        private void Shortcuts()
        {
            // A bar out of view (a video records) takes no keys.
            if (resolvedStyle.display == DisplayStyle.None) return;
            if (openMenu != null)
            {
                // The world takes no press while a menu is open, nor the one that closes it.
                if (C3ControlsRoot.SessionOf(this) is { } session) session.Ui.Pointer.BlockedUntilFrame = Time.frameCount + 1;
                if (Mouse.current is { } mouse && panel != null &&
                    (mouse.leftButton.wasPressedThisFrame || mouse.rightButton.wasPressedThisFrame) &&
                    panel.Pick(C3UiPointer.PanelPoint(panel, mouse.position.ReadValue(), Camera.main)) is var picked &&
                    (picked == null || !Contains(picked)))
                    Close();
            }
            Keyboard? keyboard = Keyboard.current;
            if (keyboard == null || panel?.focusController.focusedElement is TextField or TextElement and not UnityEngine.UIElements.Button ||
                C3Select.ListHasFocus(panel?.focusController.focusedElement)) return;
            C3AppMenuChord held = (C3Runtime.C3ControlKey.EditChordHeld(keyboard, macOS) ? C3AppMenuChord.Control : 0) |
                (keyboard.shiftKey.isPressed ? C3AppMenuChord.Shift : 0) | (keyboard.altKey.isPressed ? C3AppMenuChord.Alt : 0);
            // A letter is the layout's, as a hotkey's (C3KeyboardLayout).
            C3KeyboardLayout layout = C3ControlsRoot.ProcessOf(this)?.Hotkeys.Layout(keyboard) ?? C3KeyboardLayout.Us;
            foreach ((Key key, C3AppMenuChord chord, VisualElement item, Action? pressed) in shortcuts)
            {
                if (!keyboard[layout.Physical(key)].wasPressedThisFrame || held != chord || !item.enabledInHierarchy) continue;
                pressed?.Invoke();
                Flash(item);
                return;
            }
        }

        // What folds, the first to fold last: a menu's title with its row in
        // », or an element that hides.
        private sealed class Fold
        {
            public Fold(VisualElement element, C3Button? row)
            {
                Element = element;
                Row = row;
            }

            public VisualElement Element { get; }
            public C3Button? Row { get; }
        }

        private List<Fold>? folds;
        private readonly HashSet<VisualElement> folded = new();
        private readonly Dictionary<VisualElement, float> widths = new();

        private List<Fold> Folds()
        {
            var all = new List<(Fold Fold, int Order, int Index)>();
            if (overflow != null && overflowList != null)
            {
                overflowList.Clear();
                foreach ((C3Button title, int index) in titles.Where(title => title != overflow).Select((title, index) => (title, index)))
                {
                    VisualElement list = menuTitles.First(pair => pair.Value == title).Key;
                    var row = new C3Button { name = title.name + "-folded", Caption = title.Caption };
                    overflowList.Add(Row(new C3AppMenuItem(row) { Submenu = list }));
                    row.style.display = folded.Contains(title) ? DisplayStyle.Flex : DisplayStyle.None;
                    all.Add((new Fold(title, row), foldOrders[title], index));
                }
            }
            foreach ((VisualElement element, int index) in hiding.Select((element, index) => (element, index)))
                all.Add((new Fold(element, null), int.MaxValue, index));
            return all.OrderByDescending(each => each.Order).ThenBy(each => each.Index).Select(each => each.Fold).ToList();
        }

        // Folds as many as the strip overflows by, and unfolds the last
        // folded once it fits again, by its width seen unfolded.
        private void Fit()
        {
            // An open menu may change the strip (a reading the pointer drives): it waits until it closes.
            if (openMenu != null || panel == null) return;
            folds ??= Folds();
            if (folds.Count == 0) return;
            float need = 0;
            foreach (VisualElement child in slot.Children())
            {
                if (child == spacer || child.resolvedStyle.display == DisplayStyle.None) continue;
                float taken = child.layout.width + child.resolvedStyle.marginLeft + child.resolvedStyle.marginRight;
                need += taken;
                if (!folded.Contains(child)) widths[child] = taken;
            }
            // The slot grows with what it holds, so the room ends at the screen's edge too.
            float edge = slot.WorldToLocal(new Vector2(panel.visualTree.worldBound.xMax, 0)).x;
            float room = Mathf.Min(slot.contentRect.width, edge - slot.resolvedStyle.paddingLeft - slot.resolvedStyle.paddingRight);
            if (float.IsNaN(need) || float.IsNaN(room) || room <= 0) return;
            int first = folds.FindIndex(fold => folded.Contains(fold.Element));
            if (first < 0) first = folds.Count;
            if (need > room + 1)
            {
                // » takes its own width when the first menu folds into it.
                for (int at = first; need > room + 1 && at > 0;)
                {
                    Fold fold = folds[--at];
                    // A menu its owner hides (Scenario while none plays) takes no room and stays as it is.
                    if (fold.Element.resolvedStyle.display == DisplayStyle.None) continue;
                    if (!widths.TryGetValue(fold.Element, out float released)) break;
                    bool opens = fold.Row != null && overflow!.style.display.value == DisplayStyle.None;
                    SetFolded(fold, true);
                    need -= released;
                    if (opens) need += widths.TryGetValue(overflow!, out float more) ? more : 0;
                }
                return;
            }
            if (first == folds.Count || !widths.TryGetValue(folds[first].Element, out float width)) return;
            // The last folded menu takes » with it.
            float freed = folds[first].Row != null && folds.Count(fold => fold.Row != null && folded.Contains(fold.Element)) == 1
                ? widths.TryGetValue(overflow!, out float shown) ? shown : 0 : 0;
            if (need - freed + width <= room) SetFolded(folds[first], false);
        }

        private void SetFolded(Fold fold, bool on)
        {
            if (on) folded.Add(fold.Element);
            else folded.Remove(fold.Element);
            fold.Element.style.display = on ? DisplayStyle.None : StyleKeyword.Null;
            if (fold.Row == null) return;
            fold.Row.style.display = on ? DisplayStyle.Flex : DisplayStyle.None;
            overflow!.style.display = folds!.Any(each => each.Row != null && folded.Contains(each.Element))
                ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }
}
