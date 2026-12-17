// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using C3Bot;
using C3Lobby;
using C3UI.Controls;
using C3UI.Localization;
using C3Objects;
using C3Runtime;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    internal sealed class C3CustomGamePlayerSlot
    {
        internal const string RandomChoice = "Random";
        // The Team and Color column: the team select, then the flag and the
        // colour list's chevron on a select field (c3-custom-game-colour).
        internal const float TeamColorWidth = 124;
        // The choices after Random, in the data's order.
        private IReadOnlyList<C3Nation> nations;
        private readonly C3UiText text;
        internal const string SpectatorChoice = "@ui.lobby.seat.spectator";
        // Open: an empty seat that does not play, the original's first choice.
        internal const string OpenChoice = "@ui.lobby.seat.open";
        private const string NoneChoice = "@difficulty.0";
        private const string ClosedChoice = "@customgame.closed";
        // Offline play runs its own server, so the rows offer the configured
        // bot addons' types, by id, after Open. Nobody joins a local game, so
        // a seat has no Closed apart from Open.
        private IReadOnlyList<C3BotType> Bots => process.OfferedBots;
        private readonly C3Process process;
        private readonly int index;
        // The row's AI; null for the local player's row and an empty one.
        private C3BotType? bot;
        private int color;

        public VisualElement Player { get; }
        public C3Select Nation { get; }
        public C3Select Team { get; }
        public C3Image Flag { get; }
        // Lists the colours; the screen says which are free.
        public C3Select Colour { get; }
        // The flag and the colour list's chevron on one select field.
        public VisualElement ColourCell { get; }
        public bool IsActive => index == 0 || bot != null;
        public bool IsSpectator => index == 0 && Nation.value == SpectatorChoice;
        public bool Plays => IsActive && !IsSpectator;
        // Not Open: the local player or an AI.
        public bool InUse => index == 0 || ((C3Select)Player).index != 0;
        // Not Random, which Start Game draws.
        public bool NationChosen => Nation.index != 0;
        public event Action? ActivityChanged;
        private int DefaultColor => index % C3LobbyState.MaximumPlaying;
        public int Color => color;
        internal bool HasBot => bot != null;
        // The chosen nation's sid; null for Random.
        internal string? NationSid => Nation.index <= 0 || Nation.value == SpectatorChoice ? null : Nation.value;

        // The row's bot's name (C3BotPlayerNames); the screen names every bot
        // row. Not shown before the match: the picker names the bot type.
        internal string? NameKey { get; set; }
        public event Action? ColorChanged;
        // A flag click: the next free colour, forward or back.
        public event Action<bool>? ColorCycleRequested;

        public C3CustomGamePlayerSlot(int index, C3Process process, C3UiText text, IReadOnlyList<C3Nation> nations)
        {
            this.process = process;
            this.nations = nations;
            this.text = text;
            C3Settings settings = process.Settings;
            this.index = index;
            color = DefaultColor;
            // The second seat starts as an AI opponent: the default offered
            // type (C3BotTypes.Default), Idle when no package is configured.
            // Every other seat starts Open.
            bot = index == 1 ? C3BotTypes.Default(Bots) : null;
            if (index == 0)
            {
                // The local player's slot is a static, arrow-less combobox.
                var local = new C3Select(string.Empty, new List<string> { text.StreamerNames.Display(settings.Current.EffectivePlayerName, settings.Current) })
                { name = "player-1", Indicator = false, TranslateChoices = false };
                local.SetEnabled(false);
                Player = local;
            }
            else
            {
                var choices = new List<string> { OpenChoice };
                foreach (C3BotType type in Bots) choices.Add(type.Id);
                var difficulty = new C3Select(string.Empty, choices, bot != null ? choices.IndexOf(bot.Id) : 0)
                { name = $"player-{index + 1}", ChoiceLabels = C3UiText.BotLabels(Bots), ChoicePrefixes = C3UiText.BotPrefixes(Bots) };
                difficulty.RegisterValueChangedCallback(_ =>
                {
                    bool wasActive = IsActive;
                    bot = BotOf(difficulty.index);
                    UpdateVisibility();
                    if (!IsActive)
                    {
                        Nation.SetValueWithoutNotify(Nation.choices[0]);
                        Team.SetValueWithoutNotify(Team.choices[0]);
                        SetColor(DefaultColor);
                    }
                    else if (!wasActive) SetColor(DefaultColor);
                    if (wasActive != IsActive) ActivityChanged?.Invoke();
                });
                Player = difficulty;
            }
            Nation = new C3Select(string.Empty, new List<string>()) { name = $"nation-{index + 1}" };
            SetNations(nations);
            var teams = new List<string> { "-" };
            for (int team = 1; team <= C3LobbySeat.MaximumTeam; team++)
                teams.Add(team.ToString(CultureInfo.InvariantCulture));
            Team = new C3Select(string.Empty, teams)
            {
                name = $"team-{index + 1}",
                Indicator = false,
                TextAlign = TextAnchor.MiddleCenter
            };
            Flag = new C3Image
            {
                name = $"color-{index + 1}",
                Source = "hud-material://customgame.flag.2",
                BackgroundSize = C3BackgroundSize.Stretch,
                Tint = C3PlayerColors.FlagOf(process, color),
                tooltip = C3UiText.PlayerColorOf(text, process, color),
                pickingMode = PickingMode.Position
            };
            Flag.AddToClassList("c3-custom-game-flag");
            var colours = Enumerable.Range(0, C3SettingsValues.PlayerColors)
                .Select(colour => colour.ToString(CultureInfo.InvariantCulture)).ToList();
            Colour = new C3Select(string.Empty, colours, color)
            {
                name = $"colour-{index + 1}",
                TranslateChoices = false,
                ChoiceLabels = colours.ToDictionary(choice => choice,
                    choice => ((string?)null, C3UiText.PlayerColorOf(text, process, int.Parse(choice, CultureInfo.InvariantCulture)))),
                ChoiceFlag = choice => C3PlayerColors.FlagOf(process, int.Parse(choice, CultureInfo.InvariantCulture))
            };
            ColourCell = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            ColourCell.AddToClassList("c3-custom-game-colour");
            ColourCell.Add(ColourField());
            ColourCell.Add(Flag);
            ColourCell.Add(Colour);
            Colour.PopupAnchor = ColourCell;
            Colour.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != Colour || Colour.index < 0 || Colour.index == color) return;
                SetColor(Colour.index);
                ColorChanged?.Invoke();
            });
            Nation.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != Nation) return;
                UpdateVisibility();
                ActivityChanged?.Invoke();
            });
            UpdateVisibility();
            // A click on the flag cycles its colour; only the chevron opens
            // the list. On release, so a press can also start a drag to a
            // spawn point.
            int pressed = -1;
            Flag.RegisterCallback<PointerDownEvent>(evt =>
            {
                pressed = evt.button;
                if (Plays) evt.StopPropagation();
            });
            Flag.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (evt.button != pressed || !Plays || evt.button is not (0 or 1)) return;
                pressed = -1;
                ColorCycleRequested?.Invoke(evt.button == 0);
                evt.StopPropagation();
            });
        }

        internal C3LastGameSettings.Seat CaptureSeat() => new()
        {
            Player = ((C3Select)Player).value, Nation = Nation.value, Team = Team.value
        };

        internal void RestoreSeat(C3LastGameSettings.Seat values)
        {
            if (index != 0)
            {
                var player = (C3Select)Player;
                // A seat saved empty as None or Closed is Open: none of them plays.
                string? choice = values.Player is NoneChoice or ClosedChoice ? OpenChoice : values.Player;
                // A saved AI type this build does not offer keeps the seat an
                // AI opponent instead of emptying it.
                if (choice != null && !player.choices.Contains(choice)) choice = C3BotTypes.Default(Bots).Id;
                C3LastGameSettings.ApplyChoice(player, choice);
                bot = BotOf(player.index);
            }
            C3LastGameSettings.ApplyChoice(Nation, values.Nation);
            C3LastGameSettings.ApplyChoice(Team, values.Team);
            UpdateVisibility();
        }

        internal void SetColor(int value)
        {
            color = value;
            Flag.Tint = C3PlayerColors.FlagOf(process, color);
            Flag.tooltip = C3UiText.PlayerColorOf(text, process, color);
            Colour.SetValueWithoutNotify(color.ToString(CultureInfo.InvariantCulture));
        }

        // The select field the flag and its chevron sit on, as a select's box.
        internal static VisualElement ColourField()
        {
            var field = new C3Image { Source = "hud-material://combobox.background.2", pickingMode = PickingMode.Ignore };
            field.AddToClassList("c3-fill");
            return field;
        }

        // A "Random" nation is drawn from the pool when the match is launched.
        public C3MatchCountry GetCountry(System.Random random, C3NationPool pool, bool localSpectates = false)
        {
            if (!IsActive) throw new InvalidOperationException("An inactive slot has no country.");
            bool drawn = Nation.index == 0 || !nations.Any(nation => nation.Id == Nation.value);
            return new C3MatchCountry(index - (localSpectates ? 1 : 0),
                drawn ? pool.Draw(random, nations) : new C3Nation(Nation.value),
                Team.index, color, bot, bot != null ? NameKey : null, drawn);
        }

        // The nations the enabled addons offer; a pick they no longer offer is Random again.
        internal void SetNations(IReadOnlyList<C3Nation> offered)
        {
            nations = offered;
            List<string> choices = NationChoices(offered);
            if (index == 0) choices.Insert(1, SpectatorChoice);
            string picked = Nation.value;
            Nation.choices = choices;
            Nation.SortedFrom = choices.Count - offered.Count;
            Nation.ChoiceLabels = NationLabels(text, offered);
            Nation.SetValueWithoutNotify(choices.Contains(picked) ? picked : choices[0]);
        }

        // Random, then each nation by its id.
        internal static List<string> NationChoices(IReadOnlyList<C3Nation> nations)
        {
            var choices = new List<string> { RandomChoice };
            foreach (C3Nation nation in nations) choices.Add(nation.Id);
            return choices;
        }

        // A nation choice shows the nation's name in the UI language.
        internal static Dictionary<string, (string? Key, string Text)> NationLabels(C3UiText text, IReadOnlyList<C3Nation> nations)
        {
            var labels = new Dictionary<string, (string? Key, string Text)>();
            foreach (C3Nation nation in nations) labels[nation.Id] = (nation.Id, text.Country(nation.Id));
            return labels;
        }

        // A seat table shows its seats up to the last one in use and one
        // empty seat after it.
        internal static int ShownRows(IReadOnlyList<bool> inUse)
        {
            int last = -1;
            for (int index = 0; index < inUse.Count; index++)
                if (inUse[index]) last = index;
            return Math.Min(inUse.Count, last + 2);
        }

        // The Player select's choice: Open or a bot type.
        private C3BotType? BotOf(int choice) =>
            choice >= 1 && choice <= Bots.Count ? Bots[choice - 1] : null;

        private void UpdateVisibility()
        {
            Visibility visibility = IsActive ? Visibility.Visible : Visibility.Hidden;
            Nation.style.visibility = visibility;
            Team.style.visibility = Plays ? Visibility.Visible : Visibility.Hidden;
            Flag.style.visibility = Plays ? Visibility.Visible : Visibility.Hidden;
            ColourCell.style.visibility = Flag.style.visibility;
        }
    }
}
