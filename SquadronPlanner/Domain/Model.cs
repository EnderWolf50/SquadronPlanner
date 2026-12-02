using System;
using System.Collections.Generic;
using System.Linq;

namespace SquadronPlanner.Domain;

/// <summary>A physical / mental / tactical triple: recruit attributes, a training pool, a requirement or a per-stat percentage.</summary>
public readonly record struct Stats(int Physical, int Mental, int Tactical)
{
    public const int Count = 3;

    public static Stats Zero => default;

    public int Sum => Physical + Mental + Tactical;

    public int this[int index] => index switch
    {
        0 => Physical,
        1 => Mental,
        2 => Tactical,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    public static Stats operator +(Stats a, Stats b) => new(a.Physical + b.Physical, a.Mental + b.Mental, a.Tactical + b.Tactical);

    public static Stats operator -(Stats a, Stats b) => new(a.Physical - b.Physical, a.Mental - b.Mental, a.Tactical - b.Tactical);

    public override string ToString() => $"{Physical}/{Mental}/{Tactical}";
}

public readonly record struct Met(bool Physical, bool Mental, bool Tactical)
{
    public static Met Of(Stats total, Stats required) =>
        new(total.Physical >= required.Physical, total.Mental >= required.Mental, total.Tactical >= required.Tactical);

    public bool this[int index] => index switch
    {
        0 => Physical,
        1 => Mental,
        2 => Tactical,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    public bool All => Physical && Mental && Tactical;
}

/// <summary>A recruit. <see cref="Stats"/> come from class and level alone; <see cref="TeamStats.Of"/> adds chemistry.</summary>
public sealed record Recruit(string Name, uint Race, uint ClassJobId, string ClassJobName, int Level, Stats Stats, Chemistry? Chemistry, bool Busy)
{
    public const int MaxLevel = 60;
}

/// <summary>One of a mission's six weekly requirement variants, with the success each met stat grants.</summary>
public sealed record Requirement(Stats Required, Stats PercentMet, int PercentAllMet);

public sealed record Mission(
    uint RowId,
    string Name,
    uint TypeId,
    string TypeName,
    int RequiredLevel,
    int PercentBase,
    IReadOnlyList<Requirement> Variants)
{
    public int SuccessPercent(Requirement variant, Met met)
    {
        var percent = PercentBase + (met.All ? variant.PercentAllMet : 0);
        for (var i = 0; i < Stats.Count; i++)
        {
            if (met[i]) percent += variant.PercentMet[i];
        }

        return Math.Min(100, percent);
    }

    public int? FindVariant(Stats shown)
    {
        for (var i = 0; i < Variants.Count; i++)
        {
            if (Variants[i].Required == shown) return i;
        }

        return null;
    }

    /// <summary>
    /// Picks the mission the game shows. Each candidate is a read of the selected mission that may be wrong,
    /// so the requirement numbers shown in the window decide: the first candidate with a variant equal to them wins.
    /// </summary>
    public static (Mission? Mission, int? Variant) Identify(IEnumerable<Mission> candidates, Stats? shown)
    {
        Mission? first = null;
        foreach (var mission in candidates)
        {
            first ??= mission;
            if (shown is { } numbers && mission.FindVariant(numbers) is { } variant) return (mission, variant);
        }

        if (first is not null && first.Variants.Select(v => v.Required).Distinct().Count() == 1) return (first, 0);
        return (first, null);
    }
}

public sealed record Regimen(uint RowId, string Name, Stats Gain);

/// <summary>Compared by value, so a re-read of unchanged barracks does not trigger a new solve.</summary>
public sealed record Squadron(IReadOnlyList<Recruit> Recruits, Stats Pool, int Cap)
{
    public bool Equals(Squadron? other) =>
        other is not null && (ReferenceEquals(this, other) || (Pool == other.Pool && Cap == other.Cap && Recruits.SequenceEqual(other.Recruits)));

    public override int GetHashCode() => HashCode.Combine(Pool, Cap, Recruits.Count);
}

public sealed record Plan(
    TeamStats Team,
    Stats TargetPool,
    IReadOnlyList<Regimen> Training,
    Stats Totals,
    Stats Required,
    Met Met,
    int SuccessPercent,
    int Slack)
{
    /// <summary>How far the totals fall short, summed over the unmet stats. Zero when all three are met.</summary>
    public int Shortfall => ShortfallOf(Totals, Required);

    public static int ShortfallOf(Stats totals, Stats required)
    {
        var sum = 0;
        for (var i = 0; i < Stats.Count; i++) sum += Math.Max(0, required[i] - totals[i]);
        return sum;
    }

    public int TrainingCount => Training.Count;

    public int RecruitsBelowMaxLevel => Team.Recruits.Count(r => r.Level < Recruit.MaxLevel);

    public int TotalLevel => Team.Recruits.Sum(r => r.Level);
}
