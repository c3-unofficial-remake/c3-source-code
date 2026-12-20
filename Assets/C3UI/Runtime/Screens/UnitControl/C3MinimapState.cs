// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using UnityEngine;
using Unity.Collections;
using Unity.Mathematics;

namespace C3UI.Screens.UnitControl
{
    public readonly struct C3MinimapPlayer
    {
        public C3MinimapPlayer(string name, int colorIndex, bool disconnected = false, int? score = null,
            bool defeated = false, int team = 0, uint slot = 0, bool host = false, string? bot = null)
        {
            Name = name;
            Bot = bot;
            ColorIndex = colorIndex;
            Disconnected = disconnected;
            Score = score;
            Defeated = defeated;
            Team = team;
            Slot = slot;
            Host = host;
        }
        public string Name { get; }
        // The bot that plays the country (C3UiText.BotLabel), or none.
        public string? Bot { get; }
        public int ColorIndex { get; }
        public int? Score { get; }
        public bool Defeated { get; }
        public int Team { get; }
        public uint Slot { get; }
        public bool Host { get; }

        // A human seat that no connection plays right now.
        public bool Disconnected { get; }

    }

    // A marker at a minimap position; a unit or building in its owner's
    // player colour.
    public readonly struct C3MinimapObject
    {
        public readonly Vector2 Position;
        public readonly int Color;
        public readonly bool Building, Selected;

        public C3MinimapObject(Vector2 position, int color = 0, bool building = false, bool selected = false) =>
            (Position, Color, Building, Selected) = (position, color, building, selected);

        // An owner no participant lists draws in its slot's colour;
        // mercenaries draw in their own neutral colour past the 16 playing slots.
        public static int UnlistedColor(uint owner) => owner == C3World.C3MercenaryPlayer.Slot.Value
            ? C3World.C3MercenaryPlayer.Color
            : (int)math.clamp(owner, 1u, 16u) - 1;
    }

    // A ping's marker: its minimap point, its sender's colour and how far
    // through its life it is, 0 when raised and 1 when gone; a drawing's
    // line, in minimap points, or none.
    public readonly struct C3MinimapPing
    {
        public readonly Vector2 Position;
        public readonly Color Color;
        public readonly float Age;
        public readonly IReadOnlyList<Vector2> Stroke;

        public C3MinimapPing(Vector2 position, Color color, float age, IReadOnlyList<Vector2>? stroke = null) =>
            (Position, Color, Age, Stroke) = (position, color, age, stroke ?? System.Array.Empty<Vector2>());
    }

    // Drawn bottom to top in this order; each repaints on its own, so a cheap
    // layer never waits for an expensive one. A screen picks the ones it shows.
    [System.Flags]
    public enum C3MinimapLayers
    {
        All = -1,
        Terrain = 1 << 0,
        // Under the units, as the original creates them first.
        PeaceBorders = 1 << 1,
        Objects = 1 << 2,
        Fog = 1 << 3,
        // Geology crosses stay above fog; alarms and the camera stay on top.
        Deposits = 1 << 4,
        Alarms = 1 << 5,
        CameraFrame = 1 << 6,
        Starts = 1 << 7,
        // Over everything: a ping is to be seen.
        Pings = 1 << 8
    }

    // What a minimap shows, in minimap coordinates: 0..1 from the left and
    // bottom edge. A source (a live match, a generated map, a match file, a
    // replay sample) fills it; C3MinimapElement draws it.
    public sealed class C3MinimapState
    {
        internal C3MinimapState(
            IReadOnlyList<Vector2> cameraFrame)
        {
            CameraFrame = cameraFrame;
        }

        // The original shadows the player list on winter maps only.
        public bool Winter { get; internal set; }

        // Rendered in place on the GPU: a rebuild needs no repaint.
        public Texture? Terrain { get; internal set; }

        // Fog of war over the terrain: alpha 1 where the player cannot see,
        // covering FogBounds in minimap coordinates. Null without fog.
        public Texture2D? Fog { get; internal set; }
        public Rect FogBounds { get; internal set; }
        public IReadOnlyList<C3MinimapPlayer> Players { get; private set; } = System.Array.Empty<C3MinimapPlayer>();

        // The colour index of the country this client plays, which edges the
        // HUD minimap; none for a spectator. Changes with the players.
        public int? OwnColor { get; internal set; }
        // The match's own player colours; the menu's when unset.
        public IReadOnlyList<Color>? Palette { get; internal set; }
        // The locale key naming each of the palette's colours (C3InterfaceData).
        public IReadOnlyList<string>? PaletteNames { get; internal set; }
        public NativeArray<C3MinimapObject>.ReadOnly PeaceBorders { get; internal set; }
        public NativeArray<C3MinimapObject>.ReadOnly Objects { get; internal set; }

        // Geology reveals mine deposits even outside the player's sight; a
        // spectator's full view shows the free ones.
        public NativeArray<C3MinimapObject>.ReadOnly Deposits { get; internal set; }

        // Alarm lenses, drawn over the fog with the camera frame.
        public NativeArray<C3MinimapObject>.ReadOnly Alarms { get; internal set; }

        // A map preview's numbered start spots, in their country's colour or
        // none (-1), each its element's name and its offset in pixels along
        // the row where several players share a point.
        public IReadOnlyList<(Vector2 Position, string Text, int Color, string Name, float Offset)> Starts { get; internal set; } =
            System.Array.Empty<(Vector2, string, int, string, float)>();

        // The pings shown now (C3MatchNotices), drawn as fading rings.
        public IReadOnlyList<C3MinimapPing> Pings { get; private set; } = System.Array.Empty<C3MinimapPing>();

        private bool pingsShown;

        // The source may refill one list every frame: each call repaints,
        // up to the one that empties it.
        public void ShowPings(IReadOnlyList<C3MinimapPing> pings)
        {
            if (pings.Count == 0 && !pingsShown) return;
            pingsShown = pings.Count > 0;
            Pings = pings;
            NotifyChanged(C3MinimapLayers.Pings);
        }

        // World X/Z points of alarms raised since the presentation last
        // took them.
        internal List<Vector2> RaisedAlarms { get; } = new();

        // A world X/Z point marked with a steady alarm lens while set: the
        // centre of the formation under the pointer in the formation panel.
        public Vector2? Preview { get; set; }
        public IReadOnlyList<Vector2> CameraFrame { get; }
        public bool HasCameraFrame { get; internal set; }
        public event System.Action<C3MinimapLayers>? Changed;

        // The player list changed, for example a player joined or left.
        public event System.Action? PlayersChanged;
        public int PeaceSeconds { get; private set; }
        // Until the time limit; zero without one.
        public int TimeLeftSeconds { get; private set; }
        public event System.Action? CountdownsChanged;

        internal void SetCountdowns(int peaceSeconds, int timeLeftSeconds)
        {
            if (PeaceSeconds == peaceSeconds && TimeLeftSeconds == timeLeftSeconds) return;
            PeaceSeconds = peaceSeconds;
            TimeLeftSeconds = timeLeftSeconds;
            CountdownsChanged?.Invoke();
        }

        internal void NotifyChanged(C3MinimapLayers layers) => Changed?.Invoke(layers);

        public void RaiseAlarm(Vector2 worldPosition) => RaisedAlarms.Add(worldPosition);

        internal void SetPlayers(IReadOnlyList<C3MinimapPlayer> players)
        {
            Players = players;
            PlayersChanged?.Invoke();
        }

    }
}
