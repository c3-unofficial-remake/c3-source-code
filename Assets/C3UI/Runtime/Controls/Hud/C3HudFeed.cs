// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using UnityEngine;

namespace C3UI.Controls.Hud
{
    // How a HUD feed line lives, in seconds: it fades in, stays fully
    // visible, then fades out and leaves the feed.
    public readonly struct C3HudFeedTiming
    {
        public C3HudFeedTiming(float fadeIn, float visible, float fadeOut)
        {
            FadeIn = fadeIn;
            Visible = visible;
            FadeOut = fadeOut;
        }

        // The original's log messages: a 0.75 s fade in, opaque until 8 s,
        // gone at 9 s.
        public static C3HudFeedTiming Notifications => new(3f / 4, 8f, 9f - 8f);

        // The original's chat messages: no fade in, opaque until 16 s, gone
        // at 17 s.
        public static C3HudFeedTiming Chat => new(0f, 16f, 17f - 16f);

        public float FadeIn { get; }
        public float Visible { get; }
        public float FadeOut { get; }
        public float Lifetime => Visible + FadeOut;

        public float Opacity(double age)
        {
            if (age < 0) return 0;
            if (age < FadeIn) return (float)(age / FadeIn);
            if (age <= Visible) return 1;
            return FadeOut <= 0 ? 0 : Mathf.Clamp01(1 - (float)(age - Visible) / FadeOut);
        }
    }

    // Where a feed line's fact happened: the object there, 0 for none, and
    // where it was when the fact was raised. A ping of an action or of a
    // HUD fact also names the cell or part of the HUD it points at.
    public readonly struct C3HudPlace
    {
        public C3HudPlace(ulong entityId, Vector3 position, string? cell = null, bool located = true)
        {
            EntityId = entityId;
            Position = position;
            Cell = cell;
            Located = located;
        }

        public ulong EntityId { get; }
        public Vector3 Position { get; }
        public string? Cell { get; }
        // False for a part of the HUD alone, such as a resource: a click
        // outlines it and leaves the view.
        public bool Located { get; }
    }

    // The notification feed's lines, oldest first: the original's log
    // messages and this client's rejections. It allocates nothing after
    // construction.
    public sealed class C3NotificationFeedModel
    {
        // The original's log line limit.
        public const int MaximumLines = 8;

        private readonly Line[] lines = new Line[MaximumLines];
        private ulong added;

        public struct Line
        {
            public string Text;
            public string? Name;
            public string? Prefix;
            public string? Suffix;
            public Color NameColour;
            public C3NotificationKind Kind;
            public C3LogMessage Message;
            public ulong SubjectEntityId;
            public C3HudPlace? Place;
            public bool AllowsDuplicates;
            public double Created;
            // Tells a line apart as older ones leave and it moves up.
            public ulong Serial;
        }

        public int Count { get; private set; }

        public void Clear()
        {
            System.Array.Clear(lines, 0, Count);
            Count = 0;
        }

        public ref readonly Line this[int index] => ref lines[index];

        // The original adds nothing for a line equal to a shown one (same id
        // and text) unless either allows duplicates; the shown line is kept at
        // most two seconds old instead. A full feed drops new lines. Returns
        // whether a line was added.
        public bool Add(string text, C3NotificationKind kind, C3LogMessage message, bool allowsDuplicates, double now,
            string? name = null, Color nameColour = default,
            string? prefix = null, string? suffix = null, ulong subjectEntityId = 0, C3HudPlace? place = null)
        {
            if (!allowsDuplicates)
            {
                int first = message == C3LogMessage.UnitInfo && Count > 0 ? Count - 1 : 0;
                for (int index = first; index < Count; index++)
                {
                    ref Line line = ref lines[index];
                    if (line.AllowsDuplicates || line.Message != message || line.Text != text ||
                        line.SubjectEntityId != subjectEntityId) continue;
                    if (now - line.Created > 2) line.Created = now - 2;
                    return false;
                }
            }

            if (Count == MaximumLines) return false;
            lines[Count++] = new Line
            {
                Text = text, Name = name, NameColour = nameColour, Prefix = prefix, Suffix = suffix,
                Kind = kind, Message = message, SubjectEntityId = subjectEntityId, Place = place,
                AllowsDuplicates = allowsDuplicates, Created = now, Serial = ++added
            };
            return true;
        }

        public void Expire(double now, C3HudFeedTiming timing)
        {
            int kept = 0;
            for (int index = 0; index < Count; index++)
            {
                if (now - lines[index].Created >= timing.Lifetime) continue;
                lines[kept++] = lines[index];
            }

            for (int index = kept; index < Count; index++) lines[index] = default;
            Count = kept;
        }
    }
}
