using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadronPlanner.Domain;

public enum Stat
{
    Physical,
    Mental,
    Tactical,
}

/// <summary>What a chemistry condition or a mission affinity looks at in a recruit.</summary>
public enum Facet
{
    Race,
    ClassJob,
}

public static class FacetExtensions
{
    public static uint Of(this Facet facet, Recruit recruit) => facet == Facet.Race ? recruit.Race : recruit.ClassJobId;
}

/// <summary>
/// When a recruit's chemistry (吉兆) applies, one case per kind of <c>GcArmyExpeditionTraitCond</c> row.
/// "Another member" never counts the recruit itself. Where the game's wording is ambiguous the case takes the stricter
/// reading, so a plan never counts chemistry the game might not grant; docs/TW_API13_CHANGES.md lists those readings.
/// </summary>
public abstract record Trigger
{
    private Trigger()
    {
    }

    /// <summary>執行任務.</summary>
    public sealed record Always : Trigger;

    /// <summary>達到分隊任務所需等級.</summary>
    public sealed record AtMissionLevel : Trigger;

    /// <summary>等級達到50以上.</summary>
    public sealed record AtLevel(int Level) : Trigger;

    /// <summary>與{race or class}同行: another member has this race or class.</summary>
    public sealed record With(Facet Facet, uint Id) : Trigger;

    /// <summary>與自己同種族人同行 / 與自己同職業人同行: another member shares mine.</summary>
    public sealed record WithSame(Facet Facet) : Trigger;

    /// <summary>同行者與自己的種族不同 / 職業不同: every other member differs from me.</summary>
    public sealed record OthersDiffer(Facet Facet) : Trigger;

    /// <summary>同行者的種族均不相同 / 職業均不相同: all four members are distinct.</summary>
    public sealed record AllDistinct(Facet Facet) : Trigger;

    /// <summary>同種族者有3人以上 / 同職業者有3人以上: at least this many members, me included, share mine.</summary>
    public sealed record AtLeastSame(Facet Facet, int Count) : Trigger;

    /// <summary><c>GcArmyExpeditionTraitCond</c> row to trigger. Rows 4-9 and 10-18 name a race or class in the sheet's own order.</summary>
    public static readonly IReadOnlyDictionary<uint, Trigger> ByCondRow = new Dictionary<uint, Trigger>
    {
        [1] = new Always(),
        [2] = new AtMissionLevel(),
        [3] = new AtLevel(50),
        [4] = new With(Facet.Race, 1),
        [5] = new With(Facet.Race, 2),
        [6] = new With(Facet.Race, 4),
        [7] = new With(Facet.Race, 3),
        [8] = new With(Facet.Race, 5),
        [9] = new With(Facet.Race, 6),
        [10] = new With(Facet.ClassJob, 1),
        [11] = new With(Facet.ClassJob, 3),
        [12] = new With(Facet.ClassJob, 5),
        [13] = new With(Facet.ClassJob, 4),
        [14] = new With(Facet.ClassJob, 29),
        [15] = new With(Facet.ClassJob, 2),
        [16] = new With(Facet.ClassJob, 6),
        [17] = new With(Facet.ClassJob, 7),
        [18] = new With(Facet.ClassJob, 26),
        [19] = new WithSame(Facet.Race),
        [20] = new OthersDiffer(Facet.Race),
        [21] = new WithSame(Facet.ClassJob),
        [22] = new OthersDiffer(Facet.ClassJob),
        [23] = new AllDistinct(Facet.Race),
        [24] = new AllDistinct(Facet.ClassJob),
        [25] = new AtLeastSame(Facet.Race, 3),
        [26] = new AtLeastSame(Facet.ClassJob, 3),
    };

    public bool Holds(Recruit self, IReadOnlyList<Recruit> team, int missionLevel)
    {
        var others = team.Where(m => !ReferenceEquals(m, self));
        return this switch
        {
            Always => true,
            AtMissionLevel => self.Level >= missionLevel,
            AtLevel at => self.Level >= at.Level,
            With with => others.Any(m => with.Facet.Of(m) == with.Id),
            WithSame same => others.Any(m => same.Facet.Of(m) == same.Facet.Of(self)),
            OthersDiffer differ => others.All(m => differ.Facet.Of(m) != differ.Facet.Of(self)),
            AllDistinct distinct => team.Select(m => distinct.Facet.Of(m)).Distinct().Count() == team.Count,
            AtLeastSame least => team.Count(m => least.Facet.Of(m) == least.Facet.Of(self)) >= least.Count,
            _ => throw new InvalidOperationException($"Unhandled trigger {this}"),
        };
    }
}

/// <summary>A recruit's active chemistry that changes a stat: on the recruit only, or on every member of the team.</summary>
public sealed record Chemistry(Stat Stat, bool WholeTeam, int Percent, Trigger Trigger);

/// <summary>A race or class the mission's affinity (隨機獎勵) names, with its name as the game shows it.</summary>
public sealed record AffinityTarget(Facet Facet, uint Id, string Name);

/// <summary>
/// The mission's affinity, in the order the window lists it. A recruit it covers has their chemistry active whatever
/// its condition, at double the percentage (the doubling is the wiki's, not checked in game).
/// </summary>
public sealed record Affinity(IReadOnlyList<AffinityTarget> Targets)
{
    public static Affinity None { get; } = new([]);

    public bool Covers(Recruit recruit) => Targets.Any(t => t.Facet.Of(recruit) == t.Id);

    public bool Equals(Affinity? other) => other is not null && Targets.SequenceEqual(other.Targets);

    public override int GetHashCode() => Targets.Count;
}

public enum ChemistryState
{
    /// <summary>No chemistry that changes a stat.</summary>
    None,
    Inactive,
    Active,
}

/// <summary>A team member's stats with chemistry counted. <see cref="Percent"/> is the percentage applied, doubled under affinity.</summary>
public sealed record TeamMember(Recruit Recruit, Stats Effective, ChemistryState State, bool ByAffinity, int Percent);

/// <summary>A team's stats with chemistry and affinity counted, per member and summed (the pool not included).</summary>
public sealed record TeamStats(IReadOnlyList<TeamMember> Members, Stats Total)
{
    public IEnumerable<Recruit> Recruits => Members.Select(m => m.Recruit);

    /// <summary>
    /// A chemistry adds floor(stat × percent / 100) of each affected member's own class-and-level stat: its owner's
    /// for a self chemistry, every member's for a whole-team one (the per-member floor of the latter is not checked in game).
    /// </summary>
    public static TeamStats Of(IReadOnlyList<Recruit> team, Mission mission, Affinity affinity)
    {
        var bonus = new int[team.Count, Stats.Count];
        var members = new (ChemistryState State, bool ByAffinity, int Percent)[team.Count];
        for (var i = 0; i < team.Count; i++)
        {
            var recruit = team[i];
            if (recruit.Chemistry is not { } chemistry) continue;

            var byAffinity = affinity.Covers(recruit);
            if (!byAffinity && !chemistry.Trigger.Holds(recruit, team, mission.RequiredLevel))
            {
                members[i] = (ChemistryState.Inactive, false, chemistry.Percent);
                continue;
            }

            var percent = byAffinity ? chemistry.Percent * 2 : chemistry.Percent;
            members[i] = (ChemistryState.Active, byAffinity, percent);
            var stat = (int)chemistry.Stat;
            for (var j = 0; j < team.Count; j++)
            {
                if (chemistry.WholeTeam || j == i) bonus[j, stat] += team[j].Stats[stat] * percent / 100;
            }
        }

        var result = new TeamMember[team.Count];
        var total = Stats.Zero;
        for (var i = 0; i < team.Count; i++)
        {
            var effective = team[i].Stats + new Stats(bonus[i, 0], bonus[i, 1], bonus[i, 2]);
            result[i] = new TeamMember(team[i], effective, members[i].State, members[i].ByAffinity, members[i].Percent);
            total += effective;
        }

        return new TeamStats(result, total);
    }
}
