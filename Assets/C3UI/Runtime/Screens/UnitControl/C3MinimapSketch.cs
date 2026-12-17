// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using UnityEngine;

namespace C3UI.Screens.UnitControl
{
    // A line drawn on a map with Ctrl held, in the match, the room or the
    // loading screen. The drawer's own line grows with every point it adds
    // (shown), one line from the first point on that its release leaves as it
    // is; the team gets it streamed, a chunk of new points at most every
    // ChunkSeconds or ChunkPoints, the last one on release. A press that
    // never moved is a click.
    public sealed class C3MinimapSketch
    {
        // The step between a line's points, as a share of the map.
        public const float Step = 0.01f;
        public const double ChunkSeconds = 0.1;
        public const int ChunkPoints = 16;
        private readonly List<Vector2> points = new();
        private readonly Action<uint, uint, uint, Vector2[]> send;
        private readonly Action<uint, IReadOnlyList<Vector2>> shown;
        private readonly Action<Vector2> click;
        private readonly Func<uint> nextStroke;
        private readonly Func<double> clock;
        private uint strokeId;
        private uint sequence;
        private int sent;
        private double sentAt;

        // send: a chunk, as the stroke, its sequence, its first point's index
        // and its points; shown: the drawer's own line as it grows, by its
        // stroke; click: a press that never moved; nextStroke: a stroke id
        // its sender has not used for a line still shown.
        public C3MinimapSketch(Action<uint, uint, uint, Vector2[]> send, Action<uint, IReadOnlyList<Vector2>> shown,
            Action<Vector2> click, Func<uint> nextStroke, Func<double>? clock = null)
        {
            this.send = send;
            this.shown = shown;
            this.click = click;
            this.nextStroke = nextStroke;
            this.clock = clock ?? (() => Time.realtimeSinceStartupAsDouble);
        }

        public bool Drawing { get; private set; }
        public IReadOnlyList<Vector2> Points => points;

        public void Begin(Vector2 at)
        {
            Drawing = true;
            points.Clear();
            points.Add(at);
            strokeId = nextStroke();
            sequence = 0;
            sent = 0;
            sentAt = clock();
        }

        // Whether the line grew.
        public bool Add(Vector2 at)
        {
            if (!Drawing || points.Count >= C3World.C3PingSend.MaximumStrokePoints ||
                Vector2.Distance(points[^1], at) < Step) return false;
            points.Add(at);
            shown(strokeId, points);
            if (points.Count - sent >= ChunkPoints || clock() - sentAt >= ChunkSeconds) Flush();
            return true;
        }

        // Release: the last chunk, or a click for a press that never moved.
        public void Finish()
        {
            if (!Drawing) return;
            if (points.Count >= 2) Flush();
            else if (points.Count == 1) click(points[0]);
            End();
        }

        // Escape, focus loss or a lost capture: the line ends as drawn, its
        // last chunk sent, and no click. True when one was drawn.
        public bool Cancel()
        {
            if (!Drawing) return false;
            Flush();
            End();
            return true;
        }

        private void End()
        {
            Drawing = false;
            points.Clear();
        }

        private void Flush()
        {
            if (points.Count < 2 || sent >= points.Count) return;
            var chunk = new Vector2[Math.Min(points.Count - sent, C3World.C3PingSend.MaximumChunkPoints)];
            for (int index = 0; index < chunk.Length; index++) chunk[index] = points[sent + index];
            send(strokeId, sequence++, (uint)sent, chunk);
            sent += chunk.Length;
            sentAt = clock();
        }
    }
}
