// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    // Whom an officer recruits into a new squad. The command panel offers
    // its sizes and checks a click by this rule on the client's replicas;
    // the authority forms the squad by the same rule.
    public static class C3SquadRecruitment
    {
        // The authority searches a quarter further than the panel: the
        // client's replicas trail the server's positions, so troops the
        // panel counted at the edge may stand past it on the server.
        public const float AuthorityReach = 1.25f;

        public struct Candidate
        {
            public Entity Entity;
            public C3NationUnitId Unit;
            public uint Owner;
            public float2 Position;
            // Orders equal distances the same way on both sides.
            public ulong Id;
            // Alive and in no squad, nor promised to one.
            public bool Free;
            // A guarding troop stays at its post; a guarding drummer comes.
            public bool Guarding;
        }

        // A squad of this formation takes an officer and a drummer of its own.
        public static bool NeedsDrummer(C3FormationRecruitment profile, C3Formation formation) =>
            profile.HasSeparateLeaders && formation.OfficerCount != 0;

        public static bool CanForm(C3FormationRecruitment profile, C3Formation formation, int troops, bool drummer) =>
            troops >= formation.UnitCount && (drummer || !NeedsDrummer(profile, formation));

        // The free troops within reach by type, as the panel offers sizes
        // from; returns whether a drummer is within reach.
        public static bool Count(in Candidate officer, IReadOnlyList<Candidate> candidates,
            C3FormationRecruitment profile, float radius, IDictionary<string, int> troops)
        {
            troops.Clear();
            bool drummer = false;
            foreach (Candidate candidate in candidates)
            {
                if (!InReach(officer, candidate, radius)) continue;
                string sid = candidate.Unit.ObjectSid.ToString();
                if (sid == profile.DrummerSid) drummer = true;
                if (candidate.Guarding || !Contains(profile.UnitSids, sid)) continue;
                troops.TryGetValue(sid, out int count);
                troops[sid] = count + 1;
            }
            return drummer;
        }

        // The members of the squad the officer forms of the troop type: the
        // nearest troops, then the officer and the nearest drummer when the
        // formation takes leaders. Preferred candidates (the ones a client
        // recruited and sent) come first, the nearest of the rest fill what
        // they cannot. Sorts the candidates in place.
        public static C3SquadCreationResult Recruit(in Candidate officer, List<Candidate> candidates,
            C3FormationRecruitment profile, C3Formation formation, C3NationUnitId troop, float radius,
            List<Entity> members, ICollection<Entity>? preferred = null)
        {
            members.Clear();
            if (!officer.Free) return C3SquadCreationResult.InvalidOfficer;
            Candidate leader = officer;
            candidates.RemoveAll(candidate => !InReach(leader, candidate, radius));
            candidates.Sort((left, right) =>
            {
                if (left.Entity == leader.Entity) return right.Entity == leader.Entity ? 0 : -1;
                if (right.Entity == leader.Entity) return 1;
                if (preferred != null)
                {
                    int choice = preferred.Contains(right.Entity).CompareTo(preferred.Contains(left.Entity));
                    if (choice != 0) return choice;
                }
                int distance = math.distancesq(left.Position, leader.Position)
                    .CompareTo(math.distancesq(right.Position, leader.Position));
                return distance != 0 ? distance : left.Id.CompareTo(right.Id);
            });
            Entity drummer = Entity.Null;
            foreach (Candidate candidate in candidates)
                if (candidate.Unit.ObjectSid.ToString() == profile.DrummerSid)
                {
                    drummer = candidate.Entity;
                    break;
                }
            bool leaders = NeedsDrummer(profile, formation);
            if (leaders && drummer == Entity.Null) return C3SquadCreationResult.RequireDrummer;
            if (!troop.IsValid || !troop.NationSid.Equals(officer.Unit.NationSid) ||
                !Contains(profile.UnitSids, troop.ObjectSid.ToString()))
                return C3SquadCreationResult.RequireMoreUnits;
            foreach (Candidate candidate in candidates)
            {
                if (members.Count == formation.UnitCount) break;
                if (!candidate.Guarding && candidate.Unit.Equals(troop)) members.Add(candidate.Entity);
            }
            if (members.Count != formation.UnitCount)
            {
                members.Clear();
                return C3SquadCreationResult.RequireMoreUnits;
            }
            // Only actual leaders join, never the troop a profile recruits with.
            if (leaders)
            {
                members.Add(officer.Entity);
                members.Add(drummer);
            }
            return C3SquadCreationResult.Created;
        }

        private static bool InReach(in Candidate officer, in Candidate candidate, float radius) =>
            candidate.Free && candidate.Owner == officer.Owner &&
            candidate.Unit.NationSid.Equals(officer.Unit.NationSid) &&
            math.distancesq(candidate.Position, officer.Position) <= radius * radius;

        private static bool Contains(IReadOnlyList<string> sids, string sid)
        {
            for (int index = 0; index < sids.Count; index++)
                if (sids[index] == sid) return true;
            return false;
        }
    }
}
