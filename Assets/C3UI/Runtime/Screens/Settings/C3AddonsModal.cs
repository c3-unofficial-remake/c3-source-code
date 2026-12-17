// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using C3Presentation;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Settings
{
    // The Addons window: its source's addons in load
    // order, applied apart from the settings since applying reloads them.
    public sealed class C3AddonsModal
    {
        private readonly C3Modal modal;
        private readonly C3Flex rows;
        private readonly C3ScrollView scroll;
        private readonly C3Button save;
        private readonly C3UiText text;
        private readonly IC3AddonSource source;
        private C3ConfirmDialog? confirmation;
        // The paper over the window while the addons reload, then their failure.
        private C3ConfirmDialog? reloading;
        private const string Off = "@CFG.VALUE.OFF";

        // What each addon's row shows, by addon id.
        private readonly Dictionary<string, RowElements> shown = new();

        private sealed class RowElements
        {
            public C3SettingsItem Row = null!;
            public VisualElement Editor = null!;
            public VisualElement Grip = null!;
            public C3Checkbox Toggle = null!;
            public C3Select? Picker;
            public C3Select? Option;
            public C3SettingsItem? OptionRow;
        }

        // Tests hold a reload until this completes, so its paper stays to be seen.
        internal Task? ReloadHeld { get; set; }

        public C3AddonsModal(C3Process process, C3UiText text, IC3AddonSource source)
        {
            this.text = text;
            this.source = source;
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3Addons")
                ?? throw new InvalidOperationException("C3Addons.uxml is missing.");
            var holder = new VisualElement();
            template.CloneTree(holder);
            modal = holder.Q<C3Modal>("addons");
            modal.RemoveFromHierarchy();
            modal.CanDismiss = ConfirmClose;
            modal.styleSheets.Add(Resources.LoadAll<StyleSheet>("C3Settings").SingleOrDefault(sheet => sheet.name == "C3Settings")
                ?? throw new InvalidOperationException("C3Settings.uss is missing."));
            modal.Closed += () =>
            {
                source.Changed -= Rebuild;
                HideConfirmation();
                reloading?.RemoveFromHierarchy();
                Closed?.Invoke();
            };

            // One column whose rows are the addons' own items, in their order.
            var table = modal.Q<C3Table>("addons-table");
            table.SetColumns(new C3TableColumn("@ui.settings.category.addons", 0));
            scroll = table.Scroll;
            scroll.name = "addons-scroll";
            scroll.AddToClassList("c3-settings-scroll");
            scroll.verticalScrollerVisibility = ScrollerVisibility.AlwaysVisible;
            rows = table.Rows;
            rows.name = "addons-items";
            rows.Gap = C3Space.Gap;
            rows.Padding = new C3Insets(C3Space.Inset);
            C3Tooltip.Prefer(rows, C3TooltipPlacement.Beside);
            BuildAddons();

            modal.Q<C3Button>("addons-open-folder").clicked += () => C3FileBrowser.Open(process.Install.AddonsDirectory);
            modal.Q<C3Button>("addons-cancel").clicked += modal.RequestDismissal;
            save = modal.Q<C3Button>("addons-save");
            save.clicked += () => _ = Save();
            source.Changed += Rebuild;
            Changed();
        }

        public event Action? Closed;
        public void Show(C3ControlsRoot host) => modal.Show(host);
        // Off the screen: closed, or cleared away with its screen.
        public bool Shown => modal.panel != null;
        public void Close() => modal.Close();

        private void Rebuild()
        {
            BuildAddons();
            Changed();
        }

        private bool ConfirmClose()
        {
            if (reloading != null) return false;
            if (!source.Unapplied) return true;
            if (confirmation != null) return false;
            confirmation = new C3ConfirmDialog("@ui.settings.unapplied.title", "@ui.settings.unapplied.message",
                "@ui.settings.apply", "@btn.cancel") { name = "addons-unapplied", PrimaryControl = "confirm" };
            C3Button discard = confirmation.AddAction("@ui.settings.discard", modal.Close);
            discard.name = "discard";
            confirmation.Cancelled += HideConfirmation;
            confirmation.Confirmed += async () =>
            {
                HideConfirmation();
                await Save();
            };
            confirmation.Open(modal);
            return false;
        }

        private void HideConfirmation()
        {
            confirmation?.RemoveFromHierarchy();
            confirmation = null;
        }

        // The rows take the source's values anew.
        private void Changed()
        {
            foreach (C3AddonRow row in source.Rows)
            {
                if (!shown.TryGetValue(row.Id, out RowElements? ui)) continue;
                ui.Row.SetDescription(Meta(row));
                ui.Row.SetEditorEnabled(row.LockReason == null);
                // A disabled control takes no hover: its row says why.
                ui.Row.tooltip = row.LockReason;
                if (row.LockReason != null) ui.Editor.tooltip = row.LockReason;
                ui.Grip.SetEnabled(row.Movable);
                ui.Grip.EnableInClassList("c3-cursor-move", row.Movable);
                ui.Grip.tooltip = row.LockReason;
                ui.Toggle.SetValueWithoutNotify(row.On);
                ui.Toggle.label = text.Translate(row.On ? "@CFG.VALUE.ON" : Off);
                ui.Toggle.SetEnabled(row.CanToggle);
                ui.Picker?.SetValueWithoutNotify(row.ChosenVersion);
                ui.Picker?.SetEnabled(row.CanChooseVersion);
                if (ui.Option != null && row.Option != null)
                    ui.Option.SetValueWithoutNotify(row.Option.Choices[row.Option.Value]);
                if (ui.OptionRow != null) ui.OptionRow.style.display = row.On ? DisplayStyle.Flex : DisplayStyle.None;
            }

            save.SetEnabled(source.Unapplied);
        }

        private C3SettingsItem AddRow(string id, string title, string description, VisualElement editor)
        {
            // An addon has no default to go back to: its row has no reset.
            var item = new C3SettingsItem(text, id, title, description, editor, () => { }, () => false);
            rows.Add(item);
            item.Localize();
            return item;
        }

        [C3ProcessShared("addon icon textures by file path, the same for every game")]
        private static readonly Dictionary<string, Texture2D> addonIcons = new();

        private string Meta(C3AddonRow row) => string.Join(" · ", row.Kinds.Select(kind => kind switch
            {
                C3AddonSide.Common => text.Key("ui.addons.side.common", "Common"),
                C3AddonSide.Server => text.Key("ui.addons.side.host", "Host"),
                _ => text.Key("ui.addons.side.client", "Client")
            }).Concat(row.Version == null ? Array.Empty<string>() : new[] { row.Version }).Concat(row.Details));

        // Every addon of the source in its order: a grip
        // that drags it where its dependencies allow, its icon, name and
        // kinds, the version it loads in when several are installed, and
        // whether it is on. An addon's options are rows under it.
        private void BuildAddons()
        {
            rows.Clear();
            shown.Clear();
            IReadOnlyList<C3AddonRow> listed = source.Rows;
            // A dragged row is lifted out of the list and follows the
            // pointer above the others; a placeholder holds its place.
            C3SettingsItem? lifted = null;
            VisualElement? hole = null;
            float grab = 0;
            // Where each row was before a move, so it slides from there (FLIP).
            var slideFrom = new Dictionary<VisualElement, float>();
            void Slide(VisualElement element)
            {
                if (!slideFrom.Remove(element, out float was) || element == lifted) return;
                float delta = was - element.layout.y;
                if (Mathf.Abs(delta) < 0.5f) return;
                element.RemoveFromClassList("c3-settings-addon-sliding");
                element.style.translate = new Translate(0, delta);
                element.schedule.Execute(() =>
                {
                    element.AddToClassList("c3-settings-addon-sliding");
                    element.style.translate = new Translate(0, 0);
                });
            }

            // The list sets its gap on every row but the last, and only
            // when its own size changes: moved rows take theirs again.
            void Place()
            {
                slideFrom.Clear();
                foreach (VisualElement child in rows.Children()) slideFrom[child] = child.layout.y;
                bool first = true;
                foreach (C3AddonRow row in source.Rows)
                {
                    if (!shown.TryGetValue(row.Id, out RowElements? ui)) continue;
                    foreach (VisualElement element in new VisualElement?[] { ui.Row, ui.OptionRow })
                    {
                        if (element == null) continue;
                        VisualElement placed = element == lifted ? hole! : element;
                        placed.BringToFront();
                        placed.EnableInClassList("c3-settings-addon-next", !first);
                        first = false;
                    }
                }
                lifted?.BringToFront();
                rows.ApplyGap();
            }

            void Lift(RowElements ui, Vector2 pointer)
            {
                C3SettingsItem row = ui.Row;
                Rect slot = row.layout;
                hole = new VisualElement { name = "addon-drop", pickingMode = PickingMode.Ignore };
                hole.AddToClassList("c3-settings-addon-placeholder");
                hole.style.height = slot.height;
                // Stock rules above and below the place it drops at.
                foreach (string edge in new[] { "top", "bottom" })
                {
                    var marker = new C3Rule();
                    marker.AddToClassList("c3-settings-addon-drop");
                    marker.AddToClassList("c3-settings-addon-drop-" + edge);
                    hole.Add(marker);
                }
                VisualElement placeholder = hole;
                hole.RegisterCallback<GeometryChangedEvent>(_ => Slide(placeholder));
                hole.EnableInClassList("c3-settings-addon-next", row.ClassListContains("c3-settings-addon-next"));
                rows.Insert(rows.IndexOf(row), hole);
                // Its options wait under it until it drops.
                if (ui.OptionRow != null) ui.OptionRow.style.display = DisplayStyle.None;
                row.RemoveFromClassList("c3-settings-addon-next");
                row.AddToClassList("c3-settings-addon-dragged");
                row.style.position = Position.Absolute;
                row.style.left = slot.x;
                row.style.top = slot.y;
                row.style.width = slot.width;
                grab = rows.WorldToLocal(pointer).y - slot.y;
                lifted = row;
                row.BringToFront();
                rows.ApplyGap();
            }

            void Drop()
            {
                if (lifted == null) return;
                C3SettingsItem row = lifted;
                hole?.RemoveFromHierarchy();
                hole = null;
                lifted = null;
                row.RemoveFromClassList("c3-settings-addon-dragged");
                row.style.position = StyleKeyword.Null;
                row.style.left = StyleKeyword.Null;
                row.style.top = StyleKeyword.Null;
                row.style.width = StyleKeyword.Null;
                Place();
                Changed();
            }

            // The lifted row follows the pointer and takes the place in the
            // order where the pointer is among the other addons' rows.
            void Drag(string id, Vector2 pointer)
            {
                if (lifted == null) return;
                // Near the list's top or bottom edge the list scrolls, inside
                // its range, so a row reaches places out of view.
                Rect view = scroll.contentViewport.worldBound;
                float step = pointer.y < view.yMin + C3Size.Row ? -C3Size.Row
                    : pointer.y > view.yMax - C3Size.Row ? C3Size.Row : 0;
                if (step != 0)
                    scroll.scrollOffset = new Vector2(scroll.scrollOffset.x, Mathf.Clamp(scroll.scrollOffset.y + step,
                        scroll.verticalScroller.lowValue, scroll.verticalScroller.highValue));
                float at = rows.WorldToLocal(pointer).y;
                // Inside the list: the scroll view counts a lifted row's box as content.
                lifted.style.top = Mathf.Clamp(at - grab, rows.resolvedStyle.paddingTop,
                    Mathf.Max(rows.resolvedStyle.paddingTop, rows.layout.height - rows.resolvedStyle.paddingBottom - lifted.layout.height));
                int index = shown.Count(entry => entry.Key != id && entry.Value.Row.layout.center.y < at);
                List<string> before = source.Rows.Select(row => row.Id).ToList();
                if (before.IndexOf(id) == index) return;
                source.Move(id, index);
                if (!source.Rows.Select(row => row.Id).SequenceEqual(before)) Place();
            }

            foreach (C3AddonRow addon in listed)
            {
                string id = addon.Element;
                var ui = new RowElements();
                var editor = ui.Editor = new VisualElement { name = id + "-editor" };
                editor.AddToClassList("c3-settings-addon-editor");
                var toggle = ui.Toggle = new C3Checkbox { name = id + "-toggle", LabelPosition = C3LabelPosition.Left };
                if (addon.Versions.Count != 0)
                {
                    IReadOnlyList<string> choices = addon.Versions;
                    var picker = ui.Picker = new C3Select(string.Empty, choices.ToList())
                        { name = id + "-version", TranslateChoices = false };
                    picker.AddToClassList("c3-settings-addon-version");
                    picker.SetEnabled(addon.CanChooseVersion);
                    picker.RegisterValueChangedCallback(evt =>
                    {
                        if (!choices.Contains(evt.newValue)) return;
                        source.Choose(addon.Id, evt.newValue);
                        Changed();
                    });
                    editor.Add(picker);
                }

                editor.Add(toggle);
                toggle.RegisterValueChangedCallback(evt =>
                {
                    IReadOnlyList<string> dependents = evt.newValue ? Array.Empty<string>() : source.TurnsOffWith(addon.Id);
                    if (dependents.Count == 0 || confirmation != null)
                    {
                        source.Turn(addon.Id, evt.newValue);
                        Changed();
                        return;
                    }

                    // Turning it off turns off what requires it: said first.
                    toggle.SetValueWithoutNotify(true);
                    confirmation = new C3ConfirmDialog(addon.Name,
                        string.Format(text.Key("ui.addons.turn_off_dependents", "Turning this off also turns off: {0}"),
                            string.Join(", ", dependents)),
                        "@ui.addons.turn_off", "@btn.cancel") { name = "addon-confirm", PrimaryControl = "confirm" };
                    confirmation.Cancelled += HideConfirmation;
                    confirmation.Confirmed += () =>
                    {
                        HideConfirmation();
                        source.Turn(addon.Id, false);
                        Changed();
                    };
                    confirmation.Open(modal);
                });

                C3SettingsItem row = ui.Row = AddRow(id, addon.Name, Meta(addon), editor);
                row.AddToClassList("c3-settings-addon");
                row.style.minHeight = StyleKeyword.Null;
                row.EnableInClassList("c3-settings-addon-refused", addon.Refused);
                if (addon.Note != null) row.AddNote(addon.Note).name = "version-note";
                var icon = new Image { name = "icon", pickingMode = PickingMode.Ignore, scaleMode = ScaleMode.ScaleAndCrop };
                icon.AddToClassList("c3-settings-addon-icon");
                if (addon.Icon is { } file)
                {
                    if (!addonIcons.TryGetValue(file, out Texture2D? texture))
                    {
                        texture = new Texture2D(2, 2) { hideFlags = HideFlags.HideAndDontSave };
                        texture.LoadImage(File.ReadAllBytes(file));
                        addonIcons[file] = texture;
                    }
                    icon.image = texture;
                }
                row.Insert(0, icon);

                var grip = ui.Grip = new VisualElement { name = id + "-grip" };
                grip.AddToClassList("c3-settings-addon-grip");
                grip.EnableInClassList("c3-cursor-move", addon.Movable);
                grip.SetEnabled(addon.Movable);
                grip.tooltip = addon.LockReason;
                row.Insert(0, grip);
                grip.RegisterCallback<PointerDownEvent>(evt =>
                {
                    if (evt.button != 0 || lifted != null || !grip.enabledInHierarchy) return;
                    grip.CapturePointer(evt.pointerId);
                    Lift(ui, evt.position);
                    evt.StopPropagation();
                });
                grip.RegisterCallback<PointerMoveEvent>(evt =>
                {
                    if (grip.HasPointerCapture(evt.pointerId)) Drag(addon.Id, evt.position);
                });
                grip.RegisterCallback<PointerUpEvent>(evt =>
                {
                    if (grip.HasPointerCapture(evt.pointerId)) grip.ReleasePointer(evt.pointerId);
                });
                grip.RegisterCallback<PointerCaptureOutEvent>(_ => Drop());
                row.RegisterCallback<GeometryChangedEvent>(_ => Slide(row));
                shown[addon.Id] = ui;

                if (addon.Option is not { } option) continue;
                List<string> optionChoices = option.Choices.ToList();
                var select = ui.Option = new C3Select(string.Empty, optionChoices);
                select.RegisterValueChangedCallback(evt =>
                {
                    int chosen = optionChoices.IndexOf(evt.newValue);
                    if (chosen < 0) return;
                    source.SetOption(addon.Id, chosen);
                    Changed();
                });
                C3SettingsItem optionRow = ui.OptionRow = AddRow(option.Element, option.Title, option.Description, select);
                optionRow.AddToClassList("c3-settings-addon-option");
                optionRow.RegisterCallback<GeometryChangedEvent>(_ => Slide(optionRow));
            }

            Place();
        }

        // Applies the addons: they reload, and a room takes them first, which
        // may take a while, so a paper over the window says so and takes the
        // input until they have. It says why when they could not, and the
        // window stays open with the player's changes to fix.
        private async Task Save()
        {
            if (reloading != null || !source.Unapplied) return;
            reloading = new C3ConfirmDialog("@ui.settings.category.addons", "@ui.addons.applying", "@btn.close", string.Empty)
                { name = "addons-reloading", PrimaryControl = "confirm" };
            // No row of actions while it reloads: the paper is the message alone.
            reloading.Q("buttons").style.display = DisplayStyle.None;
            reloading.CancelButton.style.display = DisplayStyle.None;
            reloading.Confirmed += HideReloading;
            reloading.Open(modal);
            try
            {
                // The paper shows before the reload's synchronous work holds the frame.
                await Awaitable.NextFrameAsync();
                await source.PrepareAsync();
                if (ReloadHeld is { } held) await held;
                await source.ApplyAsync();
                Changed();
                HideReloading();
                modal.Close();
            }
            catch (Exception exception)
            {
                if (exception is not C3World.C3PresetLoadException) Debug.LogException(exception);
                if (reloading == null) return;
                Changed();
                reloading.Q<Label>("message").text = exception is C3World.C3PresetLoadException failure
                    ? C3UI.Screens.CustomGame.C3PresetLoadNotice.Message(text, failure)
                    : string.Format(
                    text.Key("ui.addons.apply_failed", "The addons could not be applied: {0} Nothing was applied."),
                    (exception as AggregateException)?.InnerException?.Message ?? exception.Message);
                reloading.Q("buttons").style.display = DisplayStyle.Flex;
                reloading.ConfirmButton.Focus();
                reloading.Cancelled += HideReloading;
            }
        }

        // Readies what an apply loads, as Apply does first.
        internal Task PrepareAsync() => source.PrepareAsync();

        private void HideReloading()
        {
            reloading?.RemoveFromHierarchy();
            reloading = null;
        }
    }
}
