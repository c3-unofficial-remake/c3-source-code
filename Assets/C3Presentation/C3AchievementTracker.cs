// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using C3Catalogs;
using C3Objects;
using C3Gameplay;
using C3Replication;
using C3Runtime;
using C3World;
using Unity.Entities;
using UnityEngine;

namespace C3Presentation
{
    // One country beside the local player's: its team, whether it is the
    // player's ally, and the bot type playing it, if a bot does.
    internal readonly struct C3AchievementCountry
    {
        internal C3AchievementCountry(byte team, bool ally, string? bot)
        {
            Team = team;
            Ally = ally;
            Bot = bot;
        }

        internal byte Team { get; }
        internal bool Ally { get; }
        internal string? Bot { get; }
    }

    // What one match tells the achievements of the player who plays it here.
    internal sealed class C3AchievementMatch
    {
        // The match's cheats rule: a match with cheats counts nothing.
        internal bool Cheats { get; set; }
        // A campaign mission or a historical battle.
        internal bool Mission { get; set; }
        internal string? MissionId { get; set; }
        internal int MissionDifficulty { get; set; } = -1;
        internal C3PlayerResult Result { get; set; }
        // The humans who play a country, this player too.
        internal int Humans { get; set; } = 1;
        internal IReadOnlyList<C3AchievementCountry> Others { get; set; } = Array.Empty<C3AchievementCountry>();
        // The generated map's shape and the starting resources; null for a
        // map's world, which names neither.
        internal string? Shape { get; set; }
        internal string? Resources { get; set; }
        internal C3PlayerStatistics? Statistics { get; set; }
        internal ushort TicksPerSecond { get; set; }
        // The match time when the result came, in seconds: the statistics
        // that mark the player finished arrive only after the result.
        internal double ElapsedSeconds { get; set; }
        // The objects the player's statistics count: its own nation's only.
        internal string Nation { get; set; } = string.Empty;
        // An object's usage, and whether it is a mercenary; null when the
        // catalogs do not know it.
        internal Func<C3NationUnitId, (C3ObjectUsage Usage, bool Mercenary)?> Kind { get; set; } = _ => null;
        // A completed research's effect, and the objects it changes; null
        // when the catalogs do not know it.
        internal Func<C3ResearchId, (C3UpgradeEffectType Effect, IReadOnlyList<string> Targets)?> Research { get; set; } = _ => null;
        // How many nations' town centres the player holds completed at once.
        internal int CentreNations { get; set; }
        // The profile's campaign progress, this match's victory included.
        internal IReadOnlyDictionary<string, C3MissionProgressRecord> Missions { get; set; } =
            new Dictionary<string, C3MissionProgressRecord>();

        internal bool Won => Result == C3PlayerResult.Victorious;
        internal bool Lost => Result is C3PlayerResult.Defeated or C3PlayerResult.Surrendered;

        internal double Seconds(ulong tick) => (double)tick / Math.Max((ushort)1, TicksPerSecond);
    }

    // The achievement rules (vanilla/achievements.luau) over what a match
    // tells. A decided match counts once toward the result rules; the
    // statistics rules keep the best one match reached, so they are read
    // as often as the statistics change.
    internal static class C3AchievementRules
    {
        // The result rules and the missions, once per decided match.
        internal static void Decided(C3AchievementMatch match, IEnumerable<C3AchievementDefinition> catalog,
            C3Achievements achievements)
        {
            if (match.Cheats) return;
            // A win or a loss counts outside missions, against an AI on the
            // other side; a match only humans fought counts nothing.
            bool counted = !match.Mission && match.Others.Any(country => !country.Ally && country.Bot != null);
            bool alone = match.Humans == 1;
            foreach (C3AchievementDefinition definition in catalog)
            {
                bool counts = definition.Rule switch
                {
                    "wins" => counted && match.Won,
                    "multiplayer_wins" => counted && match.Won && match.Humans > 1,
                    "water_wins" => counted && match.Won && match.Shape != null && definition.List("shapes").Contains(match.Shape),
                    "wins_with_ai_ally" => counted && match.Won && alone && match.Others.Any(country => country.Ally && country.Bot != null),
                    "losses" => counted && match.Lost,
                    "long_wins" => counted && match.Won && match.ElapsedSeconds > definition.Number("minutes") * 60,
                    "wins_against_impossible" => counted && match.Won && alone &&
                        !match.Others.Any(country => country.Ally && country.Bot != null) &&
                        StrongestTeam(match, definition.List("bots")) >= definition.Number("count"),
                    _ => false
                };
                if (counts) achievements.Advance(definition.Id, 1, definition.Target);
                if (definition.Rule == "missions" && match.Mission)
                    achievements.Reach(definition.Id, Missions(match, definition), definition.Target);
            }
        }

        // The statistics rules, at any time in a match outside missions.
        internal static void Progress(C3AchievementMatch match, IEnumerable<C3AchievementDefinition> catalog,
            C3Achievements achievements)
        {
            if (match.Cheats || match.Mission) return;
            foreach (C3AchievementDefinition definition in catalog)
            {
                if (definition.Rule == "centre_nations")
                {
                    if (match.CentreNations >= definition.Number("count"))
                        achievements.Reach(definition.Id, 1, definition.Target);
                    continue;
                }
                if (match.Statistics is not { } statistics) continue;
                if (match.Resources != null && definition.List("except_resources").Contains(match.Resources)) continue;
                long value = definition.Rule switch
                {
                    "upgrade" => Upgraded(match, statistics, definition) ? 1 : 0,
                    "unit_upgrades" => UnitUpgraded(match, statistics, definition) ? 1 : 0,
                    "research" => Researched(match, statistics, definition),
                    "gathered" => Gathered(match, statistics, definition) >= definition.Number("amount") ? 1 : 0,
                    "sold" => Sold(statistics) >= definition.Number("amount") ? 1 : 0,
                    "population" => Math.Max(statistics.Population,
                        statistics.History.Count == 0 ? 0 : statistics.History.Max(point => point.Population)),
                    "built" => Built(match, statistics, definition),
                    _ => 0
                };
                if (value > 0) achievements.Reach(definition.Id, value, definition.Target);
            }
        }

        // A fact the server sent as it happened, counted at once.
        internal static void Fact(C3AchievementMatch match, C3AchievementFact fact,
            IEnumerable<C3AchievementDefinition> catalog, C3Achievements achievements)
        {
            if (match.Cheats) return;
            string rule = fact.Kind switch
            {
                C3AchievementFactKind.BuildingBurnt => "buildings_burnt",
                C3AchievementFactKind.SquadRefilled => "squads_refilled",
                C3AchievementFactKind.MissionTag => "mission_tags",
                C3AchievementFactKind.SquadFormed => "squads_formed",
                _ => string.Empty
            };
            // A mission's tag is its achievement's number, then its deed's
            // mark after a bar.
            string tag = fact.Tag;
            int mark = 0;
            int bar = tag.IndexOf('|');
            if (bar >= 0)
            {
                if (!int.TryParse(tag.Substring(bar + 1), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out mark) || mark < 1) return;
                tag = tag.Substring(0, bar);
            }
            foreach (C3AchievementDefinition definition in catalog)
            {
                if (definition.Rule != rule) continue;
                if (fact.Kind == C3AchievementFactKind.MissionTag && !definition.List("tags").Contains(tag)) continue;
                if (mark > 0) achievements.Mark(definition.Id, mark, definition.Target);
                else achievements.Advance(definition.Id, 1, definition.Target);
            }
        }

        // The most bots of these types on one enemy team; a country of no
        // team is a team of its own.
        private static int StrongestTeam(C3AchievementMatch match, IReadOnlyList<string> bots)
        {
            var byTeam = new Dictionary<byte, int>();
            int strongest = 0;
            foreach (C3AchievementCountry country in match.Others)
            {
                if (country.Ally || country.Bot == null || !bots.Contains(country.Bot)) continue;
                int count = country.Team == 0 ? 1 : byTeam[country.Team] = byTeam.GetValueOrDefault(country.Team) + 1;
                strongest = Math.Max(strongest, count);
            }
            return strongest;
        }

        // The listed missions won at the difficulty or above.
        private static long Missions(C3AchievementMatch match, C3AchievementDefinition definition)
        {
            int difficulty = (int)definition.Number("difficulty");
            return definition.List("missions").Count(mission =>
                match.Missions.TryGetValue(mission, out C3MissionProgressRecord record) && record.Completed &&
                record.HighestDifficulty >= difficulty);
        }

        // How many of the listed researches the player completed, within the
        // minutes where given. A research names its nation's prefix before
        // what the list names.
        private static long Researched(C3AchievementMatch match, C3PlayerStatistics statistics, C3AchievementDefinition definition)
        {
            double limit = definition.Number("minutes", double.PositiveInfinity) * 60;
            var done = new HashSet<string>(StringComparer.Ordinal);
            foreach (C3StatisticsUpgrade upgrade in statistics.Upgrades)
            {
                if (match.Seconds(upgrade.Tick) > limit) continue;
                string sid = upgrade.Research.ResearchSid.ToString();
                foreach (string research in definition.List("researches"))
                    if (sid.EndsWith(research, StringComparison.Ordinal)) done.Add(research);
            }
            return done.Count;
        }

        // A research's level: the last number of its id, as the original
        // reads its upgrades' levels.
        internal static int LevelOf(C3ResearchId research)
        {
            string sid = research.ResearchSid.ToString();
            int dot = sid.LastIndexOf('.');
            return dot >= 0 && int.TryParse(sid.Substring(dot + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int level) ? level : 0;
        }

        // Whether the player completed a research of one of the effects, on
        // one of the units where they are listed, at the level or above.
        private static bool Upgraded(C3AchievementMatch match, C3PlayerStatistics statistics, C3AchievementDefinition definition)
        {
            IReadOnlyList<string> effects = definition.List("effects");
            IReadOnlyList<string> units = definition.List("units");
            int level = (int)definition.Number("level");
            foreach (C3StatisticsUpgrade upgrade in statistics.Upgrades)
            {
                if (match.Research(upgrade.Research) is not { } research || !effects.Contains(research.Effect.ToString()) ||
                    LevelOf(upgrade.Research) < level) continue;
                if (units.Count == 0 || research.Targets.Any(units.Contains)) return true;
            }
            return false;
        }

        // Whether one of the units has both its damage and its protection
        // upgraded to the level or above.
        private static bool UnitUpgraded(C3AchievementMatch match, C3PlayerStatistics statistics, C3AchievementDefinition definition)
        {
            int level = (int)definition.Number("level");
            var damage = new HashSet<string>(StringComparer.Ordinal);
            var protection = new HashSet<string>(StringComparer.Ordinal);
            foreach (C3StatisticsUpgrade upgrade in statistics.Upgrades)
            {
                if (match.Research(upgrade.Research) is not { } research || LevelOf(upgrade.Research) < level) continue;
                HashSet<string>? into = research.Effect switch
                {
                    C3UpgradeEffectType.Damage => damage,
                    C3UpgradeEffectType.Protection => protection,
                    _ => null
                };
                if (into != null) into.UnionWith(research.Targets);
            }
            return definition.List("units").Any(unit => damage.Contains(unit) && protection.Contains(unit));
        }

        // The most gathered by the time the minutes ran out.
        private static long Gathered(C3AchievementMatch match, C3PlayerStatistics statistics, C3AchievementDefinition definition)
        {
            double limit = definition.Number("minutes", double.PositiveInfinity) * 60;
            long best = 0;
            foreach (C3StatisticsPoint point in statistics.History)
                if (match.Seconds(point.Tick) <= limit) best = Math.Max(best, point.Gathered);
            ulong last = statistics.History.Count == 0 ? 0 : statistics.History[^1].Tick;
            if (match.Seconds(last) <= limit) best = Math.Max(best, statistics.GatheredTotal());
            return best;
        }

        private static long Sold(C3PlayerStatistics statistics)
        {
            long sold = 0;
            foreach (C3ResourceKind kind in Enum.GetValues(typeof(C3ResourceKind)))
                sold += statistics.Resource(C3ResourceStatistic.Sold, kind);
            return sold;
        }

        // The most of one matching object type the player's nation made. A
        // usage counts no mercenary, as the original's mercenaries count
        // only by name.
        private static long Built(C3AchievementMatch match, C3PlayerStatistics statistics, C3AchievementDefinition definition)
        {
            IReadOnlyList<string> objects = definition.List("objects");
            IReadOnlyList<string> suffixes = definition.List("suffixes");
            IReadOnlyList<string> usages = definition.List("usages");
            long best = 0;
            foreach ((C3NationUnitId id, C3UnitStatistics row) in statistics.Units)
            {
                if (!string.Equals(id.NationSid.ToString(), match.Nation, StringComparison.OrdinalIgnoreCase)) continue;
                string sid = id.ObjectSid.ToString();
                bool matches = objects.Contains(sid) || suffixes.Any(suffix => sid.EndsWith(suffix, StringComparison.Ordinal)) ||
                    usages.Count > 0 && match.Kind(id) is { Mercenary: false } kind && usages.Contains(kind.Usage.ToString());
                if (matches) best = Math.Max(best, row.Built);
            }
            return best;
        }
    }

    // When one match's result counts: once, when this client saw its own
    // country playing and then decided. A rejoin or reload of a match
    // already decided sees it decided from the start and counts nothing
    // again.
    internal sealed class C3AchievementDecision
    {
        private bool sawPlaying;
        private bool counted;

        // The results the server sent; true once, when they decide the
        // player's country after it was seen playing.
        internal bool Observe(IReadOnlyList<C3PlayerResultEntry> results, PlayerSlotId slot)
        {
            if (counted || !slot.IsValid) return false;
            C3PlayerResult? own = null;
            foreach (C3PlayerResultEntry entry in results)
                if (entry.Slot == slot) own = entry.Result;
            if (own == null) return false;
            if (own == C3PlayerResult.Playing)
            {
                sawPlaying = true;
                return false;
            }
            if (!sawPlaying) return false;
            counted = true;
            return true;
        }
    }

    // Counts the local player's matches toward the profile's achievements
    // on this machine, whoever serves the match: never a replay, the
    // editor's play or a spectator's seat.
    internal sealed class C3AchievementTracker : IDisposable
    {
        private readonly C3Process process;
        private readonly C3MatchRuntime matches;
        private readonly Func<IReadOnlyList<C3AchievementDefinition>> catalog;
        private C3Match? match;
        private C3ClientSession? client;
        private C3ClientReplicationReceiveSystem? replication;
        private C3NetworkTransportSystem? transport;
        private C3AchievementDecision decision = new();

        public C3AchievementTracker(C3Process process, C3MatchRuntime matches,
            Func<IReadOnlyList<C3AchievementDefinition>> catalog)
        {
            this.process = process;
            this.matches = matches;
            this.catalog = catalog;
            matches.Changed += Observe;
        }

        private void Observe(C3Match? next)
        {
            if (client != null)
            {
                client.Players.ResultsChanged -= ResultChanged;
                client.Players.RosterChanged -= ResultChanged;
                if (replication != null) replication.StatisticsChanged -= StatisticsChanged;
                if (transport != null) transport.Unhandle(C3Packets.AchievementFact, FactReceived);
                if (replication != null) replication.SquadResultReceived -= SquadResultReceived;
            }
            Flush();
            match = next is ReplayMatch ? null : next;
            client = match?.Sessions.OfType<C3ClientSession>().FirstOrDefault();
            replication = client?.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            transport = client?.World.GetExistingSystemManaged<C3NetworkTransportSystem>();
            decision = new C3AchievementDecision();
            if (client == null) return;
            client.Players.ResultsChanged += ResultChanged;
            // The results may come before the join says which country is
            // the player's.
            client.Players.RosterChanged += ResultChanged;
            if (replication != null) replication.StatisticsChanged += StatisticsChanged;
            if (transport != null) transport.Handle(C3Packets.AchievementFact, FactReceived);
            if (replication != null) replication.SquadResultReceived += SquadResultReceived;
            ResultChanged();
        }

        private void StatisticsChanged()
        {
            try
            {
                if (Facts(deciding: false) is { } facts) C3AchievementRules.Progress(facts, catalog(), process.Achievements);
            }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        // A squad this player formed: the server answers only the one who
        // asked.
        private void SquadResultReceived(C3SquadCreationResult result)
        {
            if (result is C3SquadCreationResult.Created or C3SquadCreationResult.CreatedFilled)
                FactReceived(0, new C3AchievementFact(C3AchievementFactKind.SquadFormed));
        }

        private void FactReceived(int peerId, in C3AchievementFact fact)
        {
            try
            {
                if (Facts(deciding: false) is { } facts) C3AchievementRules.Fact(facts, fact, catalog(), process.Achievements);
            }
            catch (Exception exception) { Debug.LogException(exception); }
            Flush();
        }

        private void ResultChanged()
        {
            if (client == null || !client.Players.IsJoined || client.Players.IsSpectator ||
                !decision.Observe(client.Players.Results, client.Players.PrimarySlot))
                return;
            try
            {
                if (Facts(deciding: true) is not { } facts) return;
                C3AchievementRules.Progress(facts, catalog(), process.Achievements);
                C3AchievementRules.Decided(facts, catalog(), process.Achievements);
            }
            catch (Exception exception) { Debug.LogException(exception); }
            Flush();
        }

        private void Flush()
        {
            try { process.Achievements.Flush(); }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        // What the match tells, or null when it counts nothing; deciding:
        // with the campaign progress and the match time, which only the
        // decision reads.
        private C3AchievementMatch? Facts(bool deciding)
        {
            if (match == null || client?.Bootstrap is not { } bootstrap || client.IsEditorMode ||
                client.Players.IsSpectator || !client.Players.IsJoined)
                return null;
            PlayerSlotId slot = client.Players.PrimarySlot;
            IReadOnlyList<WorldParticipant> participants = bootstrap.Blueprint.Participants;
            WorldParticipant? self = participants.FirstOrDefault(participant => participant.SlotId == slot);
            if (self == null) return null;
            C3RosterView roster = client.Players.Roster;
            var others = new List<C3AchievementCountry>();
            foreach (WorldParticipant participant in participants)
            {
                if (participant.SlotId == slot) continue;
                C3RosterCountry? country = roster.Countries.Cast<C3RosterCountry?>()
                    .FirstOrDefault(row => row!.Value.Slot == participant.SlotId);
                others.Add(new C3AchievementCountry(participant.Team, self.IsAlly(participant), country?.Bot?.Id));
            }

            C3MissionStateMessage? mission = client.Mission.State;
            var progress = new Dictionary<string, C3MissionProgressRecord>(StringComparer.OrdinalIgnoreCase);
            if (deciding)
                foreach ((string id, C3MissionProgressRecord record) in process.CampaignProgress.ReadAll()) progress[id] = record;
            // This match's victory, whichever tracker hears of it first.
            if (deciding && mission is { } running && running.MissionId.Length > 0 &&
                client.Players.Result == C3PlayerResult.Victorious)
            {
                progress.TryGetValue(running.MissionId, out C3MissionProgressRecord prior);
                progress[running.MissionId] = new C3MissionProgressRecord(running.MissionId, prior.CampaignId, true,
                    Math.Max(prior.Completed ? prior.HighestDifficulty : -1, running.Difficulty), prior.Attempts, prior.UpdatedUtc);
            }

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(client.World.EntityManager);
            C3MatchSetup? setup = match.GeneratedSetup;
            C3MatchStatistics? statistics = replication?.Statistics;
            ushort ticksPerSecond = (ushort)bootstrap.Blueprint.Timing.SimulationTicksPerSecond;
            double elapsed = 0;
            if (deciding)
            {
                using EntityQuery clocks = client.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
                if (clocks.TryGetSingleton(out C3ReplicaClock clock))
                    elapsed = (double)clock.LatestServerTick / Math.Max((ushort)1, ticksPerSecond);
            }
            return new C3AchievementMatch
            {
                Cheats = bootstrap.Cheats,
                Mission = mission != null || match.Mission != null,
                MissionId = mission?.MissionId,
                MissionDifficulty = mission?.Difficulty ?? -1,
                Result = client.Players.Result,
                // A spectator plays no country: it makes no match a
                // multiplayer one.
                Humans = roster.Players.Count(row => row.Kind == C3PlayerKind.Human && !row.Controls.IsEmpty),
                Others = others,
                Shape = setup?.Map.Find("shape"),
                Resources = setup?.Rules.Resources,
                Statistics = statistics?.Players.GetValueOrDefault(slot.Value),
                TicksPerSecond = ticksPerSecond,
                ElapsedSeconds = elapsed,
                Nation = self.CountrySid,
                Kind = id => catalogs.NationUnits.TryGet(id, out C3NationUnit? unit)
                    ? (unit!.Definition.Usage, catalogs.Economy.Get(id).Mercenary)
                    : null,
                Research = id =>
                {
                    if (!catalogs.Research.TryGet(id, out C3Research? research)) return null;
                    IReadOnlyList<string> targets = research.Effect is C3ResearchEffect.DefinitionStats stats
                        ? stats.TargetDefinitions.Select(target => target.ObjectSid.ToString()).ToArray()
                        : Array.Empty<string>();
                    return (research.EffectType, targets);
                },
                CentreNations = CentreNations(client, slot, catalogs),
                Missions = progress
            };
        }

        // The nations of the completed, living town centres the player owns.
        private static int CentreNations(C3ClientSession client, PlayerSlotId slot, C3WorldCatalogs catalogs)
        {
            EntityManager entities = client.World.EntityManager;
            using EntityQuery buildings = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Building>(),
                ComponentType.ReadOnly<C3NationUnitIndex>(), ComponentType.ReadOnly<C3LifeState>(),
                ComponentType.ReadOnly<WorldEntityOwner>());
            using Unity.Collections.NativeArray<Entity> found = buildings.ToEntityArray(Unity.Collections.Allocator.Temp);
            var nations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Entity entity in found)
            {
                if (entities.GetComponentData<WorldEntityOwner>(entity).SlotId != slot ||
                    !entities.GetComponentData<C3LifeState>(entity).IsAlive ||
                    entities.HasComponent<C3ConstructionSite>(entity) &&
                    entities.GetComponentData<C3ConstructionSite>(entity).Status != C3ConstructionStatus.Complete) continue;
                C3NationUnitId id = C3WorldCatalogAccess.IdOf(entities, entity);
                if (catalogs.NationUnits.TryGet(id, out C3NationUnit? unit) && unit!.Definition.Building &&
                    unit.Definition.Usage == C3ObjectUsage.Center)
                    nations.Add(id.NationSid.ToString());
            }
            return nations.Count;
        }

        public void Dispose()
        {
            matches.Changed -= Observe;
            Observe(null);
        }
    }
}
