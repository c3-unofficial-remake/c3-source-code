// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // In-mission briefing and choice dialog framed in the metallic bamboo border
    // around parchment, with a centered portrait, left-aligned body text, and
    // centered plain-ink clickable answers. The window grows with its text, as
    // the original's does; past the screen's height it stops there and the
    // text scrolls rather than the window shrinking.
    public sealed class C3MissionDialog : C3Screen
    {
        private readonly VisualElement shell;
        private readonly List<C3Button> answerButtons = new();
        private C3SessionUi? attachedUi;
        private bool submitted;

        public C3MissionDialog(
            int queryIndex,
            string message,
            string portraitMaterial,
            IReadOnlyList<(int ResultIndex, string Text, bool Enabled)> answers)
        {
            QueryIndex = queryIndex;
            MessageText = message ?? string.Empty;
            AddToClassList("c3-confirm-dialog");
            AddToClassList("c3-mission-dialog");
            name = "mission-dialog";
            styleSheets.Add(Resources.Load<StyleSheet>("C3Menu")
                ?? throw new InvalidOperationException("C3Menu.uss is missing."));
            focusable = true;

            shell = new VisualElement { name = "bamboo-window" };
            shell.AddToClassList("c3-mission-dialog-window");
            Add(shell);

            VisualElement backing = new() { name = "bamboo-backing", pickingMode = PickingMode.Ignore };
            backing.AddToClassList("c3-mission-dialog-backing");
            shell.Add(backing);

            Paper = new C3Paper { name = "paper" };
            Paper.AddToClassList("c3-mission-dialog-paper");
            shell.Add(Paper);

            C3Flex layout = new()
            {
                name = "layout",
                Grow = 1,
                Shrink = 1,
                Gap = C3Space.Gap,
                Padding = new C3Insets(C3Space.Inset, C3Space.None, C3Space.Tight)
            };
            layout.style.minHeight = 0;
            Paper.Add(layout);

            if (!string.IsNullOrWhiteSpace(portraitMaterial))
            {
                C3Image portrait = new()
                {
                    name = "portrait",
                    Source = portraitMaterial.StartsWith("hud-material://", StringComparison.OrdinalIgnoreCase)
                        ? portraitMaterial
                        : "hud-material://" + portraitMaterial,
                    BackgroundSize = C3BackgroundSize.Contain,
                    BackgroundPosition = new Vector2(0.5f, 0.5f)
                };
                portrait.AddToClassList("c3-mission-dialog-portrait");
                layout.Add(portrait);
            }

            // The briefing lies on the parchment, so the view draws no skin.
            C3ScrollView messageScroll = new()
            {
                name = "message-scroll",
                Skin = false,
                horizontalScrollerVisibility = ScrollerVisibility.Hidden
            };
            messageScroll.AddToClassList("c3-mission-dialog-scroll");
            // A scrollbar stands in the margin beside the column, so the text
            // keeps its width when it scrolls.
            void KeepColumn(GeometryChangedEvent _)
            {
                IResolvedStyle scroller = messageScroll.verticalScroller.resolvedStyle;
                messageScroll.style.marginRight = scroller.display == DisplayStyle.Flex && scroller.width > 0
                    ? -scroller.width
                    : StyleKeyword.Null;
            }
            messageScroll.contentViewport.RegisterCallback<GeometryChangedEvent>(KeepColumn);
            messageScroll.verticalScroller.RegisterCallback<GeometryChangedEvent>(KeepColumn);
            Label body = new(MessageText) { name = "message" };
            body.AddToClassList("c3-mission-dialog-message");
            messageScroll.Add(body);
            layout.Add(messageScroll);

            VisualElement answersContainer = new() { name = "answers" };
            answersContainer.AddToClassList("c3-mission-dialog-answers");
            layout.Add(answersContainer);

            if (answers.Count == 0)
            {
                C3Button ok = CreateAnswerButton(0, -1, "@gui.ok");
                answersContainer.Add(ok);
                answerButtons.Add(ok);
            }
            else
            {
                for (int i = 0; i < answers.Count; i++)
                {
                    string caption = string.IsNullOrWhiteSpace(answers[i].Text) ? "@gui.ok" : answers[i].Text;
                    C3Button button = CreateAnswerButton(i, answers[i].ResultIndex, caption);
                    button.SetEnabled(answers[i].Enabled);
                    answersContainer.Add(button);
                    answerButtons.Add(button);
                }
            }

            C3MaterialFrame bambooFrame = new()
            {
                name = "bamboo-frame",
                Material = "bambooframe",
                pickingMode = PickingMode.Ignore
            };
            bambooFrame.Query<VisualElement>().ForEach(part => part.pickingMode = PickingMode.Ignore);
            bambooFrame.AddToClassList("c3-mission-dialog-bamboo");
            shell.Add(bambooFrame);

            // Mission dialogs require clicking an answer; Escape does not dismiss them
            // or unpause the match beneath them.
            C3Layers.Register(this, () => true);
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                if (attachedUi == null && C3ControlsRoot.SessionOf(this) is { } attachedSession)
                {
                    attachedUi = attachedSession.Ui;
                    attachedUi.ShowModal(this, allowsGameMenu: true);
                }
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                if (attachedUi != null)
                {
                    attachedUi.HideModal(this);
                    attachedUi = null;
                }
            });
        }

        public int QueryIndex { get; }
        public string MessageText { get; }
        public C3Paper Paper { get; }
        public IReadOnlyList<C3Button> AnswerButtons => answerButtons;

        // Region that stays clickable through the backdrop (the HUD's Game Menu button).
        public Func<Rect>? PassThrough { get; set; }

        public override bool ContainsPoint(Vector2 localPoint) =>
            base.ContainsPoint(localPoint) && PassThrough?.Invoke().Contains(this.LocalToWorld(localPoint)) != true;

        public event Action<int, int>? Answered;

        public void Open(VisualElement owner) =>
            C3Layers.Open(this, shell, owner, Close, tallest => shell.style.maxHeight = tallest);

        public void Close() => RemoveFromHierarchy();

        private C3Button CreateAnswerButton(int index, int resultIndex, string caption)
        {
            C3Button button = new()
            {
                name = $"answer-{index}",
                Size = C3ButtonSize.Plain,
                Caption = caption
            };
            button.AddToClassList("c3-mission-dialog-answer");
            button.clicked += () => Choose(resultIndex);
            return button;
        }

        private void Choose(int resultIndex)
        {
            if (submitted) return;
            submitted = true;
            foreach (C3Button button in answerButtons) button.SetEnabled(false);
            Answered?.Invoke(QueryIndex, resultIndex);
        }
    }
}
