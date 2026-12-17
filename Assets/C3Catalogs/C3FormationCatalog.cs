// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace C3Gameplay
{
    public readonly struct C3FormationSlot
    {
        public C3FormationSlot(int column, int row, bool isOfficer)
        {
            Column = column;
            Row = row;
            IsOfficer = isOfficer;
        }

        public int Column { get; }
        public int Row { get; }
        public bool IsOfficer { get; }
    }

    public readonly struct C3Formation
    {
        public C3Formation(
            int id,
            string sid,
            int symmetry,
            int damageBonus,
            int shieldBonus,
            int holdDamageBonus,
            int holdShieldBonus,
            int unitCount,
            int officerCount,
            int width,
            int height,
            C3FormationSlot[] slots)
        {
            if (id <= 0 || string.IsNullOrWhiteSpace(sid) ||
                symmetry is < 0 or > 1 || unitCount <= 0 || officerCount < 0 ||
                width <= 0 || height <= 0 || slots == null)
            {
                throw new ArgumentException("Formation definition is invalid.");
            }

            Id = id;
            Sid = sid;
            Symmetry = symmetry;
            DamageBonus = damageBonus;
            ShieldBonus = shieldBonus;
            HoldDamageBonus = holdDamageBonus;
            HoldShieldBonus = holdShieldBonus;
            UnitCount = unitCount;
            OfficerCount = officerCount;
            Width = width;
            Height = height;
            Slots = Array.AsReadOnly((C3FormationSlot[])slots.Clone());
        }

        public int Id { get; }
        public string Sid { get; }
        public int Symmetry { get; }
        public int DamageBonus { get; }
        public int ShieldBonus { get; }
        public int HoldDamageBonus { get; }
        public int HoldShieldBonus { get; }
        public int UnitCount { get; }
        public int OfficerCount { get; }
        public int Width { get; }
        public int Height { get; }
        public IReadOnlyList<C3FormationSlot> Slots { get; }
    }

    public sealed class C3FormationRecruitment
    {
        public C3FormationRecruitment(
            string nationSid,
            string officerSid,
            string drummerSid,
            string[] unitSids,
            int[][] formationMasks)
        {
            if (string.IsNullOrWhiteSpace(nationSid) ||
                string.IsNullOrWhiteSpace(officerSid) ||
                string.IsNullOrWhiteSpace(drummerSid) ||
                unitSids == null || formationMasks == null)
            {
                throw new ArgumentException("Formation recruitment is invalid.");
            }

            NationSid = nationSid;
            OfficerSid = officerSid;
            DrummerSid = drummerSid;
            UnitSids = Array.AsReadOnly((string[])unitSids.Clone());
            // The original adds only actual officers/drummers. Profiles such as
            // ukr/serdiuk use their troop SID as creator and leave leader cells empty.
            HasSeparateLeaders = Array.IndexOf(unitSids, officerSid) < 0;
            var groups = new IReadOnlyList<int>[formationMasks.Length];
            var ids = new List<int>();
            for (int i = 0; i < groups.Length; i++)
            {
                groups[i] = Array.AsReadOnly((int[])formationMasks[i].Clone());
                ids.AddRange(formationMasks[i]);
            }
            FormationMasks = Array.AsReadOnly(groups);
            FormationIds = ids.AsReadOnly();
        }

        public string NationSid { get; }
        public string OfficerSid { get; }
        public string DrummerSid { get; }
        public bool HasSeparateLeaders { get; }
        public IReadOnlyList<string> UnitSids { get; }
        public IReadOnlyList<int> FormationIds { get; }
        public IReadOnlyList<IReadOnlyList<int>> FormationMasks { get; }
    }

    public sealed class C3FormationCatalog
    {
        private readonly C3Formation[] definitions;
        private readonly Dictionary<int, int> definitionIndices;
        private readonly C3FormationRecruitment[] recruitments;
        private readonly IReadOnlyList<C3FormationRecruitment> recruitmentView;
        private readonly Dictionary<string, int> recruitmentIndices;

        public C3FormationCatalog(
            IReadOnlyList<C3Formation> sourceDefinitions,
            IReadOnlyList<C3FormationRecruitment> sourceRecruitments)
        {
            if (sourceDefinitions == null || sourceRecruitments == null)
            {
                throw new ArgumentNullException(
                    sourceDefinitions == null
                        ? nameof(sourceDefinitions)
                        : nameof(sourceRecruitments));
            }

            definitions = new C3Formation[sourceDefinitions.Count];
            definitionIndices = new Dictionary<int, int>(sourceDefinitions.Count);
            for (int index = 0; index < definitions.Length; index++)
            {
                C3Formation definition = sourceDefinitions[index];
                if (!definitionIndices.TryAdd(definition.Id, index))
                {
                    throw new InvalidDataException(
                        $"Formation ID '{definition.Id}' is duplicated.");
                }

                definitions[index] = definition;
            }

            recruitments = new C3FormationRecruitment[sourceRecruitments.Count];
            recruitmentIndices = new Dictionary<string, int>(
                sourceRecruitments.Count,
                StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < recruitments.Length; index++)
            {
                C3FormationRecruitment recruitment = sourceRecruitments[index] ??
                    throw new InvalidDataException(
                        "Formation recruitment is missing.");
                string key = RecruitmentKey(
                    recruitment.NationSid,
                    recruitment.OfficerSid);
                if (!recruitmentIndices.TryAdd(key, index))
                {
                    throw new InvalidDataException(
                        $"Formation recruitment '{key}' is duplicated.");
                }

                recruitments[index] = recruitment;
            }

            recruitmentView = Array.AsReadOnly(recruitments);
        }

        public int Count => definitions.Length;
        public IReadOnlyList<C3FormationRecruitment> Recruitments => recruitmentView;

        public C3Formation DefinitionAt(int index) => definitions[index];
        public bool TryGet(int id, out C3Formation definition)
        {
            if (definitionIndices.TryGetValue(id, out int index))
            {
                definition = definitions[index];
                return true;
            }

            definition = default;
            return false;
        }

        public bool TryGetRecruitment(
            string nationSid,
            string officerSid,
            [NotNullWhen(true)] out C3FormationRecruitment? recruitment)
        {
            if (string.IsNullOrWhiteSpace(nationSid) ||
                string.IsNullOrWhiteSpace(officerSid) ||
                !recruitmentIndices.TryGetValue(
                    RecruitmentKey(nationSid, officerSid),
                    out int index))
            {
                recruitment = null;
                return false;
            }

            recruitment = recruitments[index];
            return true;
        }

        private static string RecruitmentKey(string nationSid, string officerSid) =>
            nationSid + "/" + officerSid;
    }
}
