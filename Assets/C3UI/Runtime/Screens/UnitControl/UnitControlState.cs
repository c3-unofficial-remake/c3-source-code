// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using C3UI.Controls;
using C3World;

namespace C3UI.Screens.UnitControl
{
    public sealed class UnitControlState
    {
        public UnitControlState(
            IReadOnlyList<string> resources,
            string selectedUnitName,
            string selectedUnitIcon,
            int selectedUnitCount,
            int selectedUnitHealth,
            float selectedUnitHealthRatio,
            IReadOnlyList<UnitControlCommandState> commands,
            bool showSelectedUnitInfo = true,
            IReadOnlyList<UnitControlStatState>? primaryStats = null,
            IReadOnlyList<UnitControlStatState>? protectionStats = null,
            int selectionVersion = 0,
            bool showReload = false,
            string inside = "",
            string artilleryLimits = "",
            bool showMarket = false,
            string fish = "")
        {
            if (resources.Count != 6)
            {
                throw new ArgumentException("UnitControl requires six resources", nameof(resources));
            }

            if (commands.Count == 0 || commands.Count % 3 != 0)
            {
                throw new ArgumentException("UnitControl requires three complete command rows", nameof(commands));
            }

            Resources = resources;
            SelectedUnitName = selectedUnitName;
            SelectedUnitIcon = selectedUnitIcon;
            SelectedUnitCount = selectedUnitCount;
            SelectedUnitHealth = selectedUnitHealth;
            SelectedUnitHealthRatio = selectedUnitHealthRatio;
            Commands = commands;
            ShowSelectedUnitInfo = showSelectedUnitInfo;
            SelectionVersion = selectionVersion;
            ShowReload = showReload;
            Inside = inside;
            ArtilleryLimits = artilleryLimits;
            ShowMarket = showMarket;
            Fish = fish;
            PrimaryStats = primaryStats ?? Array.Empty<UnitControlStatState>();
            ProtectionStats = protectionStats ?? Array.Empty<UnitControlStatState>();
        }

        public IReadOnlyList<string> Resources { get; }

        public string SelectedUnitName { get; }

        public string SelectedUnitIcon { get; }

        public int SelectedUnitCount { get; }

        public int SelectedUnitHealth { get; }

        public float SelectedUnitHealthRatio { get; }

        public IReadOnlyList<UnitControlCommandState> Commands { get; }
        public bool ShowMarket { get; }

        public bool ShowSelectedUnitInfo { get; }
        public int SelectionVersion { get; }
        // The shown type has a reload meter (the original's bshowdelay: ranged units,
        // artillery, ships and armed buildings); the fraction arrives each frame.
        public bool ShowReload { get; }
        // A mine's or ferry's occupancy lines; empty for anything else.
        public string Inside { get; }
        // An artillery depot's per-kind piece counts against the limits.
        public string ArtilleryLimits { get; }
        // Selected fishing boats' catch against their capacity; empty for anything else.
        public string Fish { get; }
        public IReadOnlyList<UnitControlStatState> PrimaryStats { get; }
        public IReadOnlyList<UnitControlStatState> ProtectionStats { get; }

        public UnitControlState WithResources(IReadOnlyList<string> resources) =>
            new(resources, SelectedUnitName, SelectedUnitIcon, SelectedUnitCount,
                SelectedUnitHealth, SelectedUnitHealthRatio, Commands, ShowSelectedUnitInfo,
                PrimaryStats, ProtectionStats, SelectionVersion, ShowReload, Inside, ArtilleryLimits, ShowMarket, Fish);

        public static UnitControlState Empty()
        {
            return Empty(DefaultResources());
        }

        public static UnitControlState Empty(IReadOnlyList<string> resources)
        {
            return new UnitControlState(
                resources,
                string.Empty,
                string.Empty,
                0,
                0,
                0f,
                EmptyCommands(),
                showSelectedUnitInfo: false);
        }

        public static IReadOnlyList<string> DefaultResources()
        {
            return new[]
            {
                "0",
                "0",
                "0",
                "0",
                "0",
                "0"
            };
        }

        public static IReadOnlyList<UnitControlCommandState> EmptyCommands()
        {
            UnitControlCommandState[] commands = new UnitControlCommandState[24];
            Array.Fill(commands, UnitControlCommandState.Empty);
            return commands;
        }
    }

    // Zero dims the icon to the original's 0.125 blend and hides the value. An
    // invisible stat still occupies its cell.
    public readonly struct UnitControlStatState
    {
        public static readonly UnitControlStatState Hidden = new(string.Empty, string.Empty, visible: false);

        public UnitControlStatState(string icon, string value, bool zero = false, bool visible = true, string hint = "")
        {
            Icon = icon;
            Value = value;
            Zero = zero;
            Visible = visible;
            Hint = hint;
        }
        public string Icon { get; }
        // The text key of its hint; empty for none.
        public string Hint { get; }
        public string Value { get; }
        public bool Zero { get; }
        public bool Visible { get; }
    }

    public sealed class UnitControlCommandState
    {
        public static readonly UnitControlCommandState Empty = new(
            null,
            null,
            null,
            null,
            null,
            enabled: false,
            count: null,
            interactive: false);

        // hotkeys: whose bindings name the command's shortcut; null shows the given one.
        public UnitControlCommandState(
            C3HotkeyInput? hotkeys,
            string? id,
            string? title,
            string? icon,
            string? description,
            bool enabled,
            string? count = null,
            bool interactive = true,
            float progress = 0f,
            float iconOpacity = 1f,
            float maskOpacity = 0f,
            string levelIcon = "",
            C3TooltipContent? tooltip = null,
            bool selected = false,
            string badge = "",
            string shortcut = "",
            bool showProgress = false,
            string hotkeyId = "",
            PlayerSlotId owner = default,
            UnitControlCommand command = default,
            bool limitReached = false,
            string resourceIcon = "",
            IReadOnlyList<C3HotkeyDefinition>? buildingHotkeys = null,
            C3HotkeyDefinition? hotkey = null)
        {
            Plannable = C3PlanQueue.Plans(command.Kind);
            Id = id;
            ResourceIcon = resourceIcon;
            Command = command;
            Title = title;
            Icon = icon;
            Description = description;
            Enabled = enabled;
            Count = count;
            Interactive = interactive;
            Progress = progress;
            ShowProgress = showProgress || progress > 0;
            IconOpacity = iconOpacity;
            MaskOpacity = maskOpacity;
            LevelIcon = levelIcon;
            Tooltip = tooltip;
            Selected = selected;
            Badge = badge;
            LimitReached = limitReached;
            Owner = owner;
            Hotkey = hotkey ?? hotkeys?.CommandBinding(id, hotkeyId, buildingHotkeys);
            Shortcut = Hotkey != null && hotkeys != null ? hotkeys.Hint(Hotkey) : shortcut;
        }

        public string? Id { get; }
        public UnitControlCommand Command { get; }

        public string? Title { get; }

        public string? Icon { get; }

        public string? Description { get; }
        public C3TooltipContent? Tooltip { get; }

        public string Shortcut { get; }
        public string HotkeyId => Hotkey?.Id ?? string.Empty;
        internal C3HotkeyDefinition? Hotkey { get; }
        public string Badge { get; }
        public bool LimitReached { get; }
        public PlayerSlotId Owner { get; }
        public bool Selected { get; }
        public bool Enabled { get; }

        public string? Count { get; }

        public bool Interactive { get; }
        // A middle click may add it to the plan queue (C3PlanQueue).
        public bool Plannable { get; }

        public float Progress { get; }
        public bool ShowProgress { get; }
        public float IconOpacity { get; }
        public float MaskOpacity { get; }
        public string LevelIcon { get; }
        // A mine's resource on its selection cell: every mine has one portrait.
        public string ResourceIcon { get; }

        public bool Visible => !string.IsNullOrEmpty(Id);
    }
}
