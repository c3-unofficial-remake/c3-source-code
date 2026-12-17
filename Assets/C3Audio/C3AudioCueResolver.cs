// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3World;

namespace C3Audio
{
    internal enum C3AmbientEmitterKind : byte
    {
        None,
        Town,
        Windmill
    }

    internal readonly struct C3AudioCue
    {
        public C3AudioCue(string family, IReadOnlyList<string> variants, float radius = 0f,
            float footstepVolume = 1f)
        {
            Family = family;
            Variants = variants;
            Radius = radius;
            FootstepVolume = footstepVolume;
        }

        // What requests of one kind share: a library cue's id. A key and a
        // label, never a rule.
        public string Family { get; }

        // The share of full volume its footsteps start from.
        public float FootstepVolume { get; }
        public IReadOnlyList<string> Variants { get; }

        // How far a world request is heard. Only world requests use it;
        // sounds played on the listener ignore it.
        public float Radius { get; }
        public bool IsValid => Variants is { Count: > 0 };
    }

    // Cues and the ones each unit plays come from the gameplay data; the
    // engine knows only the kinds it plays. Definition-keyed choices resolve
    // once and are cached by match catalog index (C3NationUnitIndex).
    internal sealed class C3AudioCueResolver
    {
        private readonly C3NationUnitCatalog gameplay;
        private readonly Dictionary<string, C3AudioCue> librarySounds = new();
        private readonly C3NationUnit?[] definitions;
        private readonly bool[] definitionResolved;
        private readonly C3AudioCue[] walking;
        private readonly C3AmbientEmitterKind[] ambience;
        private readonly Dictionary<uint, C3AudioCue> selectionCues = new();

        // definitions: the world's, in match catalog order.
        public C3AudioCueResolver(WorldBootstrap bootstrap, C3NationUnitCatalog definitions)
        {
            gameplay = definitions;
            C3SoundLibrary sounds = bootstrap.Catalogs.Sounds;
            foreach (C3LibrarySound sound in sounds.Sounds)
            {
                librarySounds.Add(sound.Id, Cue(sound));
            }

            int slots = gameplay.Count + 1;
            this.definitions = new C3NationUnit?[slots];
            definitionResolved = new bool[slots];
            walking = new C3AudioCue[slots * 2];
            ambience = new C3AmbientEmitterKind[slots];
            for (uint id = 1; id < slots; id++)
            {
                C3NationUnit? definition = Definition(id);
                walking[id * 2] = ResolveWalking(definition, carryingStone: false);
                walking[id * 2 + 1] = ResolveWalking(definition, carryingStone: true);
                ambience[id] = ResolveAmbience(definition);
            }
        }

        public C3AudioCue Resolve(
            C3ReplicatedEvent value,
            uint sourceDefinitionId,
            uint targetDefinitionId)
        {
            C3NationUnit? target = Definition(targetDefinitionId);
            // Shot and impact sounds belong to projectile nodes; the combat
            // presentation resolves those nodes and reports the original's index.
            return value.Kind switch
            {
                C3ReplicatedEventKind.Death => Death(target),
                C3ReplicatedEventKind.ConstructionCompleted =>
                    ConstructionCompletion(sourceDefinitionId),
                C3ReplicatedEventKind.ResearchCompleted =>
                    ResearchCompletion(sourceDefinitionId),
                _ => default
            };
        }

        public C3AudioCue MeleeRelease(uint sourceDefinitionId, byte weaponSlot) =>
            Definition(sourceDefinitionId) is { } definition &&
            definition.Sounds.Blows.TryGetValue(weaponSlot, out string blow)
                ? Sound(blow)
                : default;

        // The cues a move order plays for a unit, alone or in a squad.
        public IReadOnlyList<string> OrderVoices(uint definitionId, bool inSquad) =>
            Definition(definitionId) is { } definition
                ? inSquad ? definition.Sounds.SquadVoices : definition.Sounds.Voices
                : Array.Empty<string>();

        public C3AudioCue Sound(string id) =>
            librarySounds.TryGetValue(id, out C3AudioCue cue) ? cue : default;

        public C3AmbientEmitterKind Ambience(uint definitionId) =>
            definitionId < ambience.Length ? ambience[definitionId] : C3AmbientEmitterKind.None;

        public C3AudioCue Walking(uint definitionId, bool carryingStone) =>
            definitionId * 2 + 1 < walking.Length
                ? walking[definitionId * 2 + (carryingStone ? 1u : 0u)]
                : default;

        // A worker's ACL callback. The original ships no workfood sound.
        public C3AudioCue Work(uint definitionId, C3UnitActivityKind activity)
        {
            C3UnitSounds? sounds = Definition(definitionId)?.Sounds;
            return sounds == null
                ? default
                : Sound(activity switch
                {
                    C3UnitActivityKind.Building => sounds.Construct,
                    C3UnitActivityKind.GatheringStone => sounds.GatherStone,
                    C3UnitActivityKind.GatheringWood => sounds.GatherWood,
                    _ => string.Empty
                });
        }

        public C3AudioCue Selection(uint definitionId)
        {
            if (selectionCues.TryGetValue(
                    definitionId,
                    out C3AudioCue cached))
            {
                return cached;
            }

            C3AudioCue cue = ResolveSelection(definitionId);
            selectionCues.Add(definitionId, cue);
            return cue;
        }

        public C3AudioCue ResearchCompletion(uint hostDefinitionId) =>
            Sound(Definition(hostDefinitionId)?.Sounds.Researched ?? string.Empty);

        public C3AudioCue ConstructionCompletion(uint definitionId) =>
            Sound(Definition(definitionId)?.Sounds.Built ?? string.Empty);

        // Built storehouses with usage mill or center.
        private static C3AmbientEmitterKind ResolveAmbience(C3NationUnit? definition) =>
            definition?.Definition.Usage switch
            {
                C3ObjectUsage.Center => C3AmbientEmitterKind.Town,
                C3ObjectUsage.Mill => C3AmbientEmitterKind.Windmill,
                _ => C3AmbientEmitterKind.None
            };

        private C3AudioCue ResolveWalking(C3NationUnit? definition, bool carryingStone) =>
            definition == null
                ? default
                : Sound(carryingStone && definition.Sounds.WalkLoaded.Length > 0
                    ? definition.Sounds.WalkLoaded
                    : definition.Sounds.Walk);

        private C3AudioCue ResolveSelection(uint definitionId) =>
            Sound(Definition(definitionId)?.Sounds.Select ?? string.Empty);

        private C3NationUnit? Definition(uint id)
        {
            if (id == 0 || id >= definitions.Length)
            {
                return null;
            }

            if (definitionResolved[id])
            {
                return definitions[id];
            }

            C3NationUnit definition = gameplay.DefinitionAt(new C3NationUnitIndex { Value = id });
            definitions[id] = definition;
            definitionResolved[id] = true;
            return definition;
        }

        private C3AudioCue Death(C3NationUnit? target) =>
            // Construction cancellation reuses the life/death path without a
            // target definition. It is not a unit death.
            Sound(target?.Sounds.Death ?? string.Empty);

        // The original plays a world sound with VolumeRadius = loudness * 1.25.
        public static C3AudioCue Cue(C3LibrarySound sound) =>
            new(sound.Id, sound.Variants, sound.Loudness * 1.25f, sound.FootstepVolume);
    }
}
