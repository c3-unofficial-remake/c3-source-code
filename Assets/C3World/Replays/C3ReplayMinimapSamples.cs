// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace C3World
{
    // Random access to the auxiliary minimap rows, independent of replica playback.
    internal sealed class C3ReplayMinimapSamples
    {
        internal readonly struct Key
        {
            internal Key(ulong tick, uint player, string background) { Tick = tick; Player = player; Background = background; }
            internal ulong Tick { get; }
            internal uint Player { get; }
            internal string Background { get; }
        }
        internal sealed class Sample
        {
            internal C3MatchMinimap.Marker[] Markers = Array.Empty<C3MatchMinimap.Marker>();
            internal byte[]? FogAlpha, Background;
            internal int Columns, Rows;
            internal Rect FogBounds;
            // Each player's score the viewer may see, by slot.
            internal IReadOnlyDictionary<uint, int> Scores = new Dictionary<uint, int>();
        }

        private readonly C3MatchContainerReader archive;
        private readonly ulong[] ticks;
        private readonly C3MatchImage[] backgrounds;
        private readonly C3WireOlderLayouts? older;
        // The last statistics row decoded: hovers mostly land on one row.
        private readonly object statisticsGate = new();
        private (ulong Tick, C3StatisticsState[] States)? statistics;
        internal C3MatchMeta Meta => archive.Meta;

        // older: the layouts the file's feed payloads are in.
        internal C3ReplayMinimapSamples(C3MatchContainerReader archive, C3WireOlderLayouts? older = null)
        {
            this.archive = archive;
            this.older = older;
            ticks = archive.MinimapTicks.Where(tick => archive.Contains(C3MatchMinimap.Entry(tick, "fog"))).ToArray();
            backgrounds = archive.Images.Where(image => image.Kind == "minimap").OrderBy(image => image.Tick).ToArray();
            if (ticks.Length == 0) return;
            if (Meta.map.width <= 0 || Meta.map.height <= 0)
                throw new InvalidDataException("Invalid minimap map dimensions.");
            foreach (C3MatchFilePlayer player in Meta.players)
                if (player.color < 0) throw new InvalidDataException("Invalid minimap player color.");
        }

        // Never borrow a future object/fog sample. A later first background is
        // useful for recordings whose only client image was added on export.
        // A recording without client images has an empty background: the
        // preview draws over the playing client's own minimap terrain.
        internal Key? At(ulong tick, uint player)
        {
            if (ticks.Length == 0) return null;
            int index = Array.BinarySearch(ticks, tick);
            if (index < 0) index = ~index - 1;
            if (index < 0) return null;
            string background = string.Empty;
            foreach (C3MatchImage image in backgrounds)
            {
                if (image.Tick > ticks[index] && background.Length > 0) break;
                background = image.Entry;
            }
            return new Key(ticks[index], player, background);
        }

        // Called only on a worker. Convert the binary visibility into upload
        // alpha there too; Unity only uploads the completed mask.
        internal Sample Read(Key key, bool background)
        {
            string overlay = C3MatchMinimap.Entry(key.Tick, "overlay");
            string fogEntry = C3MatchMinimap.Entry(key.Tick, "fog");
            bool stored = background && key.Background.Length > 0;
            archive.ValidateDecodeBudget(stored ? new[] { overlay, fogEntry, key.Background } : new[] { overlay, fogEntry });
            var fog = C3MatchMinimap.ReadFog(archive.Read(fogEntry));
            byte[]? alpha = fog.Pixels(key.Player);
            if (alpha != null)
                for (int index = 0; index < alpha.Length; index++) alpha[index] = alpha[index] == 0 ? (byte)255 : (byte)0;
            float size = Math.Max(Meta.map.width, Meta.map.height);
            return new Sample
            {
                Markers = C3MatchMinimap.ReadOverlay(archive.Read(overlay)),
                FogAlpha = alpha, Columns = fog.Columns, Rows = fog.Rows,
                FogBounds = Rect.MinMaxRect(fog.Origin.x / size + .5f, fog.Origin.y / size + .5f,
                    (fog.Origin.x + fog.Columns) / size + .5f, (fog.Origin.y + fog.Rows) / size + .5f),
                Background = stored ? archive.Read(key.Background) : null,
                Scores = ScoresAt(key.Tick)
            };
        }

        // Each statistics row holds its players' whole history: the first
        // row at or after the tick has their scores then. A replay shows
        // every player's, whoever is watched.
        private Dictionary<uint, int> ScoresAt(ulong tick)
        {
            var scores = new Dictionary<uint, int>();
            List<ulong> ticks = archive.StatisticsTicks;
            if (ticks.Count == 0) return scores;
            int index = ticks.BinarySearch(tick);
            ulong row = ticks[index >= 0 ? index : Math.Min(~index, ticks.Count - 1)];
            C3StatisticsState[] states;
            lock (statisticsGate)
            {
                if (statistics is not { } held || held.Tick != row)
                {
                    statistics = (row, archive.ReadStatistics(row).Values.Select(payload =>
                    {
                        var reader = new C3WireReader(C3ReplayFeed.Current(C3ReplayRecordKind.StatisticsState, payload, older));
                        return C3StatisticsState.Unmarshal(ref reader);
                    }).ToArray());
                }
                states = statistics.Value.States;
            }
            foreach (C3StatisticsState state in states)
            {
                int point = Array.FindLastIndex(state.History, sample => sample.Tick <= tick);
                if (point >= 0) scores[state.Slot] = state.History[point].Score;
            }
            return scores;
        }
    }
}
