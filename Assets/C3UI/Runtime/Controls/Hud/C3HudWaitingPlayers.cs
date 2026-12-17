// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // The original's pause paper. While a network match waits for its
    // players: "Waiting for players loading:" and every human player, light
    // once loaded and dark until then. While a network match is paused: who
    // paused it, and under the Competitive pause rule how long until it
    // resumes by itself. Unlike the original it does not dim the screen; as
    // in the original, whose paper and mask take no events, it leaves the
    // pointer to the game, so the player can select and use the menu
    // meanwhile.
    public sealed class C3HudWaitingPlayers : VisualElement
    {
        private readonly C3Paper paper = new() { pickingMode = PickingMode.Ignore };
        private readonly IVisualElementScheduledItem countdown;
        private Label? resumesIn;
        private double resumesAt;

        public C3HudWaitingPlayers()
        {
            name = "waiting-players";
            AddToClassList("c3-hud-waiting-players");
            pickingMode = PickingMode.Ignore;
            // The paper's frame parts too: clicks go through to the world.
            paper.Query<VisualElement>().ForEach(element => element.pickingMode = PickingMode.Ignore);
            Add(paper);
            countdown = schedule.Execute(ShowResumesIn).Every(250);
            countdown.Pause();
            Hide();
        }

        public void Show(IEnumerable<(string Name, bool Joined)> players) =>
            Show(new C3LocalizedLabel("internet.waitplayerslist", "Waiting for players loading:"), players);

        // title: the paper's first line, already localised; resumesAt: when
        // the pause resumes by itself, on Time.realtimeSinceStartupAsDouble,
        // counted down on a second line; hint: how to resume, a line under it.
        public void ShowPause(string title, double? resumesAt = null, string? hint = null)
        {
            Show(new Label(title) { enableRichText = false }, System.Array.Empty<(string, bool)>());
            if (hint != null)
                paper.Add(new Label(hint) { name = "resume-hint", pickingMode = PickingMode.Ignore, enableRichText = false });
            if (resumesAt is not { } at) return;
            this.resumesAt = at;
            resumesIn = new Label { name = "resumes-in", pickingMode = PickingMode.Ignore, enableRichText = false };
            paper.Add(resumesIn);
            ShowResumesIn();
            countdown.Resume();
        }

        public void Hide()
        {
            style.display = DisplayStyle.None;
            paper.Clear();
            StopCountdown();
        }

        private void ShowResumesIn()
        {
            if (resumesIn == null) return;
            int seconds = Mathf.Max(0, Mathf.CeilToInt((float)(resumesAt - Time.realtimeSinceStartupAsDouble)));
            resumesIn.text = C3UiText.KeyOf(this, "ui.match.resumes_in", "Resumes in %time%")
                .Replace("%time%", $"{seconds / 60}:{seconds % 60:00}");
        }

        private void StopCountdown()
        {
            resumesIn = null;
            countdown.Pause();
        }

        private void Show(Label title, IEnumerable<(string Text, bool Lit)> lines)
        {
            paper.Clear();
            StopCountdown();
            title.pickingMode = PickingMode.Ignore;
            paper.Add(title);
            foreach ((string text, bool lit) in lines)
            {
                var label = new Label(text) { pickingMode = PickingMode.Ignore, enableRichText = false };
                label.AddToClassList(lit ? "c3-waiting-loaded" : "c3-waiting-loading");
                paper.Add(label);
            }

            style.display = DisplayStyle.Flex;
        }
    }
}
