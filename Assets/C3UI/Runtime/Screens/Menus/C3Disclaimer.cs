// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3UI.Controls;
using C3UI.Localization;
using UnityEngine.UIElements;
using UnityEngine.UIElements.Experimental;

namespace C3UI.Screens.Menu
{
    /// <summary>
    /// The notice that this is an unofficial fan project and, when a privacy
    /// policy is configured, the player's acceptance of it.
    /// </summary>
    public static class C3Disclaimer
    {
        private const float TextWidth = 400;

        /// <summary>
        /// Opens the notice over the owner; it closes, Confirmed, on its
        /// button, which waits for the acceptance box when there is a policy
        /// to accept. aboutUrl and privacyUrl: the configured pages, each
        /// used only when an absolute web address.
        /// </summary>
        public static C3ConfirmDialog Offer(VisualElement owner, string aboutUrl = "", string privacyUrl = "")
        {
            var paper = new C3ConfirmDialog("@ui.disclaimer.title", "@ui.disclaimer.message",
                "@ui.disclaimer.acknowledge", "@ui.disclaimer.acknowledge") { name = "disclaimer" };
            // A notice: acknowledging is its only answer.
            paper.CancelButton.style.display = DisplayStyle.None;
            paper.Confirmed += paper.RemoveFromHierarchy;
            string? about = C3TextMarkup.Url(aboutUrl), privacy = C3TextMarkup.Url(privacyUrl);
            string Text(string key, string fallback) => C3UiText.KeyOf(owner, key, fallback);
            string Link(string label, string? url) => url == null ? label : $"[{label}]({url})";

            VisualElement buttons = paper.Q("buttons");
            if (about != null || privacy != null)
            {
                var links = new Label { name = "disclaimer-links" };
                links.AddToClassList("c3-confirm-dialog-message");
                var shown = new System.Collections.Generic.List<string>();
                if (about != null) shown.Add(Link(Text("ui.disclaimer.about", "About"), about));
                if (privacy != null) shown.Add(Link(Text("ui.disclaimer.privacy_policy", "Privacy policy"), privacy));
                C3UiText.Literal(links, C3TextMarkup.Markdown(string.Join("  ·  ", shown), C3TextColors.InkLink));
                C3TextMarkup.Links(links, C3TextColors.InkLink, C3TextColors.InkLinkHover);
                buttons.parent.Insert(buttons.parent.IndexOf(buttons), links);
            }

            if (privacy == null)
            {
                paper.Cancelled += paper.RemoveFromHierarchy;
                paper.Open(owner);
                paper.schedule.Execute(() => paper.ConfirmButton.Focus()).ExecuteLater(1);
                return paper;
            }

            // Wide enough for the acceptance on one line in every locale; a
            // longer one widens the paper rather than wrap. Escape keeps it.
            paper.TextWidth = TextWidth;
            string acceptText = Text("ui.disclaimer.accept", "I have read and accept the %privacy_policy%").Replace("%privacy_policy%",
                Link(Text("ui.disclaimer.privacy_policy_words", "privacy policy"), privacy));
            var accept = new C3Checkbox(acceptText) { name = "accept-privacy" };
            C3UiText.Literal(accept.labelElement, C3TextMarkup.Markdown(acceptText, C3TextColors.InkLink));
            LinkWithoutToggling(accept);
            buttons.parent.Insert(buttons.parent.IndexOf(buttons), accept);

            paper.ConfirmButton.SetEnabled(false);
            accept.RegisterValueChangedCallback(evt => paper.ConfirmButton.SetEnabled(evt.newValue));
            paper.Open(owner);
            paper.schedule.Execute(() => accept.Focus()).ExecuteLater(1);
            return paper;
        }

        // A click on the label's link opens it and leaves the box as it is:
        // the press stops at the label before the toggle's click sees it.
        private static void LinkWithoutToggling(C3Checkbox box)
        {
            Label label = box.labelElement;
            C3TextMarkup.Links(label, C3TextColors.InkLink, C3TextColors.InkLinkHover);
            bool overLink = false;
            label.RegisterCallback<PointerOverLinkTagEvent>(_ => overLink = true);
            label.RegisterCallback<PointerOutLinkTagEvent>(_ => overLink = false);
            label.RegisterCallback<PointerLeaveEvent>(_ => overLink = false);
            label.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (overLink) evt.StopPropagation();
            });
            label.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (overLink) evt.StopPropagation();
            });
        }
    }
}
