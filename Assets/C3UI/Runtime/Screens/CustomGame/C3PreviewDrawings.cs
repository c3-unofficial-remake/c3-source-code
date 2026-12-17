// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Screens.UnitControl;
using UnityEngine;

namespace C3UI.Screens.CustomGame
{
    // The lines drawn on the room's map, kept across the room and its
    // loading screen: each grows chunk by chunk as it streams in (a late
    // chunk lands at its place) and fades out Seconds after its last point.
    // A line stays with the team it was drawn for: this player sees its own
    // and those of the team it is on now. Pings live the same way, each the
    // match's ping marker at its point; one sent with no team is everyone's.
    internal sealed class C3PreviewDrawings
    {
        // As long as a match ping or drawing shows (C3MatchNotices.PingSeconds).
        public const float Seconds = 10f;

        private sealed class Stroke
        {
            public int Sender;
            public int Team;
            public uint Id;
            public Vector2[] Points = Array.Empty<Vector2>();
            public Color Colour;
            public double Last;
            public bool Ping;
        }

        private readonly List<Stroke> strokes = new();
        private readonly List<C3MinimapPing> shown = new();

        public Func<double> Clock { get; set; } = () => Time.realtimeSinceStartupAsDouble;
        // Who looks: its player id and the team its seat is on now.
        public Func<(int Id, int Team)> Viewer { get; set; } = () => (-1, 0);
        public int Version { get; private set; }
        private uint drawn;

        // A stroke id for this player's next line, the room's and the
        // loading screen's alike.
        public uint NextStroke() => ++drawn;

        // This player's own line, whole as it grows: shown at once, one line
        // from its first point; the room screen drops the host's echo of it.
        public void AddOwn(uint strokeId, IReadOnlyList<Vector2> points, Color colour)
        {
            (int id, int team) = Viewer();
            Add(id, team, strokeId, 0, points, colour);
        }

        public void Add(int sender, int team, uint strokeId, uint offset, IReadOnlyList<Vector2> points, Color colour)
        {
            Stroke? stroke = strokes.Find(each => !each.Ping && each.Sender == sender && each.Id == strokeId);
            if (stroke == null) strokes.Add(stroke = new Stroke { Sender = sender, Team = team, Id = strokeId });
            int length = Math.Max(stroke.Points.Length, (int)offset + points.Count);
            var merged = new Vector2[length];
            for (int index = 0; index < length; index++)
                merged[index] = index < stroke.Points.Length ? stroke.Points[index] : new Vector2(float.NaN, float.NaN);
            for (int index = 0; index < points.Count; index++) merged[offset + index] = points[index];
            stroke.Points = merged;
            stroke.Colour = colour;
            stroke.Last = Clock();
            Version++;
        }

        // This player's own ping, shown at once; the room screen drops the
        // host's echo of it.
        public void AddOwnPing(Vector2 point, Color colour)
        {
            (int id, int team) = Viewer();
            AddPing(id, team, point, colour);
        }

        public void AddPing(int sender, int team, Vector2 point, Color colour)
        {
            strokes.Add(new Stroke { Sender = sender, Team = team, Points = new[] { point }, Colour = colour, Last = Clock(), Ping = true });
            Version++;
        }

        // The lines and pings this player sees now, as the minimap draws them.
        public IReadOnlyList<C3MinimapPing> Shown()
        {
            double now = Clock();
            strokes.RemoveAll(stroke => now - stroke.Last >= Seconds);
            (int id, int team) = Viewer();
            shown.Clear();
            foreach (Stroke stroke in strokes)
            {
                bool everyone = stroke.Ping && stroke.Team == 0;
                if (stroke.Sender != id && !everyone && (stroke.Team == 0 || stroke.Team != team)) continue;
                Vector2 first = Array.Find(stroke.Points, point => !float.IsNaN(point.x));
                float age = (float)((now - stroke.Last) / Seconds);
                shown.Add(stroke.Ping ? new C3MinimapPing(first, stroke.Colour, age) : new C3MinimapPing(first, stroke.Colour, age, stroke.Points));
            }
            return shown;
        }

        public void Clear()
        {
            strokes.Clear();
            Version++;
        }
    }
}
