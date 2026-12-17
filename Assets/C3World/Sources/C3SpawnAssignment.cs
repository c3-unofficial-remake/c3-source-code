// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3MapGenerator;

namespace C3World
{
    // Where the room places its players: anywhere; allies on neighbouring
    // points (the original's Nearby); each team on one point its members
    // share; or by the host's hand, teammates may share a point.
    public enum C3StartPositions : byte { Random, AlliesNearby, AlliesShare, Manual }

    // Point ids index the parameters-only generator's PlayerSpawns. Country
    // ownership stays independent of the number of points on the map.
    public static class C3SpawnAssignment
    {
        // How many start points the players take: one a team when allies
        // share, a player without a team its own; else one each.
        public static int Starts(IReadOnlyList<int> teams, C3StartPositions mode) =>
            mode == C3StartPositions.AlliesShare ? teams.Select((team, player) => team == 0 ? -1 - player : team).Distinct().Count()
                : teams.Count;

        // The fewest start points the players can take: one a team when
        // allies share or the host may stack teammates by hand.
        public static int Least(IReadOnlyList<int> teams, C3StartPositions mode) =>
            Starts(teams, mode == C3StartPositions.Manual ? C3StartPositions.AlliesShare : mode);

        // Whether a draw needs the points' positions: teams that share
        // starts spread apart, and allies nearby cluster when a team of two
        // or more plays.
        public static bool NeedsPoints(IReadOnlyList<int> teams, C3StartPositions mode) =>
            mode == C3StartPositions.AlliesShare ||
            mode == C3StartPositions.AlliesNearby && teams.Where(team => team != 0).GroupBy(team => team).Any(team => team.Count() > 1);

        public static int[] Draw(IReadOnlyList<GeneratorVector2> points, IReadOnlyList<int> teams, int seed,
            C3StartPositions mode)
        {
            if (Starts(teams, mode) > points.Count) throw new ArgumentException("There are fewer points than players.");
            int[] assignment = new int[teams.Count];
            List<int> free = new();
            for (int i = 0; i < points.Count; i++) free.Add(i);
            Random random = new(seed);
            int Take(int index)
            {
                int point = free[index];
                free.RemoveAt(index);
                return point;
            }

            if (mode == C3StartPositions.AlliesShare)
            {
                Dictionary<int, int> pointOfTeam = new();
                List<int> taken = new();
                for (int player = 0; player < teams.Count; player++)
                {
                    if (teams[player] != 0 && pointOfTeam.TryGetValue(teams[player], out int shared))
                    {
                        assignment[player] = shared;
                        continue;
                    }
                    // A mask with more points than teams: each next team takes the
                    // point farthest from those taken, so no two crowd one side.
                    int pick = random.Next(free.Count);
                    if (taken.Count > 0)
                    {
                        float farthest = -1;
                        for (int index = 0; index < free.Count; index++)
                        {
                            float nearest = taken.Min(other => Distance(points[free[index]], points[other]));
                            if (nearest > farthest) (farthest, pick) = (nearest, index);
                        }
                    }
                    assignment[player] = Take(pick);
                    taken.Add(assignment[player]);
                    if (teams[player] != 0) pointOfTeam[teams[player]] = assignment[player];
                }
                return assignment;
            }

            // Random starting points with allies nearby: teams of two or more
            // in random order each take neighbouring points, lone and
            // teamless players the rest at random.
            List<int> rest = new();
            List<List<int>> clustered = new();
            if (mode == C3StartPositions.AlliesNearby)
                foreach (IGrouping<int, int> team in Enumerable.Range(0, teams.Count).Where(player => teams[player] != 0)
                             .GroupBy(player => teams[player]).OrderBy(team => team.Key))
                    if (team.Count() > 1) clustered.Add(team.ToList());
            for (int player = 0; player < teams.Count; player++)
                if (!clustered.Any(team => team.Contains(player))) rest.Add(player);
            while (clustered.Count > 0)
            {
                int pick = random.Next(clustered.Count);
                List<int> members = clustered[pick];
                clustered.RemoveAt(pick);
                List<int> near = Neighbours(points, free, members.Count, random);
                foreach (int member in members)
                {
                    int at = random.Next(near.Count);
                    assignment[member] = near[at];
                    free.Remove(near[at]);
                    near.RemoveAt(at);
                }
            }
            foreach (int player in rest)
                assignment[player] = Take(seed == 0 && mode == C3StartPositions.Random ? 0 : random.Next(free.Count));
            return assignment;
        }

        // A team's points: a random free point, then each next one the free
        // point nearest to most chosen points, ties to the smaller summed
        // distance.
        private static List<int> Neighbours(IReadOnlyList<GeneratorVector2> points, List<int> free, int count, Random random)
        {
            List<int> chosen = new() { free[random.Next(free.Count)] };
            while (chosen.Count < count)
            {
                List<(int Point, int Votes, float Distance)> nearest = new();
                foreach (int from in chosen)
                {
                    int best = -1;
                    float distance = 0;
                    foreach (int candidate in free)
                    {
                        if (chosen.Contains(candidate)) continue;
                        float length = Distance(points[from], points[candidate]);
                        if (best < 0 || distance > length) (best, distance) = (candidate, length);
                    }
                    if (best < 0) continue;
                    int index = nearest.FindIndex(entry => entry.Point == best);
                    if (index < 0) nearest.Add((best, 1, distance));
                    else nearest[index] = (best, nearest[index].Votes + 1, nearest[index].Distance + distance);
                }
                if (nearest.Count == 0) throw new ArgumentException("There are fewer points than players.");
                (int Point, int Votes, float Distance) pick = nearest[0];
                foreach ((int Point, int Votes, float Distance) entry in nearest)
                    if (entry.Votes > pick.Votes || entry.Votes == pick.Votes && entry.Distance < pick.Distance) pick = entry;
                chosen.Add(pick.Point);
            }
            return chosen;
        }

        // Manual placements after a player changed team: a point keeps its
        // first player's team, and every other player there joins a teammate's
        // point, else takes a free one, else is left for the start to place.
        public static int[] Untangle(IReadOnlyList<int> assigned, IReadOnlyList<int> teams, int points)
        {
            int[] result = new int[assigned.Count];
            var holder = new Dictionary<int, int>();
            for (int player = 0; player < assigned.Count; player++)
            {
                int point = assigned[player];
                result[player] = point < 0 || point >= points ? -1 : point;
                if (result[player] < 0) continue;
                if (!holder.TryGetValue(point, out int first)) holder[point] = player;
                else if (teams[player] == 0 || teams[first] != teams[player]) result[player] = -2;
            }
            for (int player = 0; player < assigned.Count; player++)
            {
                if (result[player] != -2) continue;
                result[player] = -1;
                if (teams[player] != 0)
                    foreach ((int point, int first) in holder)
                        if (teams[first] == teams[player])
                        {
                            result[player] = point;
                            break;
                        }
                if (result[player] >= 0) continue;
                for (int point = 0; point < points; point++)
                    if (!holder.ContainsKey(point))
                    {
                        result[player] = point;
                        holder[point] = player;
                        break;
                    }
            }
            return result;
        }

        // Manual leaves unplaced players to chance: each joins a teammate's
        // point, else takes a random point nobody holds, as Random would.
        public static int[] FillUnassigned(IReadOnlyList<int> assigned, int points, Random random, IReadOnlyList<int>? teams = null)
        {
            List<int> free = new();
            for (int point = 0; point < points; point++)
                if (!assigned.Contains(point)) free.Add(point);
            int[] filled = new int[assigned.Count];
            for (int player = 0; player < assigned.Count; player++)
            {
                if (assigned[player] >= 0)
                {
                    filled[player] = assigned[player];
                    continue;
                }
                int team = teams != null && player < teams.Count ? teams[player] : 0;
                int ally = -1;
                for (int other = 0; other < assigned.Count && team != 0 && ally < 0; other++)
                    if (assigned[other] >= 0 && teams![other] == team) ally = other;
                if (ally >= 0)
                {
                    filled[player] = assigned[ally];
                    continue;
                }
                if (free.Count == 0) throw new ArgumentException("There are fewer points than players.");
                int pick = random.Next(free.Count);
                filled[player] = free[pick];
                free.RemoveAt(pick);
            }
            return filled;
        }

        private static float Distance(GeneratorVector2 a, GeneratorVector2 b) =>
            MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
