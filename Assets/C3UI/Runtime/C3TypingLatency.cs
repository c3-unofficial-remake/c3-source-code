// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;

namespace C3UI
{
    // How long a typed character takes to show while a text field has focus:
    // from the character's input event to the first input update after the
    // frame that changed the field's text, that is after that frame was
    // presented. Logs a summary only while there are samples.
    internal sealed class C3TypingLatency
    {
        internal const double SummarySeconds = 10;
        // A character that changes no text, as in a full field, stops waiting.
        internal const double GiveUpSeconds = 2;
        private readonly List<double> arriving = new();
        private readonly List<double> pending = new();
        private readonly C3TickHistogram window = new();
        private double windowStart;
        private string? lastText;

        internal bool Focused { get; private set; }

        // A character's input event at its input-timeline time.
        internal void Keystroke(double time)
        {
            if (Focused) arriving.Add(time);
        }

        // Once per input update: the focused text field's text, or null when
        // none has focus. Returns a summary line when one is due.
        internal string? Update(double now, string? text)
        {
            Focused = text != null;
            if (!Focused)
            {
                arriving.Clear();
                pending.Clear();
            }
            else if (pending.Count > 0 && lastText != null && !string.Equals(text, lastText, StringComparison.Ordinal))
            {
                if (window.Count == 0) windowStart = now;
                foreach (double time in pending) window.Add(Math.Max(0, now - time) * 1000);
                pending.Clear();
            }
            else
            {
                for (int index = pending.Count - 1; index >= 0; index--)
                    if (now - pending[index] > GiveUpSeconds) pending.RemoveAt(index);
            }
            // Characters from this update show at the earliest in the next.
            pending.AddRange(arriving);
            arriving.Clear();
            lastText = text;
            if (window.Count == 0 || now - windowStart < SummarySeconds) return null;
            string line = FormattableString.Invariant(
                $"C3 typing: count={window.Count} ms(p50/p95/max)={window.Percentile(.5):F1}/{window.Percentile(.95):F1}/{window.Maximum:F1} window={now - windowStart:F1}s");
            window.Clear();
            return line;
        }
    }
}
