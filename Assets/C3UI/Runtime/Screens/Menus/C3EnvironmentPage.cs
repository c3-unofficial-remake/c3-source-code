// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The cheats' environment: the time of day, the day/night cycle and its
    // speed, the wind and the weather: clouds and precipitation. Rows and headings are the Custom
    // Game rules'. Every control raises Changed with only its own field set.
    public sealed class C3EnvironmentPage : VisualElement
    {
        // The sliders' ends: the original's wind is a little over 1, and its
        // clock runs 8 game seconds a second.
        private const float MaximumWind = 5f;
        private const float MaximumClockSpeed = 64f;

        private readonly Func<float> currentHours;
        private readonly Label clock = Reading("environment-clock");
        private readonly Label speed = Reading("environment-clock-speed-value");
        private readonly Label windDirection = Reading("environment-wind-direction-value");
        private readonly Label windStrength = Reading("environment-wind-strength-value");
        private readonly Label weather = Reading("environment-weather-value");
        private readonly Label precipitation = Reading("environment-precipitation-value");

        // current: the presentation's time, wind, cycle, clock speed and
        // weather; map: the edited map's description and author, which the
        // editor alone shows.
        internal C3EnvironmentPage(Func<float> currentHours, C3WorldEdit current,
            (string Description, string Author)? map = null)
        {
            name = "cheats-environment";
            this.currentHours = currentHours;
            // The clock on the left, the sky on the right.
            var left = new C3Flex { name = "environment-clock-column", Gap = C3Space.Tight, Grow = 1 };
            var right = new C3Flex { name = "environment-sky-column", Gap = C3Space.Tight, Grow = 1 };
            Add(left);
            Add(right);
            Time = new C3Slider(string.Empty, 0f, 24f) { name = "environment-time" };
            // The reading follows the drag at once; the sky, the server's echo.
            Time.RegisterValueChangedCallback(evt =>
            {
                ShowHours(Mathf.Repeat(evt.newValue, 24f));
                Changed?.Invoke(new C3WorldEdit { Hours = Mathf.Repeat(evt.newValue, 24f) });
            });
            // Unchecked, the map keeps no hour of its own, and the lighting
            // shows a fixed one: the clock cannot run, so Day and night stops.
            HourSet = new C3Checkbox { name = "environment-hour-set" };
            HourSet.RegisterValueChangedCallback(evt =>
            {
                ShowHourSet(evt.newValue);
                if (!evt.newValue) ShowCycle(false);
                Changed?.Invoke(evt.newValue
                    ? new C3WorldEdit { Hours = Mathf.Repeat(Time.value, 24f) }
                    : new C3WorldEdit { HourSet = false, Cycle = false });
            });
            if (map is { } properties)
            {
                Description = new C3Input { name = "environment-description", value = properties.Description, style = { flexGrow = 1 } };
                Author = new C3Input { name = "environment-author", value = properties.Author, style = { flexGrow = 1 } };
                Description.RegisterValueChangedCallback(_ => PropertiesChanged?.Invoke(Description.value, Author.value));
                Author.RegisterValueChangedCallback(_ => PropertiesChanged?.Invoke(Description.value, Author.value));
                left.Add(Row("ui.editor.description", "Description", Description));
                left.Add(Row("ui.editor.author", "Author", Author));
            }
            left.Add(Row("ui.cheats.time", "Time of day", HourSet, Time, clock));
            Cycle = Toggle("environment-cycle");
            // Running, the clock starts from the hour shown, which the map then keeps.
            Cycle.RegisterValueChangedCallback(evt =>
            {
                ShowCycle(evt.newValue);
                if (evt.newValue && !HourSet.value)
                {
                    HourSet.SetValueWithoutNotify(true);
                    ShowHourSet(true);
                    Changed?.Invoke(new C3WorldEdit { Cycle = true, Hours = Mathf.Repeat(Time.value, 24f) });
                }
                else Changed?.Invoke(new C3WorldEdit { Cycle = evt.newValue });
            });
            left.Add(Row("ui.cheats.cycle", "Day and night", Cycle));
            ClockSpeed = new C3Slider(string.Empty, 0f, MaximumClockSpeed) { name = "environment-clock-speed" };
            ClockSpeed.RegisterValueChangedCallback(evt =>
            {
                ShowReadings();
                Changed?.Invoke(new C3WorldEdit { ClockSpeed = Mathf.Round(evt.newValue) });
            });
            left.Add(Row("ui.cheats.clock_speed", "Clock speed", ClockSpeed, speed));
            // A compass bearing and a strength, as the original's X and Z.
            WindDirection = new C3Slider(string.Empty, 0f, 360f) { name = "environment-wind-direction" };
            WindStrength = new C3Slider(string.Empty, 0f, MaximumWind) { name = "environment-wind-strength" };
            WindDirection.RegisterValueChangedCallback(_ => ChooseWind());
            WindStrength.RegisterValueChangedCallback(_ => ChooseWind());
            right.Add(Row("ui.cheats.wind_direction", "Wind direction", WindDirection, windDirection));
            right.Add(Row("ui.cheats.wind_strength", "Wind strength", WindStrength, windStrength));
            // A cloud level per ten of the original's weather.
            Weather = new C3Slider(string.Empty, 0f, C3WorldEdit.MaximumWeather / 10) { name = "environment-weather" };
            Weather.RegisterValueChangedCallback(evt =>
            {
                ShowReadings();
                Changed?.Invoke(new C3WorldEdit { Weather = Mathf.RoundToInt(evt.newValue) * 10 });
            });
            right.Add(Row("ui.cheats.weather", "Clouds", Weather, weather));
            // A strength only: what falls is the ground's season's.
            Precipitation = new C3Slider(string.Empty, 0f, C3WorldEdit.MaximumPrecipitation) { name = "environment-precipitation" };
            Precipitation.RegisterValueChangedCallback(evt =>
            {
                ShowReadings();
                Changed?.Invoke(new C3WorldEdit { Precipitation = Mathf.RoundToInt(evt.newValue) });
            });
            right.Add(Row("ui.cheats.precipitation", "Precipitation", Precipitation, precipitation));
            ShowEnvironment(current);
            schedule.Execute(ShowClock).Every(1000);
        }

        public C3Checkbox HourSet { get; }
        public C3Slider Time { get; }
        public C3Checkbox Cycle { get; }
        public C3Slider ClockSpeed { get; }
        public C3Slider WindDirection { get; }
        public C3Slider WindStrength { get; }
        public C3Slider Weather { get; }
        public C3Slider Precipitation { get; }
        public event Action<C3WorldEdit>? Changed;
        public C3Input? Description { get; }
        public C3Input? Author { get; }
        public event Action<string, string>? PropertiesChanged;
        // The map's description and author as it holds them, after an edit
        // the map may have refused.
        public void ShowProperties(string description, string author)
        {
            Description?.SetValueWithoutNotify(description);
            Author?.SetValueWithoutNotify(author);
        }

        // Another peer's change, or this one's echoed back.
        public void ShowEnvironment(C3WorldEdit change)
        {
            if (change.Hours is { } hours) Time.SetValueWithoutNotify(hours);
            if (change.Hours.HasValue || change.HourSet.HasValue)
            {
                HourSet.SetValueWithoutNotify(change.HourSet ?? true);
                ShowHourSet(HourSet.value);
            }
            if (change.Cycle is { } cycle) ShowCycle(cycle);
            if (change.ClockSpeed is { } clockSpeed) ClockSpeed.SetValueWithoutNotify(clockSpeed);
            if (change.Wind is { } wind)
            {
                float bearing = math.degrees(math.atan2(wind.x, wind.y));
                WindDirection.SetValueWithoutNotify(bearing < 0f ? bearing + 360f : bearing);
                WindStrength.SetValueWithoutNotify(math.length(wind));
            }
            if (change.Weather is { } level) Weather.SetValueWithoutNotify(level / 10);
            if (change.Precipitation is { } strength) Precipitation.SetValueWithoutNotify(strength);
            ShowReadings();
            ShowClock();
        }

        // A stopped clock's speed takes the shared disabled look: the time
        // shown holds.
        private void ShowCycle(bool running)
        {
            ShowToggle(Cycle, running);
            ClockSpeed.SetEnabled(running);
            speed.SetEnabled(running);
        }

        // Without the map's hour its slider and reading take the shared
        // disabled look (C3Controls.uss).
        private void ShowHourSet(bool set)
        {
            Time.SetEnabled(set);
            clock.SetEnabled(set);
        }

        private void ChooseWind()
        {
            ShowReadings();
            math.sincos(math.radians(WindDirection.value), out float x, out float z);
            Changed?.Invoke(new C3WorldEdit { Wind = new float2(x, z) * WindStrength.value });
        }

        private void ShowReadings()
        {
            speed.text = Mathf.RoundToInt(ClockSpeed.value).ToString(CultureInfo.InvariantCulture);
            windDirection.text = $"{Mathf.RoundToInt(WindDirection.value) % 360}°";
            windStrength.text = WindStrength.value.ToString("0.0", CultureInfo.InvariantCulture);
            weather.text = Mathf.RoundToInt(Weather.value).ToString(CultureInfo.InvariantCulture);
            precipitation.text = Mathf.RoundToInt(Precipitation.value).ToString(CultureInfo.InvariantCulture);
        }

        private static C3Flex Row(string key, string fallback, params VisualElement[] editors) =>
            Row(new C3LocalizedLabel(key, fallback), editors);

        // A label/value row: the title fills the left, the editor keeps the
        // Custom Game rules' fixed column.
        internal static C3Flex Row(Label title, params VisualElement[] editors)
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            row.AddToClassList("c3-environment-row");
            title.AddToClassList("c3-field-label");
            title.AddToClassList("c3-environment-title");
            row.Add(title);
            var editor = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            editor.AddToClassList("c3-environment-editor");
            foreach (VisualElement element in editors) editor.Add(element);
            row.Add(editor);
            return row;
        }

        // The settings' checkbox: its On/Off caption left of the box.
        internal static C3Checkbox Toggle(string name)
        {
            var toggle = new C3Checkbox { name = name, LabelPosition = C3LabelPosition.Left };
            toggle.RegisterValueChangedCallback(evt => ShowToggle(toggle, evt.newValue));
            return toggle;
        }

        internal static void ShowToggle(C3Checkbox toggle, bool on)
        {
            toggle.SetValueWithoutNotify(on);
            // The label puts its element in place; the binding shows it in the toggle's session's text.
            toggle.label = on ? "On" : "Off";
            C3UiText.ApplyKey(toggle.labelElement, on ? "ui.cheats.on" : "ui.cheats.off", on ? "On" : "Off");
        }

        private static Label Value(string name, string text = "")
        {
            var value = new Label(text) { name = name, pickingMode = PickingMode.Ignore };
            value.AddToClassList("c3-environment-value");
            return value;
        }

        internal static Label Reading(string name)
        {
            Label reading = Value(name);
            reading.AddToClassList("c3-environment-reading");
            return reading;
        }

        private void ShowClock() => ShowHours(currentHours());

        private void ShowHours(float hours) => clock.text = $"{(int)hours:00}:{(int)(hours % 1f * 60f):00}";
    }
}
