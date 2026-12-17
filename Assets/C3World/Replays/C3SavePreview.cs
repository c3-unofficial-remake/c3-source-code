// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using Unity.Mathematics;

namespace C3World
{
    // What a room's map preview of a save shows one seat: the save's latest
    // minimap sample as the seat's country sees it, the objects in its sight
    // (Full only) and the sight itself, or everything for a spectator. The
    // game keeps no explored memory, so the sight is all the terrain a seat
    // sees; the rest stays black. The host builds one per seat and mode; a
    // joiner receives only its own.
    internal sealed class C3SavePreview
    {
        // Within one lobby packet: the preview stays a preview on a crowded map.
        internal const int MaximumMarkers = 5000;
        internal const int MaximumSources = 2500;
        // Objects closer than a 256th of the map draw as one marker.
        private const int MarkerGrid = 256;

        internal C3SavePreview(uint slot, IReadOnlyList<C3MatchMinimap.Marker> markers, C3MatchMinimap.Fog? fog)
        {
            Slot = slot;
            Markers = markers;
            Fog = fog;
        }

        // The seat's country; 0 for a spectator, who sees everything.
        internal uint Slot { get; }
        internal IReadOnlyList<C3MatchMinimap.Marker> Markers { get; }

        // The seat's sight, as sources of its one team; null shows no fog.
        internal C3MatchMinimap.Fog? Fog { get; }

        // The save's latest minimap sample and its map's size, off the main
        // thread; null when the save has none.
        internal static (C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size)? ReadLatest(string path)
        {
            using C3MatchContainerReader file = C3MatchContainerReader.Open(path);
            if (file.LatestMinimap is not ulong tick) return null;
            string overlay = C3MatchMinimap.Entry(tick, "overlay");
            string mask = C3MatchMinimap.Entry(tick, "fog");
            if (!file.Contains(overlay) || !file.Contains(mask)) throw new InvalidDataException("Incomplete minimap sample.");
            file.ValidateDecodeBudget(new[] { overlay, mask });
            return (C3MatchMinimap.ReadOverlay(file.Read(overlay)), C3MatchMinimap.ReadFog(file.Read(mask)),
                math.max(file.Meta.map.width, file.Meta.map.height));
        }

        internal static C3SavePreview For((C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size) sample,
            uint slot, bool objects)
        {
            C3MatchMinimap.Fog source = sample.Fog;
            bool fogged = slot != 0 && source.Pixels(slot) != null;
            var seen = new HashSet<(int, int, uint, bool)>();
            var markers = new List<C3MatchMinimap.Marker>();
            float cell = math.max(1, sample.Size / MarkerGrid);
            foreach (C3MatchMinimap.Marker marker in objects ? sample.Markers : Array.Empty<C3MatchMinimap.Marker>())
            {
                if (markers.Count == MaximumMarkers) break;
                if (fogged && marker.Owner != slot && !source.Sees(slot, marker.Position)) continue;
                int2 at = (int2)math.floor(marker.Position / cell);
                if (seen.Add((at.x, at.y, marker.Owner, marker.Building))) markers.Add(marker);
            }

            if (!fogged) return new C3SavePreview(slot, markers, null);
            byte team = source.Teams[slot];
            var sources = new List<C3MatchMinimap.Source>();
            foreach (C3MatchMinimap.Source sight in source.Sources)
            {
                if (sight.Team != team) continue;
                if (sources.Count == MaximumSources) break;
                sources.Add(new C3MatchMinimap.Source(sight.Cell, sight.Radius, 0));
            }

            return new C3SavePreview(slot, markers, View(slot, source.Columns, source.Rows, source.Origin, sources.ToArray()));
        }

        // One seat's sight: its team is the only one.
        internal static C3MatchMinimap.Fog View(uint slot, int columns, int rows, float2 origin,
            C3MatchMinimap.Source[] sources)
        {
            var fog = new C3MatchMinimap.Fog { Columns = columns, Rows = rows, Origin = origin, TeamCount = 1, Sources = sources };
            fog.Teams.Add(slot, 0);
            return fog;
        }
    }
}
