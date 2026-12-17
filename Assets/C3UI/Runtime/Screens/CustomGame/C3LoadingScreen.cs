// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using C3UI.Localization;
using System.Threading;
using System.Threading.Tasks;
using C3Objects;
using C3Runtime;
using C3UI.Controls;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    public readonly struct C3LoadingPlayer
    {
        public C3LoadingPlayer(string name, string nation, int team, int color, string? bot = null)
        {
            Name = name;
            Bot = bot;
            Nation = nation;
            Team = team;
            Color = color;
        }

        public string Name { get; }
        // The bot that plays the country (C3UiText.BotLabel), or none.
        public string? Bot { get; }
        // As shown: the player may not know it.
        public string Nation { get; }
        // Zero means no team.
        public int Team { get; }
        public int Color { get; }
    }

    public sealed class C3LoadingScreen : C3Screen
    {
        private static readonly Vector2 DesignSize = new(1920, 1080);
        private CancellationTokenSource? presetCancellation;

        // The share of a load's time spent when a phase finishes
        // (C3LoadProfiler), from a cold Custom Game launch on the child
        // server, whose start takes the first quarter; and the step that
        // follows the phase (ui.loading.step.<step>) where it starts one. A
        // launch that skips a phase jumps past it.
        private static readonly IReadOnlyDictionary<string, (float Share, string? Step)> Milestones =
            new Dictionary<string, (float Share, string? Step)>
        {
            ["catalogs/gameplay data"] = (.29f, "data"),
            ["catalogs/object catalog"] = (.31f, null),
            ["catalogs/build"] = (.33f, "world"),
            ["map/native stream parse"] = (.34f, null),
            ["world/navigation materialization"] = (.35f, null),
            ["world/entity materialization"] = (.36f, null),
            ["world/server materialization"] = (.37f, null),
            ["world/client preparation"] = (.38f, "terrain"),
            ["presentation/terrain"] = (.39f, "objects"),
            ["preload/actor plan"] = (.4f, null),
            ["preload/object preparation"] = (.77f, null),
            ["preload/render catalog"] = (.87f, "effects"),
            ["preload/combat effects and projectiles"] = (.89f, null),
            ["preload/audio pass"] = (.9f, null),
            ["preload/death effects"] = (.92f, "scenery"),
            ["presentation/objects"] = (.94f, null),
            ["presentation/edge world"] = (.96f, "armies"),
            ["presentation/initial replicas"] = (.995f, "graphics"),
            ["presentation/GPU uploads"] = (1f, null)
        };

        // The launch the milestones come from, in seconds.
        private const double ReferenceSeconds = 42.4;

        // The session whose loading screens count this one while it is on a panel.
        private C3SessionUi? attachedTo;
        private readonly C3Image artwork;
        private readonly VisualElement vignette;
        private readonly VisualElement shade;
        private readonly VisualElement layout;
        private readonly VisualElement match;
        private readonly C3Flex players;
        private readonly VisualElement roster;
        // The Bot column, by which the roster widens when a bot plays.
        private const float BotWidth = 175;
        private readonly VisualElement minimapFrame;
        private readonly VisualElement minimap;
        private readonly C3Flex settings;
        private readonly Label status;
        private readonly Label percent;
        private readonly VisualElement meter;
        private C3UiScale? uiScale;
        private readonly object progressLock = new();
        private float progress;
        // When progress last moved (Stopwatch timestamp).
        private long reachedAt = Stopwatch.GetTimestamp();
        private float shownProgress = -1;
        // The step the farthest phase reached started, if any; until then
        // the launch's own status.
        private float stepShare = -1;
        private string? step;
        private string statusText = string.Empty;
        private readonly C3UiText text;

        // load: the load whose phases move its progress. hint: the text key
        // of the hint to show; by default one drawn from them all (Hints).
        public C3LoadingScreen(C3UiText text, C3LoadProgress load, string? hint = null)
        {
            this.text = text;
            name = "loading-screen";
            AddToClassList("c3-loading-screen");
            styleSheets.Add(Resources.Load<StyleSheet>("C3LoadingScreen")
                ?? throw new InvalidOperationException("C3LoadingScreen.uss is missing."));
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3LoadingScreen")
                ?? throw new InvalidOperationException("C3LoadingScreen.uxml is missing.");
            template.CloneTree(this);
            artwork = this.Q<C3Image>("artwork");
            artwork.Source = "hud-material://progressbar" + UnityEngine.Random.Range(1, 9);
            vignette = this.Q("vignette");
            shade = this.Q("shade");
            layout = this.Q("layout");
            match = this.Q("match");
            players = this.Q<C3Flex>("players");
            roster = this.Q("roster");
            minimapFrame = this.Q("minimap-frame");
            minimap = this.Q("minimap");
            settings = this.Q<C3Flex>("settings-rows");
            status = this.Q<Label>("stage");
            percent = this.Q<Label>("percent");
            meter = this.Q("meter");
            statusText = text.Key("mods.pleasewait", "Please wait");
            string[] hints = hint != null ? new[] { Hint(text, hint) }.OfType<string>().ToArray() : Hints(text);
            if (hints.Length > 0)
            {
                var label = new Label();
                C3UiText.Literal(label, hints[UnityEngine.Random.Range(0, hints.Length)]);
                this.Q("hint").Add(label);
            }
            ShowProgress();
            style.opacity = 0;
            focusable = true;
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                attachedTo = C3ControlsRoot.SessionOf(this)?.Ui;
                if (attachedTo != null) attachedTo.LoadingScreens++;
                uiScale = C3UiScale.Of(this);
                if (uiScale != null) uiScale.Changed += Arrange;
                load.PhaseFinished += Reach;
                // The art darkens towards its edges and under the panels.
                vignette.style.backgroundImage = Gradient(64, 64, (u, v) =>
                {
                    float distance = new Vector2(u - .5f, v - .5f).magnitude * 2;
                    return distance < .6f ? .25f * distance / .6f : Mathf.Lerp(.25f, .85f, (distance - .6f) / .4f);
                });
                shade.style.backgroundImage = Gradient(1, 64, (_, v) => .8f * (1 - v));
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                presetCancellation?.Cancel();
                if (attachedTo != null) attachedTo.LoadingScreens--;
                attachedTo = null;
                if (uiScale != null) uiScale.Changed -= Arrange;
                uiScale = null;
                load.PhaseFinished -= Reach;
                foreach (VisualElement layer in new[] { vignette, shade })
                {
                    C3GeneratedObject.Destroy(layer.style.backgroundImage.value.texture);
                    layer.style.backgroundImage = StyleKeyword.None;
                }
                foreach (VisualElement content in minimap.Children())
                    (content as IDisposable)?.Dispose();
            });
            RegisterCallback<GeometryChangedEvent>(_ => Arrange());
            RegisterCallback<KeyDownEvent>(evt => evt.StopPropagation());
            schedule.Execute(ShowProgress).Every(50);
        }

        // The hints the screen picks from, in the interface's language with
        // the keys they teach as bound now; a hint about an unbound hotkey
        // is left out.
        public static string[] Hints(C3UiText text) => text.Texts.Hints.Values.SelectMany(keys => keys)
            .Select(key => Hint(text, key)).OfType<string>().ToArray();

        private static string? Hint(C3UiText text, string key) =>
            text.Hotkeys.WithKeys(text.Key(key, string.Empty)) is { Length: > 0 } hint ? hint : null;

        public void SetStatus(string message)
        {
            statusText = message;
            ShowProgress();
        }

        // The text of a load step, also the launch's own first steps.
        public static string Step(C3UiText text, string step) => text.Key($"ui.loading.step.{step}", string.Empty);

        // The match being loaded: its players, settings as (setting, value)
        // and minimap, which the screen disposes as it goes.
        public void ShowMatch(C3Process process, IReadOnlyList<C3LoadingPlayer> shown,
            IEnumerable<(string Setting, string Value)> rows, VisualElement? map)
        {
            presetCancellation?.Cancel();
            players.Clear();
            bool compact = shown.Count > 8;
            players.EnableInClassList("c3-loading-roster-compact", compact);
            players.Gap = compact ? C3Space.Hairline : C3Space.Tight;
            bool bots = shown.Any(player => player.Bot != null);
            roster.style.width = bots ? 420 + BotWidth : 420;
            var head = Row();
            // The heads stand over their columns, past the flags.
            var flagColumn = new VisualElement { pickingMode = PickingMode.Ignore };
            flagColumn.AddToClassList("c3-loading-flag");
            head.Add(flagColumn);
            head.Add(Cell(new C3LocalizedLabel("customgame.text.player", "Player"), 160, "c3-loading-head"));
            if (bots) head.Add(Cell(new C3LocalizedLabel("ui.cheats.bot", "Bot"), BotWidth, "c3-loading-head"));
            head.Add(Cell(new C3LocalizedLabel("customgame.text.nation", "Nation"), 110, "c3-loading-head"));
            head.Add(Cell(new C3LocalizedLabel("customgame.text.team", "Team"), 50, "c3-loading-head", "c3-loading-centered"));
            head.style.height = C3Size.Line;
            players.Add(head);
            foreach (C3LoadingPlayer player in shown)
            {
                var row = Row();
                var flag = new C3Image
                {
                    Source = "hud-material://customgame.flag.2",
                    Tint = C3PlayerColors.FlagOf(process, player.Color),
                    pickingMode = PickingMode.Ignore
                };
                flag.AddToClassList("c3-loading-flag");
                row.Add(flag);
                // Names are shown as given.
                Label name = Cell(new Label(), 160, "c3-loading-cell");
                C3UiText.Literal(name, player.Name);
                row.Add(name);
                if (bots)
                {
                    Label bot = Cell(new Label(), BotWidth, "c3-loading-cell");
                    C3UiText.Literal(bot, player.Bot ?? string.Empty);
                    row.Add(bot);
                }
                row.Add(Cell(new Label(player.Nation), 110, "c3-loading-cell"));
                row.Add(Cell(new Label(player.Team == 0 ? "–" : player.Team.ToString(CultureInfo.CurrentCulture)), 50,
                    "c3-loading-cell", "c3-loading-centered"));
                players.Add(row);
            }

            ShowSettings(rows);

            minimap.Clear();
            if (map != null) minimap.Add(map);
            minimapFrame.style.display = map != null ? DisplayStyle.Flex : DisplayStyle.None;
            match.style.display = DisplayStyle.Flex;
        }

        private void ShowSettings(IEnumerable<(string Setting, string Value)> rows)
        {
            settings.Clear();
            foreach ((string setting, string value) in rows)
            {
                var row = Row();
                Label label = Cell(new Label(setting), 0, "c3-loading-cell");
                label.style.flexGrow = 1;
                row.Add(label);
                row.Add(Cell(new Label(value), 0, "c3-loading-cell", "c3-loading-value"));
                settings.Add(row);
            }

        }

        // A generated match's countries; player: the name of who plays the
        // country of a slot, unless a bot does. known: whether the player
        // knows a country's nation, by its index; another shows as Random,
        // as the lobby did.
        public void ShowMatch(C3Process process, C3MatchSetup setup, Func<int, string> player, Func<int, bool> known,
            VisualElement? map, C3MatchPresets? presets = null)
        {
            var shown = new List<C3LoadingPlayer>();
            for (int index = 0; index < setup.Countries.Count; index++)
            {
                C3MatchCountry country = setup.Countries[index];
                shown.Add(new C3LoadingPlayer(country.Bot is { } bot ? text.BotPlayerName(country.NameKey, bot) : player(country.Slot),
                    known(index) ? text.Country(country.CountrySid) : text.Translate("Random"), country.Team,
                    country.Color, country.Bot is { } type ? text.BotLabel(type) : null));
            }
            ShowMatch(process, shown, presets != null
                ? C3MatchSettingsPanel.LoadingSettings(text, presets, setup) : Array.Empty<(string, string)>(), map);
            if (presets != null) return;
            var request = new CancellationTokenSource();
            presetCancellation = request;
            C3Background.Run("loading screen presets", async () =>
            {
                try
                {
                    C3MatchPresets ready = await C3WorldCatalogLoader.SummaryPresetsAsync(process.Install, setup.Rules,
                        cancellationToken: request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    ShowSettings(C3MatchSettingsPanel.LoadingSettings(text, ready, setup));
                }
                finally
                {
                    if (presetCancellation == request) presetCancellation = null;
                    request.Dispose();
                }
            }, request.Token);
        }

        // Whether the player of country local (null: watching every country;
        // negative: none known) sees country index's side: its own or an ally's.
        public static bool Allied(IReadOnlyList<int> teams, int? local, int index) =>
            local is not { } own || own >= 0 && (index == own || teams[index] != 0 && teams[index] == teams[own]);

        private static C3Flex Row()
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            row.AddToClassList("c3-loading-row");
            return row;
        }

        private static Label Cell(Label label, float width, params string[] classes)
        {
            label.pickingMode = PickingMode.Ignore;
            if (width > 0) label.style.width = width;
            foreach (string className in classes) label.AddToClassList(className);
            return label;
        }

        // On the thread that finished the phase.
        private void Reach(string phase)
        {
            if (!Milestones.TryGetValue(phase, out var reached)) return;
            lock (progressLock)
            {
                if (reached.Share > progress)
                {
                    progress = reached.Share;
                    reachedAt = Stopwatch.GetTimestamp();
                }
                if (reached.Step == null || reached.Share < stepShare) return;
                stepShare = reached.Share;
                step = reached.Step;
            }
        }

        private void ShowProgress()
        {
            float reached;
            long since;
            string? reachedStep;
            lock (progressLock)
            {
                reached = progress;
                since = reachedAt;
                reachedStep = step;
            }
            string text = reachedStep == null ? statusText : Step(this.text, reachedStep);
            if (status.text != text) status.text = text;
            // Between phases the bar heads for the next one at the measured
            // load's pace, slowing so it never arrives before the phase ends;
            // a phase that ends early is caught up over a few ticks.
            float next = 1;
            foreach ((float share, _) in Milestones.Values)
                if (share > reached && share < next) next = share;
            double elapsed = (Stopwatch.GetTimestamp() - since) / (double)Stopwatch.Frequency;
            double expected = Math.Max((next - reached) * ReferenceSeconds, .1);
            float target = reached + (next - reached) * (float)(1 - Math.Exp(-elapsed / expected));
            float shown = shownProgress < 0 ? target : Mathf.Max(shownProgress, Mathf.Lerp(shownProgress, target, .25f));
            if (Mathf.Abs(shown - shownProgress) < .0005f) return;
            shownProgress = shown;
            meter.style.width = Length.Percent(shown * 100);
            percent.text = Mathf.FloorToInt(shown * 100).ToString(CultureInfo.CurrentCulture) + "%";
        }

        internal static Texture2D Gradient(int width, int height, Func<float, float, float> alpha)
        {
            var texture = C3GeneratedObject.Mark(new Texture2D(width, height, TextureFormat.RGBA32, false)
            {
                name = "C3 Loading Shade", wrapMode = TextureWrapMode.Clamp
            });
            var pixels = new Color32[width * height];
            // Rows run bottom up: v is 0 at the bottom edge.
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                pixels[y * width + x] = new Color32(0, 0, 0,
                    (byte)Mathf.RoundToInt(Mathf.Clamp01(alpha((x + .5f) / width, (y + .5f) / height)) * 255));
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return texture;
        }

        private void Arrange()
        {
            float height = contentRect.height;
            // The original's progress bar size, scaled together above 1080p.
            float scale = Mathf.Max(1, Mathf.Min(contentRect.width / 1920, height / 1080));
            float referenceHeight = height / scale;
            artwork.style.width = (referenceHeight < 850 ? 1440 : referenceHeight < 950 ? 1687 : 1920) * scale;
            artwork.style.height = (referenceHeight < 850 ? 768 : referenceHeight < 950 ? 900 : 1024) * scale;
            C3UiScale.Of(this)?.FitDesign(layout, contentRect.size, DesignSize, new Rect(Vector2.zero, DesignSize));
        }

        public async Task FadeToAsync(float opacity, float duration, CancellationToken cancellationToken)
        {
            float from = style.opacity.value;
            double started = Time.realtimeSinceStartupAsDouble;
            float fade;
            do
            {
                await Awaitable.NextFrameAsync(cancellationToken);
                fade = Mathf.Clamp01((float)(Time.realtimeSinceStartupAsDouble - started) / duration);
                style.opacity = Mathf.Lerp(from, opacity, Mathf.SmoothStep(0, 1, fade));
            } while (fade < 1);
            // Present the opaque artwork before synchronous loading work starts.
            await Awaitable.NextFrameAsync(cancellationToken);
        }
    }
}
