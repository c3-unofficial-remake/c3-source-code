// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace C3Runtime
{
    // Where each profile's campaign mission progress persists, by profile
    // id. The game keeps it in the user database; servers, tests and the
    // editor keep it in memory.
    internal interface IC3CampaignProgressStorage
    {
        IReadOnlyDictionary<string, C3MissionProgressRecord> ReadAll(string profile);
        void Write(string profile, C3MissionProgressRecord record);
        IReadOnlyList<string> Profiles();
    }

    // One mission's progress record for a profile.
    public readonly struct C3MissionProgressRecord
    {
        public C3MissionProgressRecord(
            string missionId,
            string campaignId,
            bool completed,
            int highestDifficulty,
            int attempts,
            string updatedUtc)
        {
            MissionId = missionId ?? string.Empty;
            CampaignId = campaignId ?? string.Empty;
            Completed = completed;
            HighestDifficulty = highestDifficulty;
            Attempts = attempts;
            UpdatedUtc = updatedUtc ?? string.Empty;
        }

        public string MissionId { get; }
        public string CampaignId { get; }
        public bool Completed { get; }
        // 0 = Easy, 1 = Normal, 2 = Hard, 3 = Very Hard; -1 when not yet completed.
        public int HighestDifficulty { get; }
        public int Attempts { get; }
        public string UpdatedUtc { get; }
    }

    internal sealed class C3MemoryCampaignProgressStorage : IC3CampaignProgressStorage
    {
        private readonly Dictionary<string, Dictionary<string, C3MissionProgressRecord>> byProfile = new();

        internal static C3MemoryCampaignProgressStorage SeededFrom(IC3CampaignProgressStorage storage)
        {
            var memory = new C3MemoryCampaignProgressStorage();
            foreach (string profile in storage.Profiles())
            {
                foreach (C3MissionProgressRecord record in storage.ReadAll(profile).Values)
                    memory.Write(profile, record);
            }
            return memory;
        }

        public IReadOnlyDictionary<string, C3MissionProgressRecord> ReadAll(string profile)
        {
            if (!byProfile.TryGetValue(profile, out Dictionary<string, C3MissionProgressRecord>? records))
            {
                return new Dictionary<string, C3MissionProgressRecord>(StringComparer.OrdinalIgnoreCase);
            }

            return new Dictionary<string, C3MissionProgressRecord>(records, StringComparer.OrdinalIgnoreCase);
        }

        public void Write(string profile, C3MissionProgressRecord record)
        {
            if (!byProfile.TryGetValue(profile, out Dictionary<string, C3MissionProgressRecord>? records))
            {
                records = new Dictionary<string, C3MissionProgressRecord>(StringComparer.OrdinalIgnoreCase);
                byProfile[profile] = records;
            }
            records[record.MissionId] = record;
        }

        public IReadOnlyList<string> Profiles() => new List<string>(byProfile.Keys);
    }

    // The current profile's campaign mission progress (unlocks, completion
    // state and highest difficulty completed); profile: another profile's.
    public sealed class C3CampaignProgress
    {
        private IC3CampaignProgressStorage storage;
        private readonly C3Profile current;

        internal C3CampaignProgress(IC3CampaignProgressStorage storage, C3Profile current)
        {
            this.storage = storage;
            this.current = current;
        }

        public string ActiveProfile => current.Id;

        public IReadOnlyDictionary<string, C3MissionProgressRecord> ReadAll(string? profile = null) =>
            storage.ReadAll(ResolveProfile(profile));

        public bool IsCompleted(string missionId, string? profile = null)
        {
            if (string.IsNullOrWhiteSpace(missionId)) return false;
            return ReadAll(profile).TryGetValue(missionId.Trim(), out C3MissionProgressRecord record) && record.Completed;
        }

        public int HighestDifficulty(string missionId, string? profile = null)
        {
            if (string.IsNullOrWhiteSpace(missionId)) return -1;
            return ReadAll(profile).TryGetValue(missionId.Trim(), out C3MissionProgressRecord record) && record.Completed
                ? record.HighestDifficulty
                : -1;
        }

        public HashSet<string> CompletedMissions(string? profile = null)
        {
            var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (C3MissionProgressRecord record in ReadAll(profile).Values)
            {
                if (record.Completed) completed.Add(record.MissionId);
            }
            return completed;
        }

        public void RecordAttempt(string campaignId, string missionId, string? profile = null)
        {
            if (string.IsNullOrWhiteSpace(missionId)) return;
            string resolvedProfile = ResolveProfile(profile);
            string id = missionId.Trim();
            IReadOnlyDictionary<string, C3MissionProgressRecord> existing = storage.ReadAll(resolvedProfile);
            existing.TryGetValue(id, out C3MissionProgressRecord prior);
            string campaign = !string.IsNullOrWhiteSpace(campaignId) ? campaignId.Trim() : prior.CampaignId;
            storage.Write(resolvedProfile, new C3MissionProgressRecord(
                id,
                campaign,
                prior.Completed,
                prior.Completed ? prior.HighestDifficulty : -1,
                prior.Attempts + 1,
                DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)));
        }

        public void RecordVictory(string campaignId, string missionId, int difficulty, string? profile = null)
        {
            if (string.IsNullOrWhiteSpace(missionId)) return;
            string resolvedProfile = ResolveProfile(profile);
            string id = missionId.Trim();
            IReadOnlyDictionary<string, C3MissionProgressRecord> existing = storage.ReadAll(resolvedProfile);
            existing.TryGetValue(id, out C3MissionProgressRecord prior);
            string campaign = !string.IsNullOrWhiteSpace(campaignId) ? campaignId.Trim() : prior.CampaignId;
            int clampedDifficulty = Math.Clamp(difficulty, 0, 3);
            int highest = prior.Completed ? Math.Max(prior.HighestDifficulty, clampedDifficulty) : clampedDifficulty;
            storage.Write(resolvedProfile, new C3MissionProgressRecord(
                id,
                campaign,
                completed: true,
                highest,
                Math.Max(1, prior.Attempts),
                DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)));
        }

        internal IDisposable OverrideInMemory() => new Override(this, new C3MemoryCampaignProgressStorage());

        private string ResolveProfile(string? profile) => string.IsNullOrEmpty(profile) ? ActiveProfile : profile;

        private sealed class Override : IDisposable
        {
            private readonly C3CampaignProgress owner;
            private readonly IC3CampaignProgressStorage previous;

            public Override(C3CampaignProgress owner, IC3CampaignProgressStorage replacement)
            {
                this.owner = owner;
                previous = owner.storage;
                owner.storage = replacement;
            }

            public void Dispose() => owner.storage = previous;
        }
    }
}
