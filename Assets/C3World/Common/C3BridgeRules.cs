// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3World
{
    // How a bridge's walkway rises for a land unit on it (C3Bridge.Stand):
    // the deck's height, a ramp's height at its knee and foot, and the
    // knee's and foot's distances from the deck. The navigation map carries
    // it, so code reading the map reads it there.
    public struct C3BridgeWalkway
    {
        public float Deck;
        public float KneeHeight;
        public float FootHeight;
        public float Knee;
        public float Foot;
    }

    public enum C3BridgePieceRole : byte
    {
        None,
        Start,
        Span,
        End
    }

    // The gameplay data's bridge: the pieces the
    // original lays and maps hold, by role, and where it lays them.
    public sealed class C3BridgeRules
    {
        private readonly Dictionary<string, C3BridgePieceRole> roles = new(StringComparer.Ordinal);

        public C3BridgeRules(string name, string start, IReadOnlyList<string> spans, string end,
            IEnumerable<(string Name, string Of)> turned, float mapScale, float span, float endOffset, float height,
            float radius, float pad, C3BridgeWalkway walkway)
        {
            Name = name;
            Start = start;
            End = end;
            Spans = spans;
            MapScale = mapScale;
            Span = span;
            EndOffset = endOffset;
            Height = height;
            Radius = radius;
            Pad = pad;
            Walkway = walkway;
            var pieces = new List<string> { start };
            pieces.AddRange(spans);
            pieces.Add(end);
            Pieces = pieces.AsReadOnly();
            roles.Add(start, C3BridgePieceRole.Start);
            roles.Add(end, C3BridgePieceRole.End);
            foreach (string laid in spans) roles.Add(laid, C3BridgePieceRole.Span);
            foreach ((string piece, string of) in turned)
            {
                if (!roles.TryGetValue(of, out C3BridgePieceRole role))
                    throw new ArgumentException($"The bridge's turned piece '{piece}' turns '{of}', which is no piece.");
                roles.Add(piece, role);
            }
        }

        // The name its text is under.
        public string Name { get; }
        public string Start { get; }
        public string End { get; }
        // The spans it lays, one at random each.
        public IReadOnlyList<string> Spans { get; }
        // The pieces it lays, start to end.
        public IReadOnlyList<string> Pieces { get; }
        // The size a map's pieces lie at, as a factor of their own; the
        // editor's draw at their own size (an edited object keeps no scale).
        public float MapScale { get; }
        // The spans' spacing and the start and end pieces' offset from the
        // spans' ends, at the pieces' own size.
        public float Span { get; }
        public float EndOffset { get; }
        // The pieces' height over the original's height 0.
        public float Height { get; }
        // The walkway's half width, and a ramp's pad behind its piece.
        public float Radius { get; }
        public float Pad { get; }
        public C3BridgeWalkway Walkway { get; }

        public C3BridgePieceRole Role(string sid) =>
            roles.TryGetValue(sid, out C3BridgePieceRole role) ? role : C3BridgePieceRole.None;

        public bool IsPiece(string sid) => roles.ContainsKey(sid);

        public string ContentKey(string sid) => (IsPiece(sid) ? "c3.object:buildings/" : "c3.object:env/") + sid;
    }
}
