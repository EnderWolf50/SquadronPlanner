using System.Collections.Generic;
using System.Linq;

namespace SquadronPlanner.Domain;

public static class Solver
{
    public const int TeamSize = 4;

    /// <summary>
    /// The best plan of every eligible team, best first. Each team is scored against every reachable training pool,
    /// so the search has no depth limit: at most 70 teams times about 231 pools.
    /// </summary>
    public static IReadOnlyList<Plan> Solve(Squadron squadron, Mission mission, Requirement requirement, IReadOnlyList<Regimen> regimens)
    {
        var graph = TrainingGraph.Build(squadron.Pool, squadron.Cap, regimens);
        var ready = squadron.Recruits.Where(r => !r.Busy).ToList();
        var plans = new List<Plan>();
        foreach (var team in Teams(ready))
        {
            if (!team.Any(r => r.Level >= mission.RequiredLevel)) continue;

            var teamStats = team.Aggregate(Stats.Zero, (sum, r) => sum + r.Stats);
            Plan? best = null;
            foreach (var node in graph.Nodes)
            {
                var totals = teamStats + node.Pool;
                var met = Met.Of(totals, requirement.Required);
                var plan = new Plan(team, teamStats, node.Pool, node.Path, totals, requirement.Required, met, mission.SuccessPercent(requirement, met), (totals - requirement.Required).Sum);
                if (best is null || Rank(plan, best) < 0) best = plan;
            }

            plans.Add(best!);
        }

        plans.Sort(Rank);
        return plans;
    }

    /// <summary>
    /// Higher success first, then the smaller shortfall, so a plan no team can finish lands as close as chemistry
    /// can carry it, then fewer training sessions, then teams that waste less mission EXP
    /// (more recruits below the level cap, lower total level), then the larger margin over the requirement.
    /// </summary>
    public static int Rank(Plan a, Plan b)
    {
        int order;
        if ((order = b.SuccessPercent.CompareTo(a.SuccessPercent)) != 0) return order;
        if ((order = a.Shortfall.CompareTo(b.Shortfall)) != 0) return order;
        if ((order = a.TrainingCount.CompareTo(b.TrainingCount)) != 0) return order;
        if ((order = b.RecruitsBelowMaxLevel.CompareTo(a.RecruitsBelowMaxLevel)) != 0) return order;
        if ((order = a.TotalLevel.CompareTo(b.TotalLevel)) != 0) return order;
        return b.Slack.CompareTo(a.Slack);
    }

    private static IEnumerable<Recruit[]> Teams(IReadOnlyList<Recruit> recruits)
    {
        var n = recruits.Count;
        for (var a = 0; a < n; a++)
        for (var b = a + 1; b < n; b++)
        for (var c = b + 1; c < n; c++)
        for (var d = c + 1; d < n; d++)
            yield return [recruits[a], recruits[b], recruits[c], recruits[d]];
    }
}
