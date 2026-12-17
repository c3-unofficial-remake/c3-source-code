// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;
using C3UI.Localization;

namespace C3UI.Controls
{
    [UxmlElement]
    public partial class C3Select : BaseField<string>
    {
        private readonly Button trigger;
        private readonly Label selectedText;
        private readonly C3Image arrow;
        private readonly List<Button> popupOptions = new();
        private VisualElement? popup;
        private VisualElement? popupHost;
        private C3ScrollView? popupOptionsScroll;
        private IVisualElementScheduledItem? positionSchedule;
        private int openingPointerId = -1;
        private IReadOnlyDictionary<string, (string? Key, string Text)>? choiceLabels;
        private IReadOnlyDictionary<string, string>? choicePrefixes;
        private bool browseOnly;
        private TextAnchor textAlign = TextAnchor.MiddleLeft;
        private string typed = string.Empty;
        private double typedAt;
        private const double TypeAheadWindow = 1;

        public C3Select() : base(string.Empty, new Button())
        {
            AddToClassList("c3-select");
            labelElement.RemoveFromHierarchy();
            // A non-focusable composite also prevents its trigger from receiving focus.
            tabIndex = -1;
            trigger = this.Q<Button>();
            trigger.AddToClassList("c3-select-trigger");
            TriggerTemplate.CloneTree(trigger);
            selectedText = trigger.Q<Label>("value");
            // Localized label text raises its own string event; only the selected value belongs to this field.
            RegisterCallback<ChangeEvent<string>>(evt =>
            {
                if (evt.target != this) evt.StopImmediatePropagation();
            }, TrickleDown.TrickleDown);
            arrow = trigger.Q<C3Image>("arrow");
            trigger.clicked += TogglePopup;
            // Pointer gestures are owned here; Clickable is only for keyboard submit.
            trigger.clickable.activators.Clear();
            trigger.RegisterCallback<PointerDownEvent>(OnTriggerPointerDown, TrickleDown.TrickleDown);
            trigger.RegisterCallback<FocusOutEvent>(OnFocusOut);
            // A click opens the list with the field still focused.
            RegisterCallback<KeyDownEvent>(evt =>
            {
                if (popup != null) OnPopupKeyDown(evt);
            }, TrickleDown.TrickleDown);
            // Arrows arrive as navigation too, which a parent ScrollView would take.
            RegisterCallback<NavigationMoveEvent>(evt =>
            {
                if (popup != null) OnPopupNavigationMove(evt);
            }, TrickleDown.TrickleDown);
            RegisterCallback<DetachFromPanelEvent>(_ => ClosePopup());
        }

        public C3Select(string label, List<string> choices, int defaultIndex = 0)
            : this()
        {
            this.label = label;
            if (!string.IsNullOrEmpty(label))
            {
                if (labelElement.parent == null) Insert(0, labelElement);
                labelElement.AddToClassList("c3-field-label");
                C3UiText.Apply(labelElement, label);
            }
            this.choices = choices;
            index = defaultIndex;
        }

        [UxmlAttribute]
        public List<string> choices { get; set; } = new();

        /// <summary>Shows the dropdown arrow. A static value keeps the box art only.</summary>
        [UxmlAttribute("indicator")]
        public bool Indicator
        {
            get => !ClassListContains("c3-select-no-indicator");
            set => EnableInClassList("c3-select-no-indicator", !value);
        }

        /// <summary>
        /// Browse-only: the popup opens and its items highlight as usual, but
        /// picking one leaves the value alone and raises <see cref="Proposed"/>
        /// with the picked choice instead of a value change. For values the
        /// viewer may see and suggest but not change.
        /// </summary>
        [UxmlAttribute("browse-only")]
        public bool BrowseOnly
        {
            get => browseOnly;
            set => browseOnly = value;
        }

        /// <summary>A choice picked in browse-only mode, other than the value.</summary>
        public event Action<string>? Proposed;

        [UxmlAttribute("text-align")]
        public TextAnchor TextAlign
        {
            get => textAlign;
            set
            {
                textAlign = value;
                if (selectedText != null) selectedText.style.unityTextAlign = value;
            }
        }

        public Func<string, bool>? IsChoiceAvailable { get; set; }

        // A class for a choice's popup item, such as a mark on it, or null.
        public Func<string, string?>? ChoiceClass { get; set; }

        // A button at the end of a choice's row in the open list, such as a
        // saved entry's delete: its art (a btn.<art> material at its own
        // size), its tooltip and what it does; null for none. A click on it
        // closes the list and picks nothing.
        public Func<string, (string Art, string Tooltip, Action Clicked)?>? ChoiceAction { get; set; }

        // Off for choices that read the same in every locale (language
        // endonyms): they are shown as given, never translated.
        public bool TranslateChoices { get; set; } = true;

        // What to show for a choice instead of the choice itself: its key's
        // text in the locale, else the text as given. Choices stay unique
        // values (ids) while labels may repeat.
        public IReadOnlyDictionary<string, (string? Key, string Text)>? ChoiceLabels
        {
            get => choiceLabels;
            set
            {
                choiceLabels = value;
                if (selectedText != null) ApplyChoice(selectedText, this.value);
            }
        }

        // Text shown as is before a choice's label (a bot type's addon), or
        // none.
        public IReadOnlyDictionary<string, string>? ChoicePrefixes
        {
            get => choicePrefixes;
            set
            {
                choicePrefixes = value;
                if (selectedText != null) ApplyChoice(selectedText, this.value);
            }
        }

        // A side's flag before a choice, in its tint, or none (null).
        public Func<string, Color?>? ChoiceFlag { get; set; }

        // Choices from this position on show sorted by their shown text in
        // the UI language's collation; the leading ones keep their place.
        // Display order only: choices and index keep list order. -1 sorts
        // nothing.
        public int SortedFrom { get; set; } = -1;

        public int index
        {
            get => choices.IndexOf(value);
            set => this.value = value >= 0 && value < choices.Count
                ? choices[value]
                : string.Empty;
        }

        public override void SetValueWithoutNotify(string newValue)
        {
            base.SetValueWithoutNotify(newValue);
            if (selectedText == null) return;
            ApplyChoice(selectedText, newValue);
            ApplyFlag(selectedText, newValue);
        }

        private void ApplyChoice(TextElement element, string choice)
        {
            if (choiceLabels != null && choiceLabels.TryGetValue(choice, out (string? Key, string Text) label))
            {
                string prefix = Prefix(choice);
                if (label.Key is { } key) C3UiText.ApplyKey(element, key, label.Text, prefix: prefix);
                else C3UiText.Literal(element, prefix + label.Text);
            }
            else if (!TranslateChoices) C3UiText.Literal(element, choice);
            else C3UiText.Apply(element, choice);
        }

        // What ApplyChoice shows for a choice, through this select's text.
        private string ChoiceText(string choice) =>
            choiceLabels != null && choiceLabels.TryGetValue(choice, out (string? Key, string Text) label)
                ? Prefix(choice) + (label.Key is { } key ? C3UiText.KeyOf(this, key, label.Text) : label.Text)
                : TranslateChoices ? C3UiText.TranslateOf(this, choice) : choice;

        private string Prefix(string choice) =>
            choicePrefixes != null && choicePrefixes.TryGetValue(choice, out string prefix) ? prefix : string.Empty;

        private void ApplyFlag(VisualElement label, string choice)
        {
            VisualElement row = label.parent;
            C3Image? flag = row.Q<C3Image>(className: "c3-select-flag");
            if (ChoiceFlag?.Invoke(choice) is not { } tint)
            {
                flag?.RemoveFromHierarchy();
                row.RemoveFromClassList("c3-select-flagged");
                return;
            }
            if (flag == null)
            {
                flag = new C3Image { Source = "hud-material://customgame.flag.2", pickingMode = PickingMode.Ignore };
                flag.AddToClassList("c3-select-flag");
                row.Insert(row.IndexOf(label), flag);
            }
            flag.Tint = tint;
            row.AddToClassList("c3-select-flagged");
        }

        // The box the list opens under and lines up with, when the select is
        // only part of it; the trigger otherwise.
        public VisualElement? PopupAnchor { get; set; }

        // Its choices are open.
        public bool IsOpen => popup != null;

        private void TogglePopup()
        {
            if (popup != null)
            {
                ClosePopup();
                return;
            }

            if (!enabledInHierarchy || choices.Count == 0 || panel == null)
            {
                return;
            }

            popupHost = GetFirstAncestorOfType<C3Modal>() ??
                GetFirstAncestorOfType<C3ControlsRoot>() ?? panel.visualTree;
            // Layer opening focus may return here after the trigger takes focus.
            popup = new VisualElement { focusable = true, tabIndex = -1 };
            popup.AddToClassList("c3-select-popup");
            PopupTemplate.CloneTree(popup);
            C3ScrollView options = popup.Q<C3ScrollView>("options");
            popupOptionsScroll = options;
            popupOptions.Clear();
            Button? selectedOption = null;
            foreach (string choice in choices)
            {
                string optionValue = choice;
                Button option = CreateOption(optionValue);
                option.clicked += () => PickOption(optionValue);
                popupOptions.Add(option);
                if (optionValue == value)
                {
                    selectedOption = option;
                }
            }

            // Sorted at every opening, so the order follows a language change.
            if (SortedFrom >= 0 && SortedFrom < popupOptions.Count)
            {
                CompareInfo collation = (C3UiText.Of(this)?.Culture ?? C3UiText.CultureOf(C3Runtime.C3SettingsValues.DefaultLocale)).CompareInfo;
                // By the text the options show once the popup is on the panel.
                popupOptions.Sort(SortedFrom, popupOptions.Count - SortedFrom, Comparer<Button>.Create((a, b) =>
                    collation.Compare(ChoiceText((string)a.userData), ChoiceText((string)b.userData), CompareOptions.IgnoreCase)));
            }

            foreach (Button option in popupOptions) options.Add(option);

            options.RegisterCallback<PointerDownEvent>(OnOptionsPointerDown, TrickleDown.TrickleDown);
            popup.RegisterCallback<GeometryChangedEvent>(_ => PositionPopup());
            popup.RegisterCallback<KeyDownEvent>(OnPopupKeyDown, TrickleDown.TrickleDown);
            popup.RegisterCallback<NavigationMoveEvent>(OnPopupNavigationMove,
                TrickleDown.TrickleDown);
            C3Layers.Register(popup, () =>
            {
                ClosePopup();
                return true;
            }, window: false);
            C3Layers.TakeTab(popup, () =>
            {
                ClosePopup();
                return true;
            });
            popup.RegisterCallback<FocusOutEvent>(OnFocusOut);
            popupHost.RegisterCallback<PointerDownEvent>(
                OnHostPointerDown,
                TrickleDown.TrickleDown);
            popupHost.RegisterCallback<PointerMoveEvent>(OnOpeningPointerMove, TrickleDown.TrickleDown);
            popupHost.RegisterCallback<PointerUpEvent>(OnOpeningPointerUp, TrickleDown.TrickleDown);
            popupHost.RegisterCallback<PointerCaptureOutEvent>(OnOpeningCaptureOut);
            popupHost.hierarchy.Add(popup);
            popup.BringToFront();
            PositionPopup();
            positionSchedule = popup.schedule.Execute(PositionPopup).Every(16);
            arrow.Source = "hud-material://combobox.btn.normal";
            (selectedOption ?? popupOptions[0]).Focus();
        }

        private Button CreateOption(string text)
        {
            Button option = new() { userData = text };
            option.AddToClassList(C3UiSounds.SilentClickClass);
            option.AddToClassList("c3-select-option");
            OptionTemplate.CloneTree(option);
            ApplyChoice(option.Q<Label>("label"), text);
            ApplyFlag(option.Q<Label>("label"), text);
            option.SetEnabled(IsChoiceAvailable?.Invoke(text) != false);
            option.EnableInClassList("c3-select-option-selected", text == value);
            if (ChoiceClass?.Invoke(text) is { } choiceClass) option.AddToClassList(choiceClass);
            if (ChoiceAction?.Invoke(text) is { } action)
            {
                option.AddToClassList("c3-select-option-actionable");
                option.Add(ActionButton(action.Art, action.Tooltip, action.Clicked));
            }
            return option;
        }

        private Button ActionButton(string art, string tooltip, Action clicked)
        {
            var button = new Button { tooltip = tooltip, focusable = false };
            button.AddToClassList("c3-select-option-action");
            foreach (string state in new[] { "normal", "hover" })
            {
                var image = new C3Image { Source = $"hud-material://btn.{art}.{state}", pickingMode = PickingMode.Ignore };
                image.AddToClassList("c3-fill");
                image.AddToClassList("c3-select-option-action-" + state);
                button.Add(image);
            }
            button.clicked += () =>
            {
                ClosePopup();
                clicked();
            };
            // The row under it is a choice: its press and release are not the row's.
            button.RegisterCallback<PointerDownEvent>(evt => evt.StopPropagation());
            button.RegisterCallback<PointerUpEvent>(evt => evt.StopPropagation());
            return button;
        }

        /// <summary>An open list has the keyboard: its typing never reaches hotkeys or the chat.</summary>
        public static bool ListHasFocus(Focusable? focused)
        {
            for (VisualElement? current = focused as VisualElement; current != null; current = current.parent)
                if (current.ClassListContains("c3-select-popup") || current is C3Select { popup: not null }) return true;
            return false;
        }

        private void OnPopupKeyDown(KeyDownEvent evt)
        {
            if (char.IsLetterOrDigit(evt.character))
            {
                TypeAhead(evt.character);
                evt.StopPropagation();
                focusController.IgnoreEvent(evt);
                return;
            }

            int delta = evt.keyCode switch
            {
                KeyCode.UpArrow => -1,
                KeyCode.DownArrow => 1,
                KeyCode.Home => -popupOptions.Count,
                KeyCode.End => popupOptions.Count,
                _ => 0
            };
            if (delta == 0 || popupOptions.Count == 0)
            {
                return;
            }

            FocusOption(delta);
            evt.StopPropagation();
            focusController.IgnoreEvent(evt);
        }

        private void OnPopupNavigationMove(NavigationMoveEvent evt)
        {
            if (popupOptions.Count == 0)
            {
                return;
            }

            int delta = evt.direction switch
            {
                NavigationMoveEvent.Direction.Up => -1,
                NavigationMoveEvent.Direction.Down => 1,
                _ => 0
            };
            if (delta == 0)
            {
                return;
            }

            FocusOption(delta);
            evt.StopPropagation();
            focusController.IgnoreEvent(evt);
        }

        private void FocusOption(int delta)
        {
            int current = -1;
            if (focusController?.focusedElement is Button focusedButton)
            {
                current = popupOptions.IndexOf(focusedButton);
            }
            if (current < 0) current = popupOptions.FindIndex(option => option.ClassListContains("c3-select-option-selected"));

            int target = delta == -popupOptions.Count
                ? 0
                : delta == popupOptions.Count
                    ? popupOptions.Count - 1
                    : Mathf.Clamp(current + delta, 0, popupOptions.Count - 1);
            popupOptions[target].Focus();
            popupOptionsScroll?.ScrollToSmoothly(popupOptions[target]);
        }

        // As the original's lists do: keys typed in quick succession match a prefix of
        // the shown text; one key repeated steps through the options it starts.
        private void TypeAhead(char character)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            typed = typed.Length == 0 || now - typedAt > TypeAheadWindow ? character.ToString() : typed + character;
            typedAt = now;
            bool repeat = typed.ToUpperInvariant().Trim(char.ToUpperInvariant(typed[0])).Length == 0;
            string prefix = repeat ? typed[..1] : typed;
            CompareInfo collation = (C3UiText.Of(this)?.Culture ?? C3UiText.CultureOf(C3Runtime.C3SettingsValues.DefaultLocale)).CompareInfo;
            int current = focusController?.focusedElement is Button focused ? popupOptions.IndexOf(focused) : -1;
            if (current < 0) current = popupOptions.FindIndex(option => option.ClassListContains("c3-select-option-selected"));
            int start = repeat || current < 0 ? current + 1 : current;
            for (int i = 0; i < popupOptions.Count; i++)
            {
                Button option = popupOptions[(start + i) % popupOptions.Count];
                if (!option.canGrabFocus ||
                    !collation.IsPrefix(ChoiceText((string)option.userData), prefix, CompareOptions.IgnoreCase)) continue;
                option.Focus();
                popupOptionsScroll?.ScrollToSmoothly(option);
                return;
            }
        }

        private void OnTriggerPointerDown(PointerDownEvent evt)
        {
            if (evt.button != 0) return;
            // The opening release belongs to the dropdown, not the button's Clickable.
            evt.StopImmediatePropagation();
            focusController.IgnoreEvent(evt);
            if (popup != null)
            {
                ClosePopup();
                return;
            }

            TogglePopup();
            if (popupHost == null) return;
            openingPointerId = evt.pointerId;
            popupHost.CapturePointer(openingPointerId);
        }

        private void OnOpeningPointerMove(PointerMoveEvent evt)
        {
            if (evt.pointerId != openingPointerId) return;
            // A release the gesture never saw: no drag, so a later release must not pick.
            if ((evt.pressedButtons & 1) == 0) EndOpeningGesture();
            else (OptionAt(evt.position) ?? trigger).Focus();
            evt.StopPropagation();
            focusController.IgnoreEvent(evt);
        }

        private void OnOpeningPointerUp(PointerUpEvent evt)
        {
            if (evt.pointerId != openingPointerId || evt.button != 0) return;
            Button? option = OptionAt(evt.position);
            EndOpeningGesture();
            evt.StopImmediatePropagation();
            focusController.IgnoreEvent(evt);
            if (option != null) PickOption((string)option.userData);
            else trigger.Focus();
        }

        private Button? OptionAt(Vector2 position)
        {
            if (popupOptionsScroll?.contentViewport.worldBound.Contains(position) != true) return null;
            foreach (Button option in popupOptions)
                if (option.enabledInHierarchy && option.worldBound.Contains(position))
                    return option.Q<Button>(className: "c3-select-option-action")?.worldBound.Contains(position) == true ? null : option;
            return null;
        }

        private void PickOption(string optionValue)
        {
            if (IsChoiceAvailable?.Invoke(optionValue) == false) return;
            if (browseOnly)
            {
                ClosePopup();
                if (optionValue != value) Proposed?.Invoke(optionValue);
                return;
            }

            value = optionValue;
            ClosePopup();
        }

        private void OnOpeningCaptureOut(PointerCaptureOutEvent evt)
        {
            if (evt.pointerId == openingPointerId) EndOpeningGesture();
        }

        private void EndOpeningGesture()
        {
            int pointerId = openingPointerId;
            openingPointerId = -1;
            if (pointerId >= 0 && popupHost?.HasPointerCapture(pointerId) == true)
                popupHost.ReleasePointer(pointerId);
        }

        // The scroller's buttons, track and thumb take no focus, so a press on
        // them blurs focus, and clicking into the popup layer focuses the popup,
        // which cannot hold it either: focus drops to nothing and the popup
        // closes on focus out. Runs after the layer's own press handling.
        private void OnOptionsPointerDown(PointerDownEvent evt)
        {
            if (popup == null || evt.target is not VisualElement target ||
                (target.GetFirstOfType<Button>() is { } pressed && popupOptions.Contains(pressed))) return;
            focusController.IgnoreEvent(evt);
            if (focusController.focusedElement is VisualElement focused && popup.Contains(focused)) return;
            Button? landing = popupOptions.Find(option =>
                option.canGrabFocus && option.ClassListContains("c3-select-option-selected"))
                ?? popupOptions.Find(option => option.canGrabFocus);
            landing?.Focus();
        }

        private void OnHostPointerDown(PointerDownEvent evt)
        {
            VisualElement? target = evt.target as VisualElement;
            if (popup == null || target == null || target == popup || popup.Contains(target) ||
                target == trigger || trigger.Contains(target)) return;
            ClosePopup();
        }

        private void OnFocusOut(FocusOutEvent evt)
        {
            VisualElement? related = evt.relatedTarget as VisualElement;
            if (popup == null || openingPointerId >= 0 || (related != null &&
                (related == this || related == popup || Contains(related) || popup.Contains(related))))
            {
                return;
            }

            schedule.Execute(() =>
            {
                if (openingPointerId >= 0) return;
                if (popup == null || focusController?.focusedElement is not VisualElement focused ||
                    (focused != this && focused != popup && !Contains(focused) && !popup.Contains(focused)))
                {
                    ClosePopup(restoreFocus: false);
                }
            });
        }

        private void PositionPopup()
        {
            if (popup == null || popupHost == null)
            {
                return;
            }

            Rect hostBounds = popupHost.worldBound;
            Rect anchor = (PopupAnchor ?? trigger).worldBound;
            // Popups live outside the scaled control hierarchy. Match the trigger's
            // world scale, then convert placement back into the popup host's space.
            float anchorScale = trigger.worldTransform.lossyScale.x;
            float relativeScale = anchorScale / popupHost.worldTransform.lossyScale.x;
            // At least the trigger's width; a longer choice widens the list.
            float width = Mathf.Max(anchor.width, float.IsNaN(popup.resolvedStyle.width) ? 0f : popup.resolvedStyle.width * anchorScale);
            float below = Mathf.Max(0, hostBounds.yMax - anchor.yMax);
            float above = Mathf.Max(0, anchor.yMin - hostBounds.yMin);
            float height = popup.resolvedStyle.height * anchorScale;
            bool placeAbove = height > below && above > below;
            float y = placeAbove
                ? Mathf.Max(hostBounds.yMin, anchor.yMin - height)
                : anchor.yMax;
            float x = Mathf.Clamp(anchor.xMin, hostBounds.xMin, hostBounds.xMax - width);
            float availableHeight = placeAbove ? above : below;

            popup.style.transformOrigin = new TransformOrigin(0, 0);
            popup.style.scale = new Scale(new Vector2(relativeScale, relativeScale));
            popup.style.width = StyleKeyword.Auto;
            popup.style.minWidth = anchor.width / anchorScale;
            popup.style.maxHeight = Mathf.Min(320, availableHeight / anchorScale);
            Vector2 localPosition = popupHost.WorldToLocal(new Vector2(x, y));
            popup.style.left = localPosition.x;
            popup.style.top = localPosition.y;
        }

        private void ClosePopup(bool restoreFocus = true)
        {
            if (popup == null)
            {
                return;
            }


            EndOpeningGesture();
            if (popupHost != null)
            {
                popupHost.UnregisterCallback<PointerMoveEvent>(OnOpeningPointerMove, TrickleDown.TrickleDown);
                popupHost.UnregisterCallback<PointerUpEvent>(OnOpeningPointerUp, TrickleDown.TrickleDown);
                popupHost.UnregisterCallback<PointerCaptureOutEvent>(OnOpeningCaptureOut);
                popupHost.UnregisterCallback<PointerDownEvent>(
                    OnHostPointerDown,
                    TrickleDown.TrickleDown);
            }

            positionSchedule?.Pause();
            positionSchedule = null;
            if (popup.parent != null)
                popup.RemoveFromHierarchy();
            popup = null;
            popupHost = null;
            popupOptionsScroll = null;
            popupOptions.Clear();
            typed = string.Empty;
            arrow.Source = "hud-material://combobox.btn.normal";
            if (restoreFocus && trigger.panel != null && trigger.enabledInHierarchy)
            {
                trigger.Focus();
            }
        }

        private static VisualTreeAsset TriggerTemplate =>
            Resources.Load<VisualTreeAsset>("C3Select")
            ?? throw new InvalidOperationException("C3Select.uxml is missing.");

        private static VisualTreeAsset PopupTemplate =>
            Resources.Load<VisualTreeAsset>("C3SelectPopup")
            ?? throw new InvalidOperationException("C3SelectPopup.uxml is missing.");

        private static VisualTreeAsset OptionTemplate =>
            Resources.Load<VisualTreeAsset>("C3SelectOption")
            ?? throw new InvalidOperationException("C3SelectOption.uxml is missing.");
    }
}
