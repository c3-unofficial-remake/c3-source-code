// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3World
{
    // What the server's own state knows toward a player's achievements and
    // its client's statistics do not carry, sent to that player's clients
    // once as it happens: a building of an enemy burnt down, a squad filled
    // back up, a mission's tag for an achievement. The client counts it
    // (C3AchievementTracker); a client that is not connected misses it.
    public enum C3AchievementFactKind : byte
    {
        None,
        // A building of an enemy the player set burning burnt down.
        BuildingBurnt,
        // A squad that had lost over half its men was filled back up.
        SquadRefilled,
        // A mission's tag, as its map names it: "<number>" or
        // "<number>|<mark>".
        MissionTag,
        // The player formed a squad; the client learns it from the server's
        // answer to its own command and is never sent this.
        SquadFormed
    }

    public readonly struct C3AchievementFact
    {
        public C3AchievementFact(C3AchievementFactKind kind, string tag = "")
        {
            Kind = kind;
            Tag = tag ?? string.Empty;
        }

        public C3AchievementFactKind Kind { get; }
        public string Tag { get; }
    }

    internal static class C3AchievementFactCodec
    {
        private const int MaxTagBytes = 64;

        public static byte[] Packet(in C3AchievementFact fact) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.AchievementFact, fact, Marshal, 16);

        public static void Marshal(in C3AchievementFact fact, ref C3WireWriter writer)
        {
            writer.WriteByte((byte)fact.Kind);
            writer.WriteClippedString(fact.Tag, MaxTagBytes);
        }

        public static C3AchievementFact Unmarshal(ref C3WireReader reader)
        {
            var kind = (C3AchievementFactKind)reader.ReadByte();
            string tag = reader.ReadString(MaxTagBytes);
            reader.EnsureComplete();
            if (kind is not (C3AchievementFactKind.BuildingBurnt or C3AchievementFactKind.SquadRefilled or C3AchievementFactKind.MissionTag))
                throw new C3WireFormatException("The achievement fact is unknown.");
            return new C3AchievementFact(kind, tag);
        }
    }
}
