// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using UnityEngine;

namespace C3Audio
{
    // A merged world sound: its cue at a sound-grid cell's emitter.
    internal readonly struct C3SoundPlay
    {
        public C3SoundPlay(C3AudioCue cue, long emitter, Vector2 position)
        {
            Cue = cue;
            Emitter = emitter;
            Position = position;
        }

        public C3AudioCue Cue { get; }
        public long Emitter { get; }
        public Vector2 Position { get; }
    }

    // The original's world sounds only count requests per sound-grid cell and
    // kind; the sound control pass culls, merges and plays them.
    internal sealed class C3SoundRequestAggregator
    {
        public const float CellSize = 8f;

        // The sound pass runs on real time.
        public const float PassSeconds = 0.087f;

        // A request merges into the busiest cell within this many cells.
        private const int MergeCells = 8;

        // Requests farther than this plus the listener height and the
        // sound's radius are dropped before merging.
        private const float CullMargin = 40f;

        private readonly Dictionary<string, Kind> kinds = new(StringComparer.Ordinal);
        private readonly List<Kind> active = new();
        private float lastPass = float.NegativeInfinity;

        public void Add(C3AudioCue cue, Vector3 position)
        {
            if (!cue.IsValid)
            {
                return;
            }

            if (!kinds.TryGetValue(cue.Family, out Kind kind))
            {
                kind = new Kind(cue);
                kinds.Add(cue.Family, kind);
            }

            if (kind.Cells.Count == 0)
            {
                active.Add(kind);
            }

            Vector2Int cell = new(
                Mathf.FloorToInt(position.x / CellSize),
                Mathf.FloorToInt(position.z / CellSize));
            kind.Cells.TryGetValue(cell, out int count);
            kind.Cells[cell] = count + 1;
        }

        // Runs the pass when it is due and appends one play per surviving
        // cell and kind. False when the pass is not due yet.
        public bool Collect(
            float now,
            Vector3 listener,
            List<C3SoundPlay> plays)
        {
            if (now - lastPass <= PassSeconds && now >= lastPass)
            {
                return false;
            }

            lastPass = now;
            foreach (Kind kind in active)
            {
                kind.Merge(new Vector2(listener.x, listener.z), CullMargin + listener.y);
                foreach (KeyValuePair<Vector2Int, int> entry in kind.Cells)
                {
                    if (entry.Value > 0)
                    {
                        plays.Add(new C3SoundPlay(
                            kind.Cue,
                            Emitter(entry.Key),
                            Center(entry.Key)));
                    }
                }

                kind.Cells.Clear();
            }

            active.Clear();
            return true;
        }

        public static Vector2 Center(Vector2Int cell) =>
            new((cell.x + 0.5f) * CellSize, (cell.y + 0.5f) * CellSize);

        private static long Emitter(Vector2Int cell) =>
            ((long)cell.x << 32) | (uint)cell.y;

        private sealed class Kind
        {
            private readonly List<Vector2Int> order = new();

            public Kind(C3AudioCue cue)
            {
                Cue = cue;
            }

            public C3AudioCue Cue { get; }
            public Dictionary<Vector2Int, int> Cells { get; } = new();

            // The original walks the grid row by row. A cell beyond the cull
            // distance drops its requests; any other moves them into the
            // busiest cell within reach or takes that cell's in, whichever
            // holds more. Emptied cells leave the map, so later lookups miss
            // them.
            public void Merge(Vector2 listener, float cullMargin)
            {
                order.Clear();
                order.AddRange(Cells.Keys);
                order.Sort(static (a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
                float cull = cullMargin + Cue.Radius;
                foreach (Vector2Int cell in order)
                {
                    if (!Cells.TryGetValue(cell, out int count))
                    {
                        continue;
                    }

                    if (Vector2.Distance(Center(cell), listener) > cull)
                    {
                        Cells.Remove(cell);
                        continue;
                    }

                    // The original scans x offsets outermost and keeps the first
                    // strict maximum.
                    int busiest = 0;
                    Vector2Int target = default;
                    for (int dx = -MergeCells; dx <= MergeCells; dx++)
                    {
                        for (int dy = -MergeCells; dy <= MergeCells; dy++)
                        {
                            if (dx == 0 && dy == 0)
                            {
                                continue;
                            }

                            Vector2Int other = new(cell.x + dx, cell.y + dy);
                            if (Cells.TryGetValue(other, out int otherCount) &&
                                otherCount > busiest)
                            {
                                busiest = otherCount;
                                target = other;
                            }
                        }
                    }

                    if (busiest == 0)
                    {
                        continue;
                    }

                    if (busiest >= count)
                    {
                        Cells[target] = busiest + count;
                        Cells.Remove(cell);
                    }
                    else
                    {
                        Cells[cell] = count + busiest;
                        Cells.Remove(target);
                    }
                }
            }
        }
    }
}
