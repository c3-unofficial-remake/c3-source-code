// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;

namespace C3Gameplay
{
    // The navigation map's tags a projectile's impact tells apart, as the
    // map carries them.
    public readonly struct C3CollisionTags
    {
        public C3CollisionTags(int building, int wall, int terrain)
        {
            Building = building;
            Wall = wall;
            Terrain = terrain;
        }

        public int Building { get; }
        public int Wall { get; }
        public int Terrain { get; }
    }

    /// <summary>A sound library entry: the variants one cue plays.</summary>
    public sealed class C3LibrarySound
    {
        public C3LibrarySound(string id, float loudness, float footstepVolume, IReadOnlyList<string> variants)
        {
            Id = id;
            Loudness = loudness;
            FootstepVolume = footstepVolume;
            Variants = variants;
        }

        public string Id { get; }

        // A world request is heard within loudness * 1.25.
        public float Loudness { get; }

        // The share of full volume its footsteps start from.
        public float FootstepVolume { get; }

        // The data's order, including the duplicates that weight the pick.
        public IReadOnlyList<string> Variants { get; }
    }

    public sealed class C3SoundLibrary
    {
        private readonly Dictionary<string, C3LibrarySound> cues;

        private C3SoundLibrary(Dictionary<string, C3LibrarySound> cues) => this.cues = cues;

        public static C3SoundLibrary Create(IEnumerable<C3LibrarySound> entries)
        {
            Dictionary<string, C3LibrarySound> cues = new(StringComparer.Ordinal);
            foreach (C3LibrarySound sound in entries)
            {
                if (string.IsNullOrEmpty(sound.Id) || sound.Variants.Count == 0 ||
                    !(sound.Loudness > 0f) || !float.IsFinite(sound.Loudness) ||
                    !(sound.FootstepVolume >= 0f) || !float.IsFinite(sound.FootstepVolume) ||
                    !cues.TryAdd(sound.Id, sound))
                {
                    throw new InvalidDataException(
                        $"Sound cue '{sound.Id}' is empty, has no loudness or is duplicated.");
                }
            }

            return new C3SoundLibrary(cues);
        }

        public IEnumerable<C3LibrarySound> Sounds => cues.Values;

        public bool TryGet(string id, out C3LibrarySound sound) =>
            cues.TryGetValue(id, out sound);

        public C3LibrarySound Get(string id) =>
            cues.TryGetValue(id, out C3LibrarySound sound)
                ? sound
                : throw new InvalidDataException($"Sound cue '{id}' has no library entry.");
    }
}
