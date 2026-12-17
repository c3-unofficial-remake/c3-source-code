// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using C3Runtime;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace C3Presentation
{
    // A match file's minimap sample as the minimap shows it. The screen owns
    // the terrain; the element releases the sample's layers with itself.
    internal static class C3MatchMinimapPreview
    {
        internal const string Name = "match-minimap";

        internal static C3MinimapElement Create(C3Process process, Texture2D terrain, C3MatchMeta meta,
            C3MatchMinimap.Marker[] objects, C3MatchMinimap.Fog? fog, uint player, string gameRoot)
        {
            var sample = new Sample(terrain, meta, objects, fog, player);
            return new C3MinimapElement(sample.State,
                C3MinimapLayers.Terrain | C3MinimapLayers.Objects | C3MinimapLayers.Fog, process, gameRoot, sample)
            {
                name = Name
            };
        }

        private sealed class Sample : IDisposable
        {
            private NativeArray<C3MinimapObject> markers;
            internal C3MinimapState State { get; } = new(Array.Empty<Vector2>());

            internal Sample(Texture2D terrain, C3MatchMeta meta, C3MatchMinimap.Marker[] objects,
                C3MatchMinimap.Fog? fog, uint player)
            {
                State.Terrain = terrain;
                float size = math.max(meta.map.width, meta.map.height);
                var colors = meta.players.ToDictionary(entry => (uint)entry.slot, entry => entry.color);
                markers = new NativeArray<C3MinimapObject>(objects.Length, Allocator.Persistent);
                for (int index = 0; index < objects.Length; index++)
                {
                    C3MatchMinimap.Marker marker = objects[index];
                    int color = colors.TryGetValue(marker.Owner, out int assigned)
                        ? assigned : C3MinimapObject.UnlistedColor(marker.Owner);
                    markers[index] = new C3MinimapObject(math.saturate(marker.Position / size + .5f), color, marker.Building);
                }
                State.Objects = markers.AsReadOnly();
                if (fog?.Pixels(player) is not { } pixels) return;
                State.Fog = C3MinimapPresentation.CreateFogOverlay(fog.Columns, fog.Rows);
                using var visible = new NativeArray<byte>(pixels, Allocator.Temp);
                C3MinimapPresentation.PaintFog(State.Fog, visible);
                float2 low = fog.Origin / size + .5f;
                float2 high = (fog.Origin + new float2(fog.Columns, fog.Rows)) / size + .5f;
                State.FogBounds = Rect.MinMaxRect(low.x, low.y, high.x, high.y);
            }

            public void Dispose()
            {
                State.Objects = default;
                markers.Dispose();
                C3GeneratedObject.Destroy(State.Fog);
                State.Fog = null;
            }
        }
    }
}
