// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;

namespace C3World
{
    // One public -c3-slot item. Generated worlds require a nation; imported
    // maps already hold their countries' nation, team and colour.
    internal sealed class C3MatchSlot
    {
        internal C3MatchSlot(uint slot, C3Nation? nation = null, int team = 0, int color = 0, C3BotType? bot = null,
            int spawnPoint = -1, string? nameKey = null, bool randomNation = false)
        {
            if (randomNation && nation == null) throw new FormatException("Only a slot with a nation drew it.");
            _ = new C3RosterCountry(new PlayerSlotId(slot), bot, nameKey);
            if (team is < 0 or > 8 || color is < 0 or > 15) throw new FormatException("Invalid slot team or color.");
            Slot = slot;
            Nation = nation;
            Team = team;
            Color = color;
            Bot = bot;
            NameKey = nameKey;
            if (spawnPoint is < -1 or > 15) throw new FormatException("Invalid spawn point.");
            SpawnPoint = spawnPoint;
            RandomNation = randomNation;
        }

        internal uint Slot { get; }
        internal C3Nation? Nation { get; }
        internal int Team { get; }
        internal int Color { get; }
        internal C3BotType? Bot { get; }
        internal string? NameKey { get; }
        internal int SpawnPoint { get; }
        // C3MatchCountry.RandomNation.
        internal bool RandomNation { get; }

        internal string ToText()
        {
            var fields = new Dictionary<string, string> { ["slot"] = Slot.ToString(CultureInfo.InvariantCulture) };
            if (Nation is { } nation)
            {
                fields.Add("nation", nation.Id);
                fields.Add("team", Team.ToString(CultureInfo.InvariantCulture));
                fields.Add("color", Color.ToString(CultureInfo.InvariantCulture));
                if (RandomNation) fields.Add("random", "1");
            }
            if (Bot != null)
            {
                fields.Add("bot", Bot.Id);
                fields.Add("bot-name", Bot.Name);
                if (Bot.Key != null) fields.Add("bot-key", Bot.Key);
                if (NameKey != null) fields.Add("name-key", NameKey);
            }
            if (SpawnPoint >= 0) fields.Add("spawn-point", SpawnPoint.ToString(CultureInfo.InvariantCulture));
            return C3MatchArgument.Write(fields);
        }

        // humans: the player items, whose names no bot may take.
        internal static IReadOnlyList<C3MatchSlot> ReadAll(IReadOnlyList<Dictionary<string, string>> items,
            IReadOnlyList<Dictionary<string, string>> humans)
        {
            var slots = new List<C3MatchSlot>();
            var ids = new HashSet<uint>();
            foreach (Dictionary<string, string> item in items)
            {
                Dictionary<string, string> fields = C3MatchArgument.CheckKeys(item,
                    "slot", "nation", "team", "color", "bot", "bot-name", "bot-key", "name-key", "spawn-point", "random");
                uint slot = uint.Parse(C3MatchArgument.Required(fields, "slot"), NumberStyles.None, CultureInfo.InvariantCulture);
                if (!ids.Add(slot)) throw new FormatException("A slot is listed more than once.");
                C3BotType? bot = null;
                if (fields.TryGetValue("bot", out string id))
                    bot = new C3BotType(id, C3MatchArgument.Required(fields, "bot-name"), fields.GetValueOrDefault("bot-key"));
                else if (fields.ContainsKey("bot-name") || fields.ContainsKey("bot-key") || fields.ContainsKey("name-key"))
                    throw new FormatException("Bot details need a bot id.");
                slots.Add(new C3MatchSlot(slot,
                    fields.TryGetValue("nation", out string nation) ? new C3Nation(nation) : null,
                    int.Parse(fields.GetValueOrDefault("team", "0"), NumberStyles.None, CultureInfo.InvariantCulture),
                    int.Parse(fields.GetValueOrDefault("color", "0"), NumberStyles.None, CultureInfo.InvariantCulture), bot,
                    int.Parse(fields.GetValueOrDefault("spawn-point", "-1"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
                    fields.GetValueOrDefault("name-key"),
                    fields.TryGetValue("random", out string random) && (random == "1" ? true
                        : throw new FormatException("A slot's random flag is 1 or absent."))));
            }
            return Named(slots, humans);
        }

        // A dedicated server's c3.json may leave a generated match's bots
        // unnamed. They draw from a seed of the slot items, so the setup and
        // the roster, each read on its own, name them alike. A map file's
        // slots name no nation: its bots stay unnamed, as in local play.
        private static IReadOnlyList<C3MatchSlot> Named(List<C3MatchSlot> slots,
            IReadOnlyList<Dictionary<string, string>> humans)
        {
            if (!slots.Exists(slot => slot.Bot != null && slot.NameKey == null) ||
                slots.Exists(slot => slot.Bot != null && slot.Nation == null)) return slots;
            var bots = new List<(string?, string?)>();
            uint seed = 2166136261;
            foreach (C3MatchSlot slot in slots)
            {
                foreach (char character in slot.ToText()) seed = (seed ^ character) * 16777619;
                if (slot.Bot != null)
                    bots.Add((slot.NameKey, slot.Nation?.Id));
            }

            var names = new List<string>();
            foreach (Dictionary<string, string> human in humans)
                if (human.TryGetValue("name", out string name)) names.Add(name);
            string?[] keys = C3Bot.C3BotPlayerNames.Assign(bots, names, new Random(unchecked((int)seed)));
            var named = new List<C3MatchSlot>(slots.Count);
            int bot = 0;
            foreach (C3MatchSlot slot in slots)
                named.Add(slot.Bot == null ? slot : new C3MatchSlot(slot.Slot, slot.Nation, slot.Team, slot.Color,
                    slot.Bot, slot.SpawnPoint, keys[bot++], slot.RandomNation));
            return named;
        }
    }
}
