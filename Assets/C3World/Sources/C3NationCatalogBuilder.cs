// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3Lua;

namespace C3World
{
    // Rosters and editor palettes arrive final and in order, so this only
    // binds them to the built definitions.
    internal static class C3NationCatalogBuilder
    {
        public static C3NationCatalog Build(C3GameplayData source, C3GameplayDefinition[] definitions)
        {
            var result = new List<C3NationUnits>();
            var editorSides = new SortedDictionary<int, string>();
            foreach (C3NationDefinition nation in source.Nations)
            {
                if (nation.EditorSide is { } side && (side < 0 || !editorSides.TryAdd(side, nation.Id)))
                    throw new InvalidDataException($"Nation '{nation.Id}' takes editor side {side}, which is taken or negative.");
                var units = new C3NationUnit[nation.Members.Length];
                for (int index = 0; index < units.Length; index++)
                {
                    C3NationMember member = nation.Members[index];
                    C3GameplayDefinition definition = definitions[member.Object.Index];
                    // The roster knows a definition by its alias.
                    if (!string.Equals(member.Id, definition.ObjectSid.ToString(), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(
                            $"Nation '{nation.Id}' has '{definition.Key}' as '{member.Id}', which is not its alias.");
                    units[index] = new C3NationUnit(new C3NationUnitId(nation.Id, member.Id), definition,
                        member.Enabled, member.AiRole, index, Sounds(source, source.Objects[member.Object.Index], member));
                }

                var palette = new C3EditorPaletteEntry[nation.Palette.Length];
                for (int index = 0; index < palette.Length; index++)
                {
                    C3PaletteEntry placement = nation.Palette[index];
                    palette[index] = new C3EditorPaletteEntry(units[placement.Member.Index], placement.Category);
                }

                result.Add(new C3NationUnits(nation.Id, units, palette));
            }

            if (editorSides.Count == 0 || editorSides.Keys.Last() != editorSides.Count - 1)
                throw new InvalidDataException("The nations' editor sides must run from 0 without a gap.");
            return new C3NationCatalog(result, editorSides.Values.ToArray());
        }

        private static C3UnitSounds Sounds(C3GameplayData data, C3ObjectDefinition source, C3NationMember member)
        {
            string Id(C3Ref<C3SoundCueDefinition> cue) => cue.HasValue ? data.SoundCues[cue.Index].Id : string.Empty;
            C3ObjectSounds sounds = source.Sounds;
            var blows = new Dictionary<int, string>();
            foreach (C3WeaponMount mount in source.Combat.Mounts)
                if (mount.Blow.HasValue)
                    blows[mount.Slot] = Id(mount.Blow);
            return new C3UnitSounds(Id(sounds.Walk), Id(sounds.WalkLoaded), Id(sounds.Select), Id(sounds.Death),
                Id(sounds.Built), Id(sounds.Researched), Id(sounds.Construct), Id(sounds.GatherStone),
                Id(sounds.GatherWood), blows, member.Voices.Select(Id).ToArray(), member.SquadVoices.Select(Id).ToArray());
        }
    }
}
