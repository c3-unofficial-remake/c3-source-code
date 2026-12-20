// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Runtime;
using C3UI.Controls;
using C3UI.Controls.Hud;
using C3UI.Controls.UnitControl;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.InputSystem;

namespace C3UI.Screens.UnitControl
{
    public sealed class UnitControlPresenter : IDisposable
    {
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] ResourceNames = { "wood", "food", "stone", "gold", "iron", "coal" };
        internal readonly C3HudLayout hud;
        private const int Rows = 3;
        private readonly C3UnitControl selection = new() { name = "selected-unit" };
        private readonly C3Tooltip tooltip = new();
        private readonly C3Input marketSellAmount = new() { name = "market-sell-amount" };
        private bool editingMarketAmount;
        // One slot per shown cell, row-major across the panel's columns and
        // kept for wider panels; commands map onto cells by their authored
        // row-major coordinates.
        internal readonly List<C3CommandSlot> cellSlots = new();
        private int authoredColumns;
        private int columns;
        private bool IsRoster => !state.ShowSelectedUnitInfo;
        private readonly List<IDisposable> tooltipBindings = new();
        private readonly List<Func<C3TooltipContent?>> tooltipContents = new();
        private readonly Dictionary<C3UnitStat, Func<C3TooltipContent?>> statTooltipContents = new();
        private UnitControlActions? actions;
        internal UnitControlState state = UnitControlState.Empty();
        private string selectedCommandId = string.Empty;
        private readonly HashSet<string> markedTypes = new(StringComparer.Ordinal);
        private C3MinimapElement? minimap;
        private C3MinimapState? minimapState;
        private int minimapPointerId = -1;
        private HudStatusState status;
        private readonly C3CommandSet chatCommands;
        private int sampledFrame = -1;
        private double sampledAt;
        private int? framesPerSecond;

        private readonly C3Process process;
        private readonly C3UiText text;

        public UnitControlPresenter(
            C3Process process,
            C3UiText text,
            C3HudLayout hud,
            UnitControlActions? actions)
        {
            this.hud = hud;
            this.actions = actions;
            this.process = process;
            this.text = text;
            chatCommands = C3CommandSet.Create(C3CommandSide.Client, "/", text.Key,
                (name, arguments) => this.actions?.SendServerCommand(name, arguments));
            marketSellAmount.AddToClassList("c3-market-amount");
            marketSellAmount.RegisterValueChangedCallback(evt =>
            {
                long amount = 0;
                bool hasDigits = false;
                foreach (char digit in evt.newValue)
                {
                    if (digit is < '0' or > '9') continue;
                    hasDigits = true;
                    amount = Math.Min(amount * 10 + digit - '0', int.MaxValue);
                }
                marketSellAmount.SetValueWithoutNotify(hasDigits ? amount.ToString(CultureInfo.InvariantCulture) : string.Empty);
                this.actions?.SelectCommand("market:set", new UnitControlCommand(UnitControlCommandKind.Market,
                    "set:" + amount.ToString(CultureInfo.InvariantCulture)), new UnitControlCommandInput(0, EventModifiers.None));
            });
            marketSellAmount.RegisterCallback<FocusInEvent>(_ =>
            {
                editingMarketAmount = true;
                marketSellAmount.AddToClassList("c3-market-amount-focused");
            });
            marketSellAmount.RegisterCallback<FocusOutEvent>(_ =>
            {
                editingMarketAmount = false;
                marketSellAmount.RemoveFromClassList("c3-market-amount-focused");
                Apply(state);
            });
            hud.Selection.Add(selection);
            hud.Selection.RegisterCallback<GeometryChangedEvent>(OnHudGeometryChanged);
            hud.Menu.clicked += OpenMenu;
            hud.Chat.MessageSubmitted += SubmitChat;
            chatCommands.Register(C3Command.Toggle("freecamera", "ui.chat.command.freecamera",
                "Toggles unrestricted camera movement in the editor or a match with cheats",
                () => this.actions?.FreeCameraEnabled == true,
                on => this.actions?.SetFreeCamera(on), () => this.actions?.CanUseFreeCamera == true));
            chatCommands.Register(new C3Command("pause", C3CommandSide.Client, "ui.chat.command.pause",
                "Pauses the match, as the Pause key does", _ => this.actions?.SetPaused(true)));
            chatCommands.Register(new C3Command("resume", C3CommandSide.Client, "ui.chat.command.resume",
                "Resumes the match, as the Pause key does", _ => this.actions?.SetPaused(false)));
            chatCommands.Register(new C3Command("cheats", C3CommandSide.Client, "ui.chat.command.cheats",
                "Opens the cheats window in a match with cheats", _ => this.actions?.OpenCheats())
            {
                Available = () => this.actions?.CanOpenCheats == true
            });
            chatCommands.Register(new C3Command("exec", C3CommandSide.Client, "ui.chat.command.exec",
                "Runs a line of Luau or a script file in the match's client scripts, in a development build or a match with cheats",
                call =>
                {
                    if (this.actions?.CanExecute != true)
                        throw new C3CommandFailed(() => text.Key("ui.chat.command.exec.refused",
                            "/exec runs only in a development build or a match with cheats."));
                    this.actions.Execute(call.Line, call.Reply, call.Fail);
                })
            {
                TakesLine = true,
                UsageText = "<code> | <file.luau> | <@alias/module>"
            });
            chatCommands.Register(new C3Command("stop", C3CommandSide.Client, "ui.chat.command.stop",
                "Stops the scenario playing and goes back where it was started from",
                _ => this.actions?.StopScenario()));
            chatCommands.Register(C3Command.Toggle("fps", "ui.chat.command.fps",
                "Shows or hides the frame rate beside the game time",
                () => process.Settings.Current.ShowFps,
                on => SaveReadouts(on, process.Settings.Current.ShowPing, process.Settings.Current.ShowTick)));
            chatCommands.Register(C3Command.Toggle("ping", "ui.chat.command.ping",
                "Shows or hides the round trip to the server beside the game time",
                () => process.Settings.Current.ShowPing,
                on => SaveReadouts(process.Settings.Current.ShowFps, on, process.Settings.Current.ShowTick)));
            chatCommands.Register(C3Command.Toggle("tick", "ui.chat.command.tick",
                "Shows or hides the server tick rate, simulation time and busiest systems",
                () => process.Settings.Current.ShowTick,
                on => SaveReadouts(process.Settings.Current.ShowFps, process.Settings.Current.ShowPing, on)));
            chatCommands.Register(SpeedCommand(text, () => this.actions?.MatchSpeed ?? C3MatchSpeeds.RealTime,
                () => this.actions?.MatchPresets ?? C3MatchPresets.None, speed => this.actions?.RequestMatchSpeed(speed)));
            C3ServerCommands.Register(chatCommands, null);
            hud.Chat.Commands = chatCommands;
            hud.Chat.CanChatToAllies = CanChatToTeam;
            hud.Chat.Pinned = process.Settings.Current.ChatPinned;
            hud.Chat.PinnedChanged += SaveChatPinned;
            C3SettingsValues saved = process.Settings.Current;
            hud.Chat.Size = saved.ChatWidth > 0 && saved.ChatHeight > 0
                ? new Vector2(saved.ChatWidth, saved.ChatHeight)
                : null;
            hud.Chat.SizeChanged += SaveChatSize;
            process.Settings.Changed += ShowReadouts;
            ShowReadouts();
            hud.Status.IdlePeasantsClicked += SelectIdlePeasants;
            hud.Status.IdleMinesClicked += SelectIdleMines;
            hud.Formations.Clicked += SelectFormation;
            hud.ControlGroups.GroupClicked += SelectControlGroup;
            hud.ControlGroups.TypeClicked += SelectControlGroupType;
            hud.Plans.Clicked += ChangePlan;
            hud.Plans.Wheeled += CountPlan;
            hud.Plans.CellAdded += BindPlanTooltip;
            int planCell = 0;
            foreach (C3CommandSlot cell in hud.Plans.Cells) BindPlanTooltip(planCell++, cell);
            selection.Portrait.Clicked += CentreSelection;
            hud.Notifications.PlaceClicked += MoveCameraToPlace;
            process.Settings.HelpersChanged += ShowPlaces;
            ShowPlaces();
            BindStats(selection.PrimaryStats);
            BindStats(selection.ProtectionStats);
            OfferPings();
            tooltipBindings.Add(tooltip.Bind(hud.Status.ObjectivesButton, () =>
                string.IsNullOrEmpty(hud.Status.ObjectivesTooltip) ? null : C3TooltipContent.Text(hud.Status.ObjectivesTooltip)));
            tooltipBindings.Add(tooltip.Bind(hud.Status.Q("idle-peasants"), () =>
                C3TooltipContent.Text(text.Key("control.btn.idlepeasants", "Idle peasants"))));
            tooltipBindings.Add(tooltip.Bind(hud.Status.Q("idle-mines"), () =>
                C3TooltipContent.Text(text.Key("control.btn.idlemines", "Idle mines"))));
            tooltipBindings.Add(tooltip.Bind(hud.Formations.Toggle, () => C3TooltipContent.Text(text.Key("ui.selection.squads_toggle",
                "Your squads. Unfolding them folds the control groups."))));
            tooltipBindings.Add(tooltip.Bind(hud.ControlGroups.Toggle, () => C3TooltipContent.Text(text.Key("ui.selection.control_groups_toggle",
                "Your control groups. Unfolding them folds the squads."))));
            tooltipBindings.Add(tooltip.Bind(hud.Plans.Toggle, () => C3TooltipContent.Text(text.Key("ui.selection.plans_toggle",
                "Fold or unfold the plan queue. Turn the wheel here to scroll a long queue."))));
            tooltipBindings.Add(tooltip.Bind(hud.Home.Icon, () =>
                C3TooltipContent.Text(text.Key("resourcepanel.populationlimit", "Population limit"))));
            VisualElement surface = hud.Minimap.MapSurface;
            surface.pickingMode = PickingMode.Position;
            surface.RegisterCallback<PointerDownEvent>(OnMinimapDown);
            surface.RegisterCallback<PointerMoveEvent>(OnMinimapMove);
            surface.RegisterCallback<PointerUpEvent>(OnMinimapUp);
            surface.RegisterCallback<PointerCancelEvent>(OnMinimapCancel);
            surface.RegisterCallback<PointerCaptureOutEvent>(OnMinimapCaptureOut);
        }

        public C3UnitControl Selection => selection;
        public C3Tooltip Tooltip => tooltip;

        private void OnHudGeometryChanged(GeometryChangedEvent _) => Apply(state);

        // /speed shows the match speed; /speed with a preset or a factor,
        // clamped to C3MatchSpeeds, asks the server for it. The server
        // refuses it as it refuses the speed keys, and the match notices
        // tell either outcome.
        public static C3Command SpeedCommand(C3UiText uiText, Func<float> speed, Func<C3MatchPresets> presets,
            Action<float> request)
        {
            IEnumerable<string> Names() => presets().Speeds.Rows.Select(preset => preset.Id);
            return new C3Command("speed", C3CommandSide.Client, "ui.chat.command.speed",
                "Shows the game speed, or asks to change it to a preset or a factor", call =>
                {
                    if (!call.Has(0))
                    {
                        float now = speed();
                        C3MatchPresets held = presets();
                        call.Reply(() => C3MatchSpeedText.Describe(uiText, now, held));
                        return;
                    }

                    string text = call.Word(0).ToLowerInvariant();
                    if (presets().Speeds.Find(text) is { } preset) request(preset.Speed);
                    else if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float factor) &&
                             float.IsFinite(factor))
                        request(Math.Clamp(factor, C3MatchSpeeds.Minimum, C3MatchSpeeds.Maximum));
                    else throw call.Usage();
                }, C3CommandArgument.Word("preset|factor", Names, optional: true));
        }

        // Screen input resolves to semantic command identity or map UV, not a
        // cell index or pixel coordinate that changes with panel layout/scale.
        public C3UiPointerTarget? PointerTarget(Vector2 screenPosition)
        {
            IPanel? panel = hud.panel;
            if (panel == null) return null;
            Vector2 point = C3UiPointer.PanelPoint(panel, screenPosition, Camera.main);
            VisualElement? element = panel.GetCapturingElement(PointerId.mousePointerId) as VisualElement;
            if (element == null || !hud.Contains(element)) element = panel.Pick(point);
            for (; element != null && (element == hud || hud.Contains(element)); element = element.parent)
            {
                if (element == hud.Minimap.MapSurface) return new C3UiPointerTarget.Minimap(MinimapPosition(point));
                if (element is not C3CommandSlot slot) continue;
                int cell = cellSlots.IndexOf(slot);
                if (cell < 0 || !TryCommandAt(cell, out int index)) continue;
                UnitControlCommandState command = state.Commands[index];
                if (!command.Visible || string.IsNullOrWhiteSpace(command.Id)) return null;
                Rect bounds = slot.worldBound;
                return new C3UiPointerTarget.Command(command.Id, new Vector2(
                    Mathf.InverseLerp(bounds.xMin, bounds.xMax, point.x),
                    Mathf.InverseLerp(bounds.yMin, bounds.yMax, point.y)));
            }
            return null;
        }

        // The panel point a recorded target names on this layout: the same
        // spot within the command's slot, or on the minimap's map.
        public Vector2? PanelPoint(C3UiPointerTarget target)
        {
            if (target is C3UiPointerTarget.Minimap)
            {
                // A point outside a zoomed minimap's view is not on it.
                Vector2 shown = minimap?.ToElement(target.Position) ?? target.Position;
                return shown is { x: >= 0f and <= 1f, y: >= 0f and <= 1f }
                    ? Within(hud.Minimap.MapSurface, new Vector2(shown.x, 1 - shown.y))
                    : null;
            }
            if (target is not C3UiPointerTarget.Command command) return null;
            for (int cell = 0; cell < cellSlots.Count; cell++)
                if (TryCommandAt(cell, out int index) && state.Commands[index].Visible &&
                    state.Commands[index].Id == command.CommandId) return Within(cellSlots[cell], target.Position);
            return null;
        }

        private static Vector2? Within(VisualElement element, Vector2 position) =>
            element.panel != null && element.worldBound.width > 0
                ? element.worldBound.min + Vector2.Scale(element.worldBound.size, position) : null;

        // Selections alternate between command panels of different widths;
        // a cell keeps its slot, so a new panel restyles only what changed
        // instead of re-creating slots.
        private C3CommandSlot CellSlot(int cell)
        {
            while (cellSlots.Count <= cell)
            {
                int key = cellSlots.Count;
                var slot = new C3CommandSlot { name = "command-slot-" + key };
                slot.PrimaryClicked += (modifiers, clickCount) => ActivateCell(key,
                    new UnitControlCommandInput(mouseButton: 0, CurrentModifiers(modifiers, process.Hotkeys.MacOS, click: true), clickCount));
                slot.SecondaryClicked += (modifiers, clickCount) => ActivateCell(key,
                    new UnitControlCommandInput(mouseButton: 1, CurrentModifiers(modifiers, process.Hotkeys.MacOS, click: true), clickCount));
                slot.MiddleClicked += _ => PlanCell(key);
                C3UI.Scripting.C3UiCells.Set(slot, (button, modifiers, clicks) =>
                {
                    // The middle button adds the cell to the plan queue, as the pointer's does.
                    if (button == 2) PlanCell(key);
                    else if (TryCommandAt(key, out int index)) ActivateSlot(index, new UnitControlCommandInput(button, modifiers, clicks));
                });
                cellSlots.Add(slot);
                selection.Add(slot);
                Func<C3TooltipContent?> content = () =>
                    TryCommandAt(key, out int index) ? SlotTooltip(state.Commands[index]) : null;
                tooltipContents.Add(content);
                tooltipBindings.Add(tooltip.Bind(slot, content));
            }

            return cellSlots[cell];
        }

        private C3MinimapPlayer? OwnerOf(UnitControlCommandState command)
        {
            if (command.Owner.IsValid && minimapState != null)
                foreach (C3MinimapPlayer player in minimapState.Players)
                    if (player.Slot == command.Owner.Value) return player;
            return null;
        }

        private C3TooltipContent? SlotTooltip(UnitControlCommandState command)
        {
            C3TooltipContent? content = TooltipFor(command);
            if (content == null || OwnerOf(command) is not { } owner) return content;
            var notes = new List<string>(content.Notes) { C3Tooltip.Escape(owner.Name) };
            return new C3TooltipContent(content.Title, content.Hotkey, content.Costs,
                content.Description, content.Requirements, content.Error, notes);
        }

        // An enabled command with a hotkey names it; the others show their details.
        internal static C3TooltipContent? TooltipFor(UnitControlCommandState command)
        {
            if (!command.Visible || string.IsNullOrEmpty(command.Title) && command.Tooltip == null) return null;
            C3TooltipContent content = command.Tooltip ?? C3TooltipContent.Text(command.Title ?? string.Empty);
            return new C3TooltipContent(content.Title, command.Shortcut, content.Costs,
                content.Description, content.Requirements, content.Error);
        }

        private bool TryCommandAt(int cell, out int index)
        {
            index = -1;
            if (columns == 0) return false;
            int column = cell % columns;
            if (IsRoster && cell < 2 * columns)
            {
                index = cell;
                return true;
            }
            index = cell / columns * authoredColumns + column;
            return column < authoredColumns && index < state.Commands.Count;
        }

        // As in the original, the cells are as wide as the rightmost shown
        // column, gaps included, with no minimum; authored row-major
        // coordinates keep academy columns beyond eight.
        internal static int CommandColumns(IReadOnlyList<UnitControlCommandState> commands, int maximum)
        {
            int authored = commands.Count / Rows;
            int columns = 0;
            for (int index = 0; index < authored * Rows; index++)
            {
                if (commands[index].Visible) columns = Math.Max(columns, index % authored + 1);
            }

            return Math.Min(columns, maximum);
        }

        internal int CellOf(int index)
        {
            if (IsRoster && index < 2 * authoredColumns) return index < 2 * columns ? index : -1;
            int column = index % authoredColumns;
            return column < columns ? index / authoredColumns * columns + column : -1;
        }

        // Alt (the ping key) and a left click ping the cell's action instead
        // of acting; Ctrl with it keeps the cell's own Ctrl+Alt meaning.
        private void ActivateCell(int cell, UnitControlCommandInput input)
        {
            if (!TryCommandAt(cell, out int index)) return;
            if (input.IsPrimary && (input.Modifiers & EventModifiers.Control) == 0 && actions?.PingHeld == true)
            {
                UnitControlCommandState command = state.Commands[index];
                if (command.Id is { Length: > 0 }) actions.PingCommand(command);
                return;
            }
            ActivateSlot(index, input);
        }

        // The parts of the HUD that ping what they show: with the ping key
        // held, a left click on one pings instead of acting. target names
        // the part, so a reader's click on the ping's line can outline its
        // own; null for one no line points back at.
        private readonly List<(VisualElement Element, Func<string?> Target, Action Ping, VisualElement? Within)> offers = new();
        // The press that pinged, then its click: neither reaches the part.
        private bool pingPressed, pingReleased;

        // within: an element whose height the outline keeps to, for a part
        // whose hit area reaches past what it draws.
        internal void Offer(VisualElement element, Func<string?> target, Action ping, VisualElement? within = null)
        {
            element.pickingMode = PickingMode.Position;
            offers.Add((element, target, ping, within));
        }

        private void OfferPing(PointerDownEvent evt)
        {
            pingPressed = pingReleased = false;
            if (evt.button != 0 || actions?.PingHeld != true) return;
            for (VisualElement? element = evt.target as VisualElement; element != null; element = element.parent)
                foreach (var offer in offers)
                {
                    if (offer.Element != element) continue;
                    offer.Ping();
                    pingPressed = true;
                    evt.StopPropagation();
                    return;
                }
        }

        // The press that pinged keeps its release and the click it makes
        // from the part; the next press clears what a release elsewhere left.
        private void SwallowPinged(EventBase evt)
        {
            if (evt is PointerUpEvent && pingPressed)
            {
                pingPressed = false;
                pingReleased = true;
                evt.StopPropagation();
            }
            else if (evt is ClickEvent && pingReleased)
            {
                pingReleased = false;
                evt.StopPropagation();
            }
        }

        // Outlines, for a while, the cell of this id or the part of the HUD of
        // this target.
        internal void Highlight(string target)
        {
            foreach (var offer in offers)
                if (offer.Target() == target)
                {
                    hud.PingOutline.Show(() => offer.Target() == target ? offer.Element : null, offer.Within);
                    return;
                }
            hud.PingOutline.Show(() => Cell(target));
        }

        private VisualElement? Cell(string commandId)
        {
            for (int index = 0; index < state.Commands.Count; index++)
                if (state.Commands[index].Id == commandId && CellOf(index) is var cell and >= 0 && cell < cellSlots.Count)
                    return cellSlots[cell];
            return null;
        }

        private void OfferPings()
        {
            hud.RegisterCallback<PointerDownEvent>(OfferPing, TrickleDown.TrickleDown);
            hud.RegisterCallback<PointerUpEvent>(SwallowPinged, TrickleDown.TrickleDown);
            hud.RegisterCallback<ClickEvent>(SwallowPinged, TrickleDown.TrickleDown);
            for (int index = 0; index < ResourceNames.Length; index++)
            {
                int resource = index;
                var kind = (C3World.C3ResourceKind)Enum.Parse(typeof(C3World.C3ResourceKind), ResourceNames[index], true);
                string topic = C3World.C3PingTopics.Resource(kind);
                Offer(hud.ResourcesPanel.Q("resource-" + ResourceNames[index]), () => topic, () =>
                {
                    (int gatherers, int consumers) = Gatherers(resource);
                    actions?.PingInfo(topic, state.Resources[resource],
                        new[] { (uint)Math.Max(0, gatherers), (uint)Math.Max(0, consumers) }, aboutSelection: false);
                }, hud.ResourcesPanel.Q<Label>(className: "c3-resource-" + ResourceNames[index]));
            }
            Offer(hud.Home.Icon, () => C3World.C3PingTopics.Population, () => actions?.PingInfo(C3World.C3PingTopics.Population,
                string.Empty, new[] { (uint)Math.Max(0, status.Population), (uint)Math.Max(0, status.Housing) }, aboutSelection: false));
            Offer(hud.Status.Q("idle-peasants"), () => C3World.C3PingTopics.IdlePeasants, () => actions?.PingInfo(
                C3World.C3PingTopics.IdlePeasants, string.Empty, new[] { (uint)Math.Max(0, status.IdlePeasants) }, false));
            Offer(hud.Status.Q("idle-mines"), () => C3World.C3PingTopics.IdleMines, () => actions?.PingInfo(
                C3World.C3PingTopics.IdleMines, string.Empty, new[] { (uint)Math.Max(0, status.IdleMines) }, false));
            foreach (C3UnitStat stat in selection.PrimaryStats.Concat(selection.ProtectionStats))
            {
                C3UnitStat shown = stat;
                // A stat goes by its hint's key, which names it in each
                // reader's language.
                Offer(shown, () => shown.style.visibility == Visibility.Hidden || shown.Hint.Length == 0
                    ? null : C3World.C3PingTopics.Stat(shown.Hint), () =>
                    {
                        if (shown.style.visibility != Visibility.Hidden && shown.Hint.Length > 0)
                            actions?.PingInfo(C3World.C3PingTopics.Stat(shown.Hint), shown.Zero ? "0" : shown.Text,
                                Array.Empty<uint>(), true);
                    });
            }
            Offer(selection.Portrait, () => null, () => actions?.PingSelection());
        }

        private (int Gatherers, int Consumers) Gatherers(int resource) => resource switch
        {
            0 => (status.WoodGatherers, 0),
            1 => (status.FoodGatherers, 0),
            2 => (status.StoneGatherers, 0),
            3 => (status.GoldGatherers, status.GoldConsumers),
            4 => (status.IronGatherers, status.IronConsumers),
            5 => (status.CoalGatherers, status.CoalConsumers),
            _ => throw new ArgumentOutOfRangeException(nameof(resource))
        };

        public void SetActions(UnitControlActions targetActions) => actions = targetActions;

        // A middle click plans the cell's unit, building or research, a
        // building's own upgrade included, even one the player cannot pay for
        // or open yet.
        private void PlanCell(int cell)
        {
            if (!TryCommandAt(cell, out int index)) return;
            UnitControlCommandState command = state.Commands[index];
            if (!command.Visible || !command.Interactive || !command.Plannable || actions?.Plans is not { } plans) return;
            // A save keeps only so many items: past that the queue says so
            // rather than losing the tail later.
            if (!plans.Add(command.Command) && plans.Full)
                hud.Chat.AddNotice(text.Key("ui.selection.plans_full", "The plan queue is full."));
        }

        // On a plan item: a click makes one as its unit control cell would,
        // so the queue doubles as a shortcut, and Ctrl pins; a right click
        // takes one off, Shift five, dropping it at none; a middle click
        // drops it. The wheel counts it.
        private void ChangePlan(int index, int button, EventModifiers modifiers)
        {
            if (actions?.Plans is not { } plans || index >= plans.Items.Count) return;
            modifiers = CurrentModifiers(modifiers, process.Hotkeys.MacOS, click: true);
            // A click with the ping key held is the ping's.
            if (actions.PingHeld)
            {
                C3PlanItem plan = plans.Items[index];
                if (button == 0 && index < hud.Plans.Items.Count)
                    actions.PingPlan(plan.Command, hud.Plans.Items[index].Title,
                        plan.Countable && !plan.Pinned ? (uint)plan.Count : 0);
                return;
            }
            // Alt+click neither acts nor counts where no ping is sent.
            if ((modifiers & EventModifiers.Alt) != 0) return;
            int amount = (modifiers & EventModifiers.Shift) != 0 ? 5 : 1;
            bool control = (modifiers & EventModifiers.Control) != 0;
            if (button == 2) plans.Drop(index);
            else if (button == 1) { if (!control) plans.Decrease(index, amount); }
            else if (control) plans.TogglePin(index);
            else actions.MakePlanned(plans.Items[index].Command);
        }

        // A notch up plans one more, down one fewer; Shift five.
        private void CountPlan(int index, int notches, EventModifiers modifiers)
        {
            if (actions?.Plans is not { } plans) return;
            modifiers = CurrentModifiers(modifiers, process.Hotkeys.MacOS);
            int amount = (modifiers & EventModifiers.Shift) != 0 ? 5 : 1;
            if (notches > 0) plans.Increase(index, amount);
            else plans.Lower(index, amount);
        }

        private void BindPlanTooltip(int index, C3CommandSlot cell) =>
            tooltipBindings.Add(tooltip.Bind(cell, () =>
                index < hud.Plans.Items.Count ? hud.Plans.Items[index].Tooltip : null));
        public bool HasSelectedCommand => !string.IsNullOrEmpty(selectedCommandId);
        public string SelectedCommandId => selectedCommandId;

        public Rect MinimapView => minimap?.OwnView ?? new Rect(0f, 0f, 1f, 1f);
        public void FollowMinimap(Rect? view) => minimap?.Follow(view);

        public void ConfigureMinimap(C3MinimapState state)
        {
            minimap?.Dispose();
            minimap?.RemoveFromHierarchy();
            if (minimapState != null)
            {
                minimapState.PlayersChanged -= ShowMinimapPlayers;
                minimapState.CountdownsChanged -= ShowMinimapCountdowns;
            }
            minimapState = state;
            state.PlayersChanged += ShowMinimapPlayers;
            state.CountdownsChanged += ShowMinimapCountdowns;
            minimap = new C3MinimapElement(state, C3MinimapLayers.All & ~C3MinimapLayers.Starts, process,
                matchAssets: hud.AssetProvider);
            hud.Minimap.MapSurface.Add(minimap);
            minimap.ZoomFrom(hud.Minimap.MapSurface);
            hud.Minimap.Winter = state.Winter;
            ShowMinimapPlayers();
        }

        private void ShowMinimapPlayers()
        {
            if (minimapState != null)
            {
                hud.Minimap.SetPlayers(process, minimapState.Players, minimapState.Palette, minimapState.PaletteNames);
                hud.Minimap.OwnColor = minimapState.OwnColor is not { } own ? null
                    : minimapState.Palette is { } palette ? C3Objects.C3PlayerColors.In(palette, own)
                    : C3Objects.C3PlayerColors.Of(process, own);
            }
            ShowMinimapCountdowns();
            Apply(state);
        }

        private void ShowMinimapCountdowns()
        {
            hud.Minimap.SetPeaceSeconds(minimapState?.PeaceSeconds ?? 0);
            hud.Minimap.SetTimeLeftSeconds(minimapState?.TimeLeftSeconds ?? 0);
        }

        // A spectator's HUD has no resource bar and no population counter.
        // side: whether a country's population and idle buttons apply, none
        // for a spectator watching everyone.
        public void ShowEconomy(bool visible, bool side = true)
        {
            DisplayStyle display = visible ? DisplayStyle.Flex : DisplayStyle.None;
            DisplayStyle sideDisplay = visible && side ? DisplayStyle.Flex : DisplayStyle.None;
            if (hud.ResourcesPanel.style.display == display && hud.Home.style.display == sideDisplay &&
                hud.Status.style.display == sideDisplay) return;
            hud.ResourcesPanel.style.display = display;
            hud.Home.style.display = sideDisplay;
            hud.Status.style.display = sideDisplay;
        }

        public void ShowGameSeconds(int seconds) =>
            hud.Minimap.Status = $"{text.Key("minimap.info.time", "Game time:")} {C3MinimapControl.FormatTime(seconds)}";

        public void ApplyStatus(HudStatusState nextStatus)
        {
            status = nextStatus;
            // The original's resource panel line and minimap label (misc.txt,
            // gui.txt). At the limit, which holds back every unit a building
            // would start, the icon blinks and the count turns red.
            bool exhausted = status.Population >= status.Housing;
            string population = status.Population.ToString();
            hud.Home.Count = (exhausted
                    ? text.Key("resourcepanel.farmsnotenough", "%farmused% out of %farmexist%")
                    : text.Key("resourcepanel.farms", "%farmused% out of %farmexist%"))
                .Replace("%farmused%", exhausted ? $"<color={C3TextColors.Negative}>{population}</color>" : population)
                .Replace("%farmexist%", status.Housing.ToString());
            hud.Home.Exhausted = exhausted;
            hud.Status.SetCounts(status.IdlePeasants, status.IdleMines);
            ShowGameSeconds(status.GameSeconds);
            SampleFrameRate();
            ShowReadouts();
            ApplyResources();
        }

        // Frames between two status refreshes, so the readout costs nothing per frame.
        private void SampleFrameRate()
        {
            int frame = Time.frameCount;
            double now = Time.realtimeSinceStartupAsDouble;
            if (sampledFrame >= 0 && now > sampledAt)
                framesPerSecond = (int)Math.Round((frame - sampledFrame) / (now - sampledAt));
            sampledFrame = frame;
            sampledAt = now;
        }

        private void ShowReadouts()
        {
            C3SettingsValues settings = process.Settings.Current;
            // The original's minimap info caption ("FPS=") and room list
            // caption, spaced like the game time.
            string? fps = settings.ShowFps
                ? text.Key("minimap.info.fps", "FPS=").TrimEnd('=', ' ') + " " + (framesPerSecond?.ToString() ?? "–")
                : null;
            string? ping = settings.ShowPing
                ? text.Key("internet.ping", "Ping") + " " +
                  (status.PingMilliseconds is { } milliseconds ? milliseconds + " ms" : "–")
                : null;
            hud.Minimap.SetReadouts(fps, ping, settings.ShowTick ? status.TickStatistics ?? "Tick –" : null);
        }

        private bool CanChatToTeam() => actions?.CanChatToTeam == true;

        private void SaveChatPinned(bool pinned)
        {
            C3SettingsValues values = process.Settings.Current;
            values.ChatPinned = pinned;
            process.Settings.Save(values);
        }

        private void SaveChatSize(Vector2? size)
        {
            C3SettingsValues values = process.Settings.Current;
            (values.ChatWidth, values.ChatHeight) = size is { } chosen ? (chosen.x, chosen.y) : (0, 0);
            process.Settings.Save(values);
        }

        private void SaveReadouts(bool fps, bool ping, bool tick)
        {
            C3SettingsValues values = process.Settings.Current;
            values.ShowFps = fps;
            values.ShowPing = ping;
            values.ShowTick = tick;
            process.Settings.Save(values);
        }

        private void ApplyResources()
        {
            for (int index = 0; index < ResourceNames.Length; index++)
            {
                (int gatherers, int consumers) = Gatherers(index);
                hud.ResourcesPanel.SetValue(ResourceNames[index], state.Resources[index], gatherers, consumers);
            }
        }

        // The resource numbers change often; the rest of the panel stays.
        public void ApplyResources(UnitControlState nextState)
        {
            state = nextState;
            ApplyResources();
            if (state.ShowMarket) selection.SetMarketResources(state.Resources);
        }

        public void Apply(UnitControlState nextState)
        {
            if (state.SelectionVersion != nextState.SelectionVersion)
            {
                markedTypes.Clear();
            }
            for (int i = 0; i < Math.Min(state.Commands.Count, nextState.Commands.Count); i++)
            {
                if (state.Commands[i].Id != nextState.Commands[i].Id)
                {
                    markedTypes.Clear();
                    tooltip.Hide();
                    break;
                }
            }
            state = nextState;
            bool editMarket = state.ShowMarket && state.Commands.Count > 0 && state.Commands[0].Interactive;
            marketSellAmount.style.display = editMarket ? DisplayStyle.Flex : DisplayStyle.None;
            ApplyResources();

            authoredColumns = state.Commands.Count / Rows;
            bool hasCommands = false;
            for (int index = 0; index < state.Commands.Count; index++) hasCommands |= state.Commands[index].Visible;
            int maximum = hud.MaximumUnitControlColumns;
            columns = CommandColumns(state.Commands, maximum);
            // Nothing selected hides the panel; the HUD keeps its place, so
            // the chat and the notifications above it never move.
            selection.style.display = state.ShowSelectedUnitInfo || hasCommands
                ? DisplayStyle.Flex : DisplayStyle.None;
            // Unfinished construction sites keep the info column but have no
            // command cells at all, as in the original.
            selection.Columns = columns;
            selection.Title = state.SelectedUnitName;
            selection.ShowInfo = state.ShowSelectedUnitInfo;
            selection.ShowReload = state.ShowReload;
            selection.ShowMarket = state.ShowMarket;
            if (state.ShowMarket) selection.SetMarketResources(state.Resources);
            selection.Inside = state.Inside;
            selection.ArtilleryLimits = state.ArtilleryLimits;
            selection.Fish = state.Fish;
            C3UnitPortrait portrait = selection.Portrait;
            portrait.Source = state.SelectedUnitIcon;
            portrait.Count = state.SelectedUnitCount;
            portrait.CurrentHealth = state.SelectedUnitHealth;
            portrait.Health = state.SelectedUnitHealthRatio;
            portrait.HealthColor = HealthBarColor(state.SelectedUnitHealthRatio);
            ApplyStats(selection.PrimaryStats, state.PrimaryStats);
            ApplyStats(selection.ProtectionStats, state.ProtectionStats);
            // Cells past the panel's width stay, hidden, for the next panel.
            int cells = columns * Rows;
            if (cells > 0) CellSlot(cells - 1);
            for (int cell = 0; cell < cellSlots.Count; cell++)
            {
                cellSlots[cell].style.display = cell < cells ? DisplayStyle.Flex : DisplayStyle.None;
                if (cell >= cells) C3UI.Scripting.C3UiData.Set(cellSlots[cell], null);
            }
            for (int index = 0; index < state.Commands.Count; index++)
            {
                int cell = CellOf(index);
                if (cell < 0) continue;
                C3CommandSlot slot = cellSlots[cell];
                UnitControlCommandState command = state.Commands[index];
                C3UI.Scripting.C3UiData.Set(slot, command.Id);
                slot.style.visibility = command.Visible ? Visibility.Visible : Visibility.Hidden;
                bool formationUnit = command.Id?.StartsWith("formation-unit:", StringComparison.Ordinal) == true;
                slot.EnableInClassList("c3-unit-formation-unit", formationUnit);
                // As in the original, ordinary production/build and control
                // icons stand alone; research, rosters, insiders and market cells have a frame.
                slot.EnableInClassList("c3-unit-command-framed", command.Command.Kind is
                    UnitControlCommandKind.Research or UnitControlCommandKind.SelectionType or
                    UnitControlCommandKind.CreateSquad or UnitControlCommandKind.ReleaseMineWorkers or
                    UnitControlCommandKind.UnloadPassengers or UnitControlCommandKind.SelectIdlePeasants or
                    UnitControlCommandKind.SelectIdleMines or UnitControlCommandKind.SetRally or
                    UnitControlCommandKind.Market or UnitControlCommandKind.MarketAccept);
                slot.EnableInClassList("c3-unit-command-text",
                    command.Id?.StartsWith("market-text:", StringComparison.Ordinal) == true);
                slot.style.opacity = formationUnit && !command.Enabled ? 0.25f : 1f;
                slot.Source = command.Icon ?? string.Empty;
                bool production = command.Id?.StartsWith("produce:", StringComparison.Ordinal) == true;
                slot.Queue = production ? command.Count ?? string.Empty : string.Empty;
                slot.Count = production ? string.Empty : command.Count ?? string.Empty;
                if (command.Id == "market-text:sell")
                {
                    if (marketSellAmount.parent != slot) slot.Add(marketSellAmount);
                    slot.Q<Label>("count").style.display = editMarket ? DisplayStyle.None : DisplayStyle.Flex;
                    if (!editingMarketAmount && marketSellAmount.value != command.Count)
                        marketSellAmount.SetValueWithoutNotify(command.Count ?? "0");
                }
                else slot.Q<Label>("count").style.display = DisplayStyle.Flex;
                slot.LevelSource = command.LevelIcon;
                slot.Badge = command.Badge;
                slot.ResourceSource = command.ResourceIcon;
                slot.LimitReached = command.LimitReached;
                slot.SetOwnerColor(OwnerOf(command)?.ColorIndex ?? 0, process);
                slot.EnableInClassList("c3-unit-hold-progress", command.Id == "unit:hold");
                slot.ProgressColor = command.Id == "unit:hold" ? Color.white : Color.green;
                slot.Progress = command.Progress;
                slot.ShowProgress = command.ShowProgress;
                slot.Selected = IsHighlighted(command);
                // Keep disabled commands hoverable so their descriptions remain accessible.
                slot.IconOpacity = command.IconOpacity;
                slot.MaskOpacity = command.MaskOpacity;
                slot.focusable = command.Visible && command.Enabled && command.Interactive;
                slot.EnableInClassList(C3UiSounds.SilentClickClass, !slot.focusable);
                tooltip.RefreshFor(slot, tooltipContents[cell]);
            }
        }

        /// <summary>The reloaded fraction of the shown unit; a style value, never a rebuild.</summary>
        public void ApplyReload(float fraction) => selection.Reload = fraction;

        // Continuous progress restyles the existing meter without rebuilding
        // the command panel or its tooltips.
        public void ApplyCommandProgress(int command, float fraction)
        {
            int cell = CellOf(command);
            if (cell >= 0 && cellSlots[cell].Progress != fraction)
                cellSlots[cell].Progress = fraction;
        }

        private void BindStats(IReadOnlyList<C3UnitStat> cells)
        {
            foreach (C3UnitStat stat in cells)
            {
                Func<C3TooltipContent?> content = () => stat.style.visibility == Visibility.Hidden ? null :
                    UnitControlTooltips.Stat(text, new UnitControlStatState(stat.Source, stat.Text, zero: stat.Zero, hint: stat.Hint));
                statTooltipContents.Add(stat, content);
                tooltipBindings.Add(tooltip.Bind(stat, content));
            }
        }

        // Cells past the panel's stats keep their place, empty.
        private void ApplyStats(IReadOnlyList<C3UnitStat> cells, IReadOnlyList<UnitControlStatState> stats)
        {
            for (int i = 0; i < cells.Count; i++)
            {
                C3UnitStat stat = cells[i];
                bool visible = i < stats.Count && stats[i].Visible;
                stat.style.visibility = visible ? Visibility.Visible : Visibility.Hidden;
                stat.pickingMode = visible ? PickingMode.Position : PickingMode.Ignore;
                if (visible)
                {
                    stat.Source = stats[i].Icon;
                    stat.Text = stats[i].Value;
                    stat.Zero = stats[i].Zero;
                    stat.Hint = stats[i].Hint;
                }
                tooltip.RefreshFor(stat, statTooltipContents[stat]);
            }
        }

        public void SelectCommand(string commandId)
        {
            selectedCommandId = commandId;
            RefreshHighlights();
        }

        public bool ActivateShortcut(string shortcut)
        {
            for (int index = 0; index < state.Commands.Count; index++)
            {
                var command = state.Commands[index];
                if (command.Shortcut != shortcut || !command.Enabled || !command.Visible) continue;
                ActivateSlot(index, new UnitControlCommandInput(0, CurrentModifiers(EventModifiers.None, process.Hotkeys.MacOS)));
                return true;
            }
            return false;
        }

        public bool ActivateHotkeys()
        {
            for (int index = 0; index < state.Commands.Count; index++)
            {
                UnitControlCommandState command = state.Commands[index];
                if (!command.Enabled || !command.Visible || !command.Interactive ||
                    command.Hotkey is not { } hotkey || hotkey.Id.StartsWith("select:", StringComparison.Ordinal) ||
                    !process.Hotkeys.Pressed(hotkey)) continue;
                ActivateSlot(index, new UnitControlCommandInput(0, CurrentModifiers(EventModifiers.None, process.Hotkeys.MacOS)));
                return true;
            }
            return false;
        }

        internal void ActivateSlot(int index, UnitControlCommandInput input)
        {
            UnitControlCommandState command = state.Commands[index];
            if (!command.Enabled || !command.Interactive || command.Id is not { Length: > 0 } commandId)
                return;

            // A right click cancels production and research.
            bool cancellable = command.Command.Kind is UnitControlCommandKind.Produce or UnitControlCommandKind.Research;
            if (!input.IsPrimary && (!input.IsSecondary || !cancellable))
            {
                return;
            }

            if (command.Command.Kind == UnitControlCommandKind.SelectionType)
            {
                string type = command.Command.Value;
                if ((input.Modifiers & EventModifiers.Control) != 0 &&
                    (!type.StartsWith("squad:", StringComparison.Ordinal) || (input.Modifiers & EventModifiers.Shift) == 0))
                {
                    CancelTypeSelection();
                    actions?.FilterSelectionTypes(new[] { type }, UnitControlTypeFilter.Exclude);
                }
                else if ((input.Modifiers & EventModifiers.Shift) != 0)
                {
                    markedTypes.Add(type);
                    RefreshHighlights();
                }
                else
                {
                    CancelTypeSelection();
                    actions?.FilterSelectionTypes(new[] { type }, UnitControlTypeFilter.Keep);
                }
                return;
            }

            actions?.SelectCommand(commandId, command.Command, input);
        }

        // click: a mouse click on a cell, where macOS's Command counts as Ctrl
        // (C3ControlKey); a key's activation takes the Ctrl key only.
        internal static EventModifiers CurrentModifiers(EventModifiers eventModifiers, bool macOS, bool click = false)
        {
            Keyboard? keyboard = Keyboard.current;
            if (keyboard == null) return eventModifiers;
            if (keyboard.shiftKey.isPressed) eventModifiers |= EventModifiers.Shift;
            if (click ? C3ControlKey.CellControlPressed(keyboard, macOS) : keyboard.ctrlKey.isPressed)
                eventModifiers |= EventModifiers.Control;
            if (keyboard.altKey.isPressed) eventModifiers |= EventModifiers.Alt;
            return eventModifiers;
        }

        public void CommitTypeSelection()
        {
            if (markedTypes.Count == 0) return;
            var types = new string[markedTypes.Count];
            markedTypes.CopyTo(types);
            CancelTypeSelection();
            actions?.FilterSelectionTypes(types, UnitControlTypeFilter.Keep);
        }

        public void CancelTypeSelection()
        {
            markedTypes.Clear();
            RefreshHighlights();
        }

        private bool IsHighlighted(UnitControlCommandState command)
        {
            if (command.Id is not { Length: > 0 } id) return false;
            if (command.Selected) return true;
            return id.StartsWith("selection-type:", StringComparison.Ordinal)
                ? markedTypes.Contains(id[15..])
                : (id.StartsWith("build:", StringComparison.Ordinal) || id.StartsWith("unit:", StringComparison.Ordinal)) &&
                  (id == selectedCommandId || id == followedCommandId);
        }

        // A followed replay player's armed command: lit, never armed here.
        private string followedCommandId = string.Empty;

        public void ShowFollowedCommand(string commandId)
        {
            if (commandId == followedCommandId) return;
            followedCommandId = commandId;
            RefreshHighlights();
        }

        private void RefreshHighlights()
        {
            for (int i = 0; i < state.Commands.Count; i++)
            {
                int cell = CellOf(i);
                if (cell < 0) continue;
                cellSlots[cell].Selected = IsHighlighted(state.Commands[i]);
            }
        }

        private void OpenMenu()
        {
            actions?.OpenGameMenu();
        }
        private void SubmitChat(string message, bool alliesOnly) => actions?.SubmitChatMessage(message, alliesOnly);

        // Ctrl and a left press start a line; a drag draws and streams it,
        // the release ends it, and a press that never moved moves the camera
        // as a plain click does.
        private C3MinimapSketch? sketchLine;
        private uint strokes;
        private C3MinimapSketch Sketch => sketchLine ??= new C3MinimapSketch(
            (stroke, sequence, offset, points) => actions?.DrawMinimap(stroke, sequence, offset, points),
            (stroke, points) => actions?.ShowOwnDrawing(stroke, points),
            point => actions?.MoveCameraToMinimap(point, smooth: true), () => ++strokes);
        private bool sketching => sketchLine?.Drawing == true;

        private void OnMinimapDown(PointerDownEvent evt)
        {
            if (evt.button != 0) return;
            if (actions?.PingHeld == true)
            {
                actions.PingMinimap(MinimapPosition(evt.position));
                evt.StopPropagation();
                return;
            }
            if (actions?.DrawHeld == true)
            {
                Sketch.Begin(MinimapPosition(evt.position));
                minimapPointerId = evt.pointerId;
                hud.Minimap.MapSurface.CapturePointer(evt.pointerId);
                evt.StopPropagation();
                return;
            }
            minimapPointerId = evt.pointerId;
            hud.Minimap.MapSurface.CapturePointer(evt.pointerId);
            MoveCamera(evt.position, smooth: true);
            evt.StopPropagation();
        }

        private void OnMinimapMove(PointerMoveEvent evt)
        {
            // Easing restarts on every move, so a drag would trail far
            // behind the cursor; it follows the cursor directly.
            if (minimapPointerId != evt.pointerId) return;
            if (sketching)
            {
                Sketch.Add(MinimapPosition(evt.position));
                if ((evt.pressedButtons & 1) == 0) FinishSketch();
                return;
            }
            MoveCamera(evt.position, smooth: false);
            // On editor panels a button changed during the drag arrives as a
            // move, not as a down or up; the original orders on the right
            // release whatever the left button does.
            if (evt.button == 1 && (evt.pressedButtons & 2) == 0) OrderToMinimap(evt.position, evt.modifiers);
            else if (evt.button == 0 && (evt.pressedButtons & 1) == 0) ReleaseMinimapPointer();
        }

        // As in the original, the right button acts on release.
        private void OnMinimapUp(PointerUpEvent evt)
        {
            if (sketching && evt.button == 0 && minimapPointerId == evt.pointerId)
            {
                FinishSketch();
                evt.StopPropagation();
                return;
            }
            if (evt.button == 0 && minimapPointerId == evt.pointerId) ReleaseMinimapPointer();
            if (evt.button != 1) return;
            OrderToMinimap(evt.position, evt.modifiers);
            evt.StopPropagation();
        }

        private void OrderToMinimap(Vector2 pointerPosition, EventModifiers modifiers) =>
            actions?.OrderToMinimap(MinimapPosition(pointerPosition),
                (CurrentModifiers(modifiers, process.Hotkeys.MacOS) & EventModifiers.Shift) != 0);

        private void FinishSketch()
        {
            Sketch.Finish();
            ReleaseMinimapPointer();
        }

        // Ends a line being drawn as it is: Escape, focus loss and a lost
        // capture all come here. True when one was drawn.
        internal bool CancelSketch()
        {
            if (!Sketch.Cancel()) return false;
            ReleaseMinimapPointer();
            return true;
        }

        private void OnMinimapCancel(PointerCancelEvent evt)
        {
            if (sketching && minimapPointerId == evt.pointerId) CancelSketch();
            if (minimapPointerId == evt.pointerId) ReleaseMinimapPointer();
        }

        private void OnMinimapCaptureOut(PointerCaptureOutEvent evt)
        {
            CancelSketch();
            minimapPointerId = -1;
        }

        private void ReleaseMinimapPointer()
        {
            if (minimapPointerId >= 0 && hud.Minimap.MapSurface.HasPointerCapture(minimapPointerId))
                hud.Minimap.MapSurface.ReleasePointer(minimapPointerId);
            minimapPointerId = -1;
        }

        // The feed's jump to a fact's place is a helper.
        private void ShowPlaces() => hud.Notifications.Clickable = !process.Settings.HelpersOff;

        // A ping of an action also selects the object whose cell it names,
        // where this player commands it, and outlines the cell.
        // A part of the HUD alone is outlined where it stands; a cell of an
        // object's panel once this player selects it, if it commands it.
        private void MoveCameraToPlace(C3HudPlace place)
        {
            if (place.Cell is { Length: > 0 } cell &&
                (place.EntityId == 0 || actions?.SelectOwn(place.EntityId) == true)) Highlight(cell);
            if (place.Located) actions?.MoveCameraToPlace(place.EntityId, place.Position);
        }

        private void MoveCamera(Vector2 pointerPosition, bool smooth) =>
            actions?.MoveCameraToMinimap(MinimapPosition(pointerPosition), smooth);

        private Vector2 MinimapPosition(Vector2 pointerPosition)
        {
            Rect bounds = hud.Minimap.MapSurface.worldBound;
            Vector2 fraction = new(
                Mathf.InverseLerp(bounds.xMin, bounds.xMax, pointerPosition.x),
                1f - Mathf.InverseLerp(bounds.yMin, bounds.yMax, pointerPosition.y));
            return minimap?.ToMap(fraction) ?? fraction;
        }

        private static Color HealthBarColor(float ratio)
        {
            float percentage = ratio * 1.2f - 0.2f;
            return new Color(
                Mathf.Clamp01(percentage >= 0.66f ? 2 - 2 * percentage : 1),
                Mathf.Clamp01(percentage >= 0.66f ? 1 : 2 * percentage), 0);
        }

        private void SelectIdlePeasants(EventModifiers modifiers, int clickCount) => actions?.SelectCommand("select:idlepeasants",
            new UnitControlCommand(UnitControlCommandKind.SelectIdlePeasants),
            new UnitControlCommandInput(0, modifiers, clickCount));

        private void SelectIdleMines(EventModifiers modifiers, int clickCount) => actions?.SelectCommand("select:idlemines",
            new UnitControlCommand(UnitControlCommandKind.SelectIdleMines),
            new UnitControlCommandInput(0, modifiers, clickCount));

        private void CentreSelection(EventModifiers modifiers, int clickCount) => actions?.SelectCommand("select:centre",
            new UnitControlCommand(UnitControlCommandKind.CentreSelection),
            new UnitControlCommandInput(0, modifiers, clickCount));

        private void SelectFormation(ulong formation, EventModifiers modifiers, int clickCount) =>
            actions?.SelectCommand("select:formation:" + formation,
                new UnitControlCommand(UnitControlCommandKind.SelectFormation, formation.ToString()),
                new UnitControlCommandInput(0, CurrentModifiers(modifiers, process.Hotkeys.MacOS, click: true), clickCount));

        private void SelectControlGroup(int number, EventModifiers modifiers) =>
            actions?.SelectCommand("select:group:" + number,
                new UnitControlCommand(UnitControlCommandKind.SelectControlGroup, number.ToString()),
                new UnitControlCommandInput(0, CurrentModifiers(modifiers, process.Hotkeys.MacOS, click: true)));

        private void SelectControlGroupType(int number, string type, EventModifiers modifiers) =>
            actions?.SelectCommand("select:group:" + number + ":" + type,
                new UnitControlCommand(UnitControlCommandKind.SelectControlGroupType, number + ":" + type),
                new UnitControlCommandInput(0, CurrentModifiers(modifiers, process.Hotkeys.MacOS, click: true)));

        public void Dispose()
        {
            hud.Selection.UnregisterCallback<GeometryChangedEvent>(OnHudGeometryChanged);
            ReleaseMinimapPointer();
            minimap?.Dispose();
            minimap?.RemoveFromHierarchy();
            minimap = null;
            if (minimapState != null)
            {
                minimapState.PlayersChanged -= ShowMinimapPlayers;
                minimapState.CountdownsChanged -= ShowMinimapCountdowns;
            }
            minimapState = null;
            foreach (IDisposable binding in tooltipBindings) binding.Dispose();
            tooltipBindings.Clear();
            tooltip.Hide();
            tooltip.RemoveFromHierarchy();
            hud.Menu.clicked -= OpenMenu;
            hud.Chat.MessageSubmitted -= SubmitChat;
            if (hud.Chat.Commands == chatCommands) hud.Chat.Commands = null;
            hud.Chat.PinnedChanged -= SaveChatPinned;
            hud.Chat.SizeChanged -= SaveChatSize;
            if (hud.Chat.CanChatToAllies == CanChatToTeam) hud.Chat.CanChatToAllies = null;
            process.Settings.Changed -= ShowReadouts;
            hud.Status.IdlePeasantsClicked -= SelectIdlePeasants;
            hud.Status.IdleMinesClicked -= SelectIdleMines;
            hud.Formations.Clicked -= SelectFormation;
            hud.ControlGroups.GroupClicked -= SelectControlGroup;
            hud.ControlGroups.TypeClicked -= SelectControlGroupType;
            hud.Plans.Clicked -= ChangePlan;
            hud.Plans.Wheeled -= CountPlan;
            hud.Plans.CellAdded -= BindPlanTooltip;
            selection.Portrait.Clicked -= CentreSelection;
            hud.Notifications.PlaceClicked -= MoveCameraToPlace;
            process.Settings.HelpersChanged -= ShowPlaces;
            VisualElement surface = hud.Minimap.MapSurface;
            surface.UnregisterCallback<PointerDownEvent>(OnMinimapDown);
            surface.UnregisterCallback<PointerMoveEvent>(OnMinimapMove);
            surface.UnregisterCallback<PointerUpEvent>(OnMinimapUp);
            surface.UnregisterCallback<PointerCancelEvent>(OnMinimapCancel);
            surface.UnregisterCallback<PointerCaptureOutEvent>(OnMinimapCaptureOut);
        }
    }
}
