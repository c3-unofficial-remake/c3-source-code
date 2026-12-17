// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Gameplay
{
    public sealed class C3NationUnit
    {
        internal C3NationUnit(C3NationUnitId id, C3GameplayDefinition definition, bool enabled, int aiRole, int priority,
            C3UnitSounds? sounds = null)
        {
            Id = id;
            Definition = definition ?? throw new ArgumentNullException(nameof(definition));
            Enabled = enabled;
            AiRole = aiRole;
            Priority = priority;
            Sounds = sounds ?? C3UnitSounds.None;
        }

        public C3NationUnitId Id { get; }
        public C3GameplayDefinition Definition { get; }
        public bool Enabled { get; }
        public int AiRole { get; }
        public int Priority { get; }
        public C3UnitSounds Sounds { get; }
    }

    // The sound library cues a unit plays, by id; empty for none. Blows are
    // by weapon slot.
    public sealed class C3UnitSounds
    {
        public static readonly C3UnitSounds None = new(string.Empty, string.Empty, string.Empty, string.Empty,
            string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
            new Dictionary<int, string>(), Array.Empty<string>(), Array.Empty<string>());

        public C3UnitSounds(string walk, string walkLoaded, string select, string death, string built,
            string researched, string construct, string gatherStone, string gatherWood,
            IReadOnlyDictionary<int, string> blows, IReadOnlyList<string> voices, IReadOnlyList<string> squadVoices)
        {
            Walk = walk;
            WalkLoaded = walkLoaded;
            Select = select;
            Death = death;
            Built = built;
            Researched = researched;
            Construct = construct;
            GatherStone = gatherStone;
            GatherWood = gatherWood;
            Blows = blows;
            Voices = voices;
            SquadVoices = squadVoices;
        }

        public string Walk { get; }
        public string WalkLoaded { get; }
        public string Select { get; }
        public string Death { get; }
        public string Built { get; }
        public string Researched { get; }
        public string Construct { get; }
        public string GatherStone { get; }
        public string GatherWood { get; }
        public IReadOnlyDictionary<int, string> Blows { get; }
        public IReadOnlyList<string> Voices { get; }
        public IReadOnlyList<string> SquadVoices { get; }
    }
}
