// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace C3Runtime
{
    // Where each profile's achievements persist, by profile id. The game
    // keeps them in the user database; servers, tests and the editor keep
    // them in memory.
    internal interface IC3AchievementStorage
    {
        IReadOnlyDictionary<string, C3AchievementRecord> ReadAll(string profile);
        // Every record in one transaction.
        void Write(string profile, IReadOnlyCollection<C3AchievementRecord> records);
        IReadOnlyList<string> Profiles();
    }

    // One achievement's progress for a profile: its counter, when it was
    // unlocked, null while it is locked, and the distinct marks an
    // achievement of several separate deeds has collected, a bit each.
    public readonly struct C3AchievementRecord
    {
        public C3AchievementRecord(string id, long progress, DateTime? unlockedUtc, long marks = 0)
        {
            Id = id ?? string.Empty;
            Progress = progress;
            UnlockedUtc = unlockedUtc;
            Marks = marks;
        }

        public string Id { get; }
        public long Progress { get; }
        public long Marks { get; }
        public DateTime? UnlockedUtc { get; }
        public bool Unlocked => UnlockedUtc.HasValue;

        internal static string FormatTime(DateTime time) =>
            time.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

        internal static DateTime? ParseTime(string? text) =>
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime time) ? time : null;
    }

    // One achievement of the text stage's list (vanilla/achievements.luau):
    // its id, which names its texts, the rule that counts toward it, the
    // count that unlocks it, and the rule's own settings by field.
    public sealed class C3AchievementDefinition
    {
        private readonly IReadOnlyDictionary<string, double> numbers;
        private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> texts;

        public C3AchievementDefinition(string id, string rule, long target,
            IReadOnlyDictionary<string, double>? numbers = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? texts = null)
        {
            Id = id;
            Rule = rule;
            Target = target;
            this.numbers = numbers ?? new Dictionary<string, double>();
            this.texts = texts ?? new Dictionary<string, IReadOnlyList<string>>();
        }

        public string Id { get; }
        public string Rule { get; }
        public long Target { get; }
        public string NameKey => "ui.achievement." + Id;
        public string DescriptionKey => "ui.achievement." + Id + ".description";

        public double Number(string field, double fallback = 0) =>
            numbers.TryGetValue(field, out double value) ? value : fallback;

        public IReadOnlyList<string> List(string field) =>
            texts.TryGetValue(field, out IReadOnlyList<string> value) ? value : Array.Empty<string>();
    }

    internal sealed class C3MemoryAchievementStorage : IC3AchievementStorage
    {
        private readonly Dictionary<string, Dictionary<string, C3AchievementRecord>> byProfile = new();

        internal static C3MemoryAchievementStorage SeededFrom(IC3AchievementStorage storage)
        {
            var memory = new C3MemoryAchievementStorage();
            foreach (string profile in storage.Profiles())
            {
                memory.Write(profile, new List<C3AchievementRecord>(storage.ReadAll(profile).Values));
            }
            return memory;
        }

        public IReadOnlyDictionary<string, C3AchievementRecord> ReadAll(string profile) =>
            byProfile.TryGetValue(profile, out Dictionary<string, C3AchievementRecord>? records)
                ? new Dictionary<string, C3AchievementRecord>(records, StringComparer.Ordinal)
                : new Dictionary<string, C3AchievementRecord>(StringComparer.Ordinal);

        public void Write(string profile, IReadOnlyCollection<C3AchievementRecord> records)
        {
            if (!byProfile.TryGetValue(profile, out Dictionary<string, C3AchievementRecord>? stored))
            {
                stored = new Dictionary<string, C3AchievementRecord>(StringComparer.Ordinal);
                byProfile[profile] = stored;
            }
            foreach (C3AchievementRecord record in records) stored[record.Id] = record;
        }

        public IReadOnlyList<string> Profiles() => new List<string>(byProfile.Keys);
    }

    // The current profile's achievements: what each counter stands at and
    // which are unlocked. An achievement unlocks once, when its counter
    // reaches its target, and stays unlocked. The records are read from the
    // storage once and changes wait in memory until Flush writes them
    // together, so a match's frequent counting reads and writes no file.
    public sealed class C3Achievements
    {
        private IC3AchievementStorage storage;
        private readonly C3Profile current;
        private Dictionary<string, C3AchievementRecord>? records;
        private string? recordsProfile;
        private readonly Dictionary<string, C3AchievementRecord> unwritten = new(StringComparer.Ordinal);

        internal C3Achievements(IC3AchievementStorage storage, C3Profile current)
        {
            this.storage = storage;
            this.current = current;
        }

        // An achievement of the current profile unlocked, by its id.
        public event Action<string>? Unlocked;

        public IReadOnlyDictionary<string, C3AchievementRecord> ReadAll() =>
            new Dictionary<string, C3AchievementRecord>(Records(), StringComparer.Ordinal);

        public C3AchievementRecord Read(string id) =>
            Records().TryGetValue(id, out C3AchievementRecord record) ? record : new C3AchievementRecord(id, 0, null);

        // Adds amount to the counter and unlocks the achievement once it
        // reaches target; true when this call unlocked it.
        public bool Advance(string id, long amount, long target)
        {
            C3AchievementRecord prior = Read(id);
            return amount > 0 && Set(id, prior.Progress + amount, target, prior.Marks);
        }

        // Collects a deed's mark, from 1; the counter is how many distinct
        // marks there are. True when this call unlocked it.
        public bool Mark(string id, int mark, long target)
        {
            if (mark is < 1 or > 62) return false;
            C3AchievementRecord prior = Read(id);
            long marks = prior.Marks | 1L << mark;
            if (marks == prior.Marks) return false;
            int count = 0;
            for (long left = marks; left != 0; left &= left - 1) count++;
            return Set(id, count, target, marks);
        }

        private bool Set(string id, long value, long target, long marks)
        {
            C3AchievementRecord prior = Read(id);
            if (prior.Unlocked || value <= prior.Progress && marks == prior.Marks) return false;
            long progress = Math.Min(target, Math.Max(prior.Progress, value));
            bool unlocks = progress >= target;
            var record = new C3AchievementRecord(id, progress, unlocks ? DateTime.UtcNow : null, marks);
            Records()[id] = record;
            unwritten[id] = record;
            if (unlocks) Unlocked?.Invoke(id);
            return unlocks;
        }

        // Raises the counter to value if it stands lower, for a best result
        // rather than a running total; true when this call unlocked it.
        public bool Reach(string id, long value, long target) => Set(id, value, target, Read(id).Marks);

        // Writes what changed since the last flush, in one transaction.
        public void Flush()
        {
            if (unwritten.Count == 0 || recordsProfile == null) return;
            storage.Write(recordsProfile, new List<C3AchievementRecord>(unwritten.Values));
            unwritten.Clear();
        }

        private Dictionary<string, C3AchievementRecord> Records()
        {
            if (records != null && recordsProfile == current.Id) return records;
            Flush();
            recordsProfile = current.Id;
            records = new Dictionary<string, C3AchievementRecord>(storage.ReadAll(recordsProfile), StringComparer.Ordinal);
            return records;
        }

        internal IDisposable OverrideInMemory() => new Override(this, new C3MemoryAchievementStorage());

        private sealed class Override : IDisposable
        {
            private readonly C3Achievements owner;
            private readonly IC3AchievementStorage previous;

            public Override(C3Achievements owner, IC3AchievementStorage replacement)
            {
                this.owner = owner;
                owner.Flush();
                previous = owner.storage;
                Swap(replacement);
            }

            public void Dispose() => Swap(previous);

            private void Swap(IC3AchievementStorage next)
            {
                owner.unwritten.Clear();
                owner.records = null;
                owner.storage = next;
            }
        }
    }
}
