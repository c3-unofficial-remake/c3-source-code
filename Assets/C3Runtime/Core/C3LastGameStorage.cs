// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;

namespace C3Runtime
{
    // Where the last game's settings persist, by part (C3LastGame.Parts).
    // The game keeps the player's in the user database; a server, a test and
    // the editor keep theirs in memory.
    internal interface IC3LastGameStorage
    {
        C3LastGamePart? Read(string part);
        void Write(string part, C3LastGamePart value);
    }

    // A part of the last game: its payload, and the saved preset it was
    // started from unchanged, or null.
    public readonly struct C3LastGamePart
    {
        public C3LastGamePart(string payload, string? preset = null)
        {
            Payload = payload;
            Preset = preset;
        }

        public string Payload { get; }
        public string? Preset { get; }
    }

    // The last game for the session alone. The editor's starts from the
    // player's file, which it reads once and never writes.
    internal sealed class C3MemoryLastGameStorage : IC3LastGameStorage
    {
        private readonly Dictionary<string, C3LastGamePart> parts = new();

        // The other storage's parts, as they are now.
        internal static C3MemoryLastGameStorage SeededFrom(IC3LastGameStorage storage)
        {
            var memory = new C3MemoryLastGameStorage();
            foreach (string part in C3LastGame.Parts)
                if (storage.Read(part) is { } value) memory.Write(part, value);
            return memory;
        }

        public C3LastGamePart? Read(string part) => parts.TryGetValue(part, out C3LastGamePart value) ? value : null;
        public void Write(string part, C3LastGamePart value) => parts[part] = value;
    }

    // The last game's settings as Custom Game and the room keep them: the
    // map, the rules and Custom Game's seats, each a payload its screen
    // encodes. Whoever starts a match that is no save writes them.
    public sealed class C3LastGame
    {
        public const string Map = "map";
        public const string Match = "match";
        public const string Seats = "seats";
        internal static readonly IReadOnlyList<string> Parts = new[] { Map, Match, Seats };

        private IC3LastGameStorage storage;

        internal C3LastGame(IC3LastGameStorage storage) => this.storage = storage;

        // The part's payload, or null when none is kept.
        public string? Read(string part) => storage.Read(part)?.Payload;

        // The saved preset the part was started from unchanged, or null.
        public string? Preset(string part) => storage.Read(part)?.Preset;

        public void Write(string part, string payload, string? preset = null) =>
            storage.Write(part, new C3LastGamePart(payload, preset));

        // A test's own empty last game until disposed: the editor's process
        // holds the player's.
        internal System.IDisposable OverrideInMemory() => new Override(this, new C3MemoryLastGameStorage());

        private sealed class Override : System.IDisposable
        {
            private readonly C3LastGame lastGame;
            private readonly IC3LastGameStorage previous;

            public Override(C3LastGame lastGame, IC3LastGameStorage replacement)
            {
                this.lastGame = lastGame;
                previous = lastGame.storage;
                lastGame.storage = replacement;
            }

            public void Dispose() => lastGame.storage = previous;
        }
    }
}
