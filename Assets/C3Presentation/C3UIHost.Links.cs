// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // Opening the session's game links (C3GameLinks): a paper when one
    // opens nothing, or over a match it would leave.
    public sealed partial class C3UIHost
    {
        private C3GameLink? pendingLink;
        // The player chose to leave its match for the link, which opens once
        // the match is gone.
        private bool leavingForLink;
        private C3ConfirmDialog? linkPaper;

        private void ListenForLinks()
        {
            session.Links.Received += ReceiveLink;
            session.Links.Start(listens: ownsSession);
        }

        private void ReleaseLinks()
        {
            session.Links.Received -= ReceiveLink;
            session.Links.Stop();
            CloseLinkPaper();
        }

        // The newest link replaces one still waiting.
        private void ReceiveLink(string text)
        {
            if (!session.Rooms.OpensLinks)
            {
                Debug.Log($"C3 links: this build has no online play; {text} is ignored.");
                return;
            }

            C3WindowFrame.Activate();
            CloseLinkPaper();
            pendingLink = C3GameLink.Parse(text, warning => Debug.LogWarning($"C3 links: {warning}"));
            leavingForLink = false;
            if (pendingLink == null)
            {
                Debug.LogWarning($"C3 links: {text} joins or watches no room.");
                ShowLinkError(text);
                return;
            }
            Debug.Log($"C3 links: opening {pendingLink}");
        }

        private void OpenPendingLink()
        {
            // A screen change may take the paper away unanswered.
            if (pendingLink is not { } link || session.Flow.Transitioning || disclaimer?.parent != null ||
                linkPaper?.panel != null || controls == null || mainMenu == null)
                return;
            if (session.Match.Current != null)
            {
                if (!leavingForLink) AskLeavingForLink();
                return;
            }

            pendingLink = null;
            leavingForLink = false;
            if (multiplayer?.Screen.parent != controls)
            {
                ShowMainMenu();
                OpenMultiplayer(null);
            }
            multiplayer?.OpenLink(link);
        }

        private void ShowLinkError(string text)
        {
            var paper = new C3ConfirmDialog(session.Text.Key("ui.link.failed", "The link does not open"),
                session.Text.Key("ui.link.invalid", "%link% joins or watches no room.").Replace("%link%", text.Trim()),
                "@btn.close", "@btn.close");
            paper.ConfirmButton.style.display = DisplayStyle.None;
            paper.Cancelled += CloseLinkPaper;
            OpenLinkPaper(paper);
        }

        private void AskLeavingForLink()
        {
            var paper = new C3ConfirmDialog(session.Text.Key("ui.link.leave_title", "Open the link"),
                session.Text.Key("ui.link.leave_match", "Leave this match for the link's room?"),
                session.Text.Key("ui.link.leave", "Leave the match"), "@btn.cancel");
            paper.Confirmed += () =>
            {
                CloseLinkPaper();
                leavingForLink = true;
                AbandonMatch();
            };
            paper.Cancelled += () =>
            {
                CloseLinkPaper();
                pendingLink = null;
            };
            OpenLinkPaper(paper);
        }

        private void OpenLinkPaper(C3ConfirmDialog paper)
        {
            if (controls == null) return;
            linkPaper = paper;
            paper.Open(controls);
        }

        private void CloseLinkPaper()
        {
            linkPaper?.RemoveFromHierarchy();
            linkPaper = null;
        }
    }
}
