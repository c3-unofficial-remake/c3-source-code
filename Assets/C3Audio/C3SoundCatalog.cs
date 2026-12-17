// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using C3Runtime;
using C3Assets;

namespace C3Audio
{
    internal enum C3AudioBus : byte
    {
        Music,
        Ambient,
        Sfx,
        Interface,
        Voice
    }

    internal sealed class C3SoundDefinition
    {
        public C3SoundDefinition(
            string name,
            string filePath,
            C3AudioBus bus,
            int priority,
            float volume,
            int frequency,
            int randomOffset,
            bool stream)
        {
            Name = name;
            FilePath = filePath;
            Bus = bus;
            Priority = priority;
            Volume = volume;
            Frequency = frequency;
            RandomOffset = randomOffset;
            Stream = stream;
        }

        public string Name { get; }
        public string FilePath { get; }
        public C3AudioBus Bus { get; }
        public int Priority { get; }
        public float Volume { get; }
        public int Frequency { get; }
        public int RandomOffset { get; }
        public bool Stream { get; }
    }

    internal sealed class C3SoundCatalog
    {
        private readonly IReadOnlyDictionary<string, C3SoundDefinition> sounds;
        // The sound's name by what it is for (C3NamedSoundRow).
        private readonly IReadOnlyDictionary<string, string> roles;

        private C3SoundCatalog(
            IReadOnlyDictionary<string, C3SoundDefinition> definitions,
            IReadOnlyDictionary<string, string> roleSounds)
        {
            sounds = definitions;
            roles = roleSounds;
        }

        public IEnumerable<C3SoundDefinition> Definitions => sounds.Values;

        // overrideRoots: the enabled Workshop items, whose music and sounds
        // replace the game's (C3AssetOverrides).
        public static C3SoundCatalog Load(string gameRoot, IReadOnlyList<string>? overrideRoots = null)
        {
            C3AssetSet assets = C3AssetSet.ForOverrides(gameRoot, overrideRoots?.ToArray() ?? Array.Empty<string>());
            Dictionary<string, C3SoundDefinition> sounds = new(
                StringComparer.OrdinalIgnoreCase);
            foreach (C3SoundRow row in assets.Of("sounds").Sounds)
            {
                C3SoundDefinition definition = Map(assets, row.Library, row);
                if (!sounds.TryAdd(definition.Name, definition))
                {
                    throw new InvalidDataException(
                        $"Cossacks sound '{definition.Name}' is duplicated.");
                }
            }

            Dictionary<string, string> roles = new(StringComparer.Ordinal);
            foreach (C3NamedSoundRow role in assets.Of("sounds").SoundRoles ?? Array.Empty<C3NamedSoundRow>())
                roles[role.Name] = role.Sound;
            return new C3SoundCatalog(
                new ReadOnlyDictionary<string, C3SoundDefinition>(sounds),
                new ReadOnlyDictionary<string, string>(roles));
        }

        // The sound the data names for a purpose.
        public bool TryResolveRole(string role, out C3SoundDefinition definition)
        {
            if (roles.TryGetValue(role, out string? name)) return TryResolve(name, out definition);
            definition = null!;
            return false;
        }

        public C3SoundDefinition ResolveRole(string role) =>
            roles.TryGetValue(role, out string? name)
                ? Resolve(name)
                : throw new KeyNotFoundException($"No Cossacks sound is named for '{role}'.");

        public bool TryResolve(string name, out C3SoundDefinition definition)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                definition = null!;
                return false;
            }

            return sounds.TryGetValue(name, out definition!);
        }

        public C3SoundDefinition Resolve(string name)
        {
            return TryResolve(name, out C3SoundDefinition definition)
                ? definition
                : throw new KeyNotFoundException(
                    $"Cossacks sound '{name}' is not defined.");
        }

        private static C3SoundDefinition Map(
            C3AssetSet assets,
            string libraryName,
            C3SoundRow source)
        {
            string name = source.Name.Trim().ToLowerInvariant();
            if (!source.Path.IsValid ||
                source.DefPriority < 0 ||
                !float.IsFinite(source.DefVolume) ||
                source.DefVolume < 0f ||
                source.DefFrequency < -1 ||
                source.DefRandomOffset < 0)
            {
                throw new InvalidDataException(
                    $"Cossacks sound '{name}' has invalid playback metadata.");
            }

            C3AudioBus bus = source.Bus;
            bool stream = bus is C3AudioBus.Music or C3AudioBus.Ambient;
            return new C3SoundDefinition(
                name,
                assets.File(source.Path),
                bus,
                source.DefPriority,
                source.DefVolume,
                source.DefFrequency,
                source.DefRandomOffset,
                stream);
        }
    }
}
