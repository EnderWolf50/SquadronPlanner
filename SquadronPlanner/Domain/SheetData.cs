using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace SquadronPlanner.Domain;

/// <summary>The squadron sheets turned into domain values once, in the client's own language.</summary>
public sealed class SheetData
{
    private readonly Dictionary<uint, Mission> missionsById;
    private readonly Dictionary<uint, (string Name, Stats[] ByLevel)> classes;
    private readonly Dictionary<uint, int> capByProgress;
    private readonly Dictionary<uint, StatTrait> statTraits;
    private readonly ExcelSheet<ENpcResident> residents;
    private readonly Dictionary<uint, string> residentNames = [];

    /// <summary>
    /// The <c>GcArmyExpeditionTrait</c> rows that change a stat: 1-3 the recruit's own physical, mental, tactical,
    /// 4-6 the whole team's. Every other row (EXP, chemistry acquisition, loot) changes no stat.
    /// </summary>
    private static readonly (uint Row, Stat Stat, bool WholeTeam)[] StatTraitRows =
    [
        (1, Stat.Physical, false), (2, Stat.Mental, false), (3, Stat.Tactical, false),
        (4, Stat.Physical, true), (5, Stat.Mental, true), (6, Stat.Tactical, true),
    ];

    /// <summary>
    /// The twelve recruits with a unique outfit, as <c>ENpcResident</c> rows: the "Unique Outfit" column of
    /// consolegameswiki's "Squadron Recruits". <c>tools/SolverCheck</c> checks them against the <c>GcArmyMember</c> rows
    /// that carry a non-zero value.
    /// </summary>
    public static readonly IReadOnlySet<uint> UniqueOutfitResidents = new HashSet<uint>
    {
        1016932, 1016933, 1016942, 1016943, 1016952, 1016953, 1016962, 1016963, 1016972, 1016973, 1016982, 1016983,
    };

    /// <summary>A stat trait's percentage and trigger rate per chemistry tier 0..4 (columns Unknown1-5 and Unknown6-10).</summary>
    private sealed record StatTrait(Stat Stat, bool WholeTeam, int[] Percent, int[] Rate);

    private SheetData(
        IReadOnlyList<Mission> missions,
        IReadOnlyList<Regimen> regimens,
        Dictionary<uint, (string, Stats[])> classes,
        Dictionary<uint, int> capByProgress,
        Dictionary<uint, StatTrait> statTraits,
        IReadOnlyList<AffinityTarget> affinityTargets,
        ExcelSheet<ENpcResident> residents)
    {
        Missions = missions;
        Regimens = regimens;
        missionsById = missions.ToDictionary(m => m.RowId);
        this.classes = classes;
        this.capByProgress = capByProgress;
        this.statTraits = statTraits;
        AffinityTargets = affinityTargets;
        this.residents = residents;
        UniqueOutfitNames = UniqueOutfitResidents
            .Select(id => residents.GetRowOrDefault(id)?.Singular.ExtractText() ?? string.Empty)
            .Where(name => name.Length > 0)
            .ToHashSet();
    }

    public const int ChemistryTiers = 5;

    public IReadOnlyList<Mission> Missions { get; }

    /// <summary>The six stat regimens; 綜合訓練, which changes no stat, is left out.</summary>
    public IReadOnlyList<Regimen> Regimens { get; }

    public IEnumerable<uint> ClassJobIds => classes.Keys;

    /// <summary>Every race and class a mission affinity can name (<c>GcArmyExpeditionMemberBonus</c>), with its name in the client's language.</summary>
    public IReadOnlyList<AffinityTarget> AffinityTargets { get; }

    /// <summary>The unique-outfit recruits' names in the client's language, as the game's windows show them.</summary>
    public IReadOnlySet<string> UniqueOutfitNames { get; }

    public static SheetData Load(ExcelModule excel)
    {
        var missions = excel.GetSheet<GcArmyExpedition>()
            .Where(row => !row.Name.IsEmpty)
            .Select(row => new Mission(
                row.RowId,
                row.Name.ExtractText(),
                row.GcArmyExpeditionType.RowId,
                row.GcArmyExpeditionType.ValueNullable?.Name.ExtractText() ?? string.Empty,
                row.RequiredLevel,
                row.PercentBase,
                row.ExpeditionParams.Select(p => new Requirement(
                    new Stats(p.RequiredPhysical, p.RequiredMental, p.RequiredTactical),
                    new Stats(p.PercentPhysicalMet, p.PercentMentalMet, p.PercentTacticalMet),
                    p.PercentAllMet)).ToArray()))
            .ToArray();

        var regimens = excel.GetSheet<GcArmyTraining>()
            .Select(row => new Regimen(row.RowId, row.Name.ExtractText(), new Stats(row.PhysicalBonus, row.MentalBonus, row.TacticalBonus)))
            .Where(r => r.Gain != Stats.Zero)
            .ToArray();

        var classes = new Dictionary<uint, (string, Stats[])>();
        foreach (var row in excel.GetSheet<GcArmyMemberGrow>())
        {
            if (row.ClassJob.RowId == 0) continue;

            // The schema's MemberParams stops one short: index L is level L up to 59, and level 60 sits in Unknown1-3.
            var byLevel = new Stats[Recruit.MaxLevel + 1];
            var parameters = row.MemberParams;
            for (var level = 1; level <= Recruit.MaxLevel; level++)
            {
                byLevel[level] = level < parameters.Count
                    ? new Stats(parameters[level].Physical, parameters[level].Mental, parameters[level].Tactical)
                    : level == parameters.Count ? new Stats(row.Unknown1, row.Unknown2, row.Unknown3) : Stats.Zero;
            }

            classes[row.ClassJob.RowId] = (row.ClassJob.ValueNullable?.Name.ExtractText() ?? string.Empty, byLevel);
        }

        var caps = excel.GetSheet<GcArmyProgress>().ToDictionary(row => row.RowId, row => (int)row.Unknown1);

        var traitSheet = excel.GetSheet<GcArmyExpeditionTrait>();
        var statTraits = new Dictionary<uint, StatTrait>();
        foreach (var (rowId, stat, wholeTeam) in StatTraitRows)
        {
            if (traitSheet.GetRowOrDefault(rowId) is not { } t) continue;
            statTraits[rowId] = new StatTrait(stat, wholeTeam,
                [t.Unknown1, t.Unknown2, t.Unknown3, t.Unknown4, t.Unknown5],
                [t.Unknown6, t.Unknown7, t.Unknown8, t.Unknown9, t.Unknown10]);
        }

        var affinityTargets = new List<AffinityTarget>();
        foreach (var row in excel.GetSheet<GcArmyExpeditionMemberBonus>())
        {
            if (row.Race.RowId != 0 && row.Race.ValueNullable is { } race)
                affinityTargets.Add(new AffinityTarget(Facet.Race, race.RowId, race.Masculine.ExtractText()));
            else if (row.ClassJob.RowId != 0 && row.ClassJob.ValueNullable is { } classJob)
                affinityTargets.Add(new AffinityTarget(Facet.ClassJob, classJob.RowId, classJob.Name.ExtractText()));
        }

        return new SheetData(missions, regimens, classes, caps, statTraits, affinityTargets, excel.GetSheet<ENpcResident>());
    }

    public static bool HasUniqueOutfit(uint residentId) => UniqueOutfitResidents.Contains(residentId);

    public Mission? Mission(uint rowId) => missionsById.GetValueOrDefault(rowId);

    public IEnumerable<Mission> MissionsNamed(string name) => Missions.Where(m => m.Name == name);

    public int? Cap(uint progress) => capByProgress.TryGetValue(progress, out var cap) ? cap : null;

    public Stats? MemberStats(uint classJobId, int level) =>
        level is >= 1 and <= Recruit.MaxLevel && classes.TryGetValue(classJobId, out var grow) ? grow.ByLevel[level] : null;

    public string ClassJobName(uint classJobId) => classes.TryGetValue(classJobId, out var grow) ? grow.Name : $"#{classJobId}";

    /// <summary>A recruit from raw game values. An unknown class or level counts as zero stats, which only understates the team.</summary>
    public Recruit ToRecruit(uint residentId, uint race, uint classJobId, int level, Chemistry? chemistry, bool busy) =>
        new(ResidentName(residentId), race, classJobId, ClassJobName(classJobId), level, MemberStats(classJobId, level) ?? Stats.Zero, chemistry, busy);

    /// <summary>
    /// A recruit's active chemistry from its <c>GcArmyExpeditionTrait</c> row, <c>GcArmyExpeditionTraitCond</c> row and
    /// 0-based tier. Null when it changes no stat, or when the tier, the condition or a trigger rate below 100% would make
    /// the bonus uncertain: counting nothing never overstates the team.
    /// </summary>
    public Chemistry? Chemistry(uint traitRow, uint condRow, int tier)
    {
        if (!statTraits.TryGetValue(traitRow, out var trait) || tier is < 0 or >= ChemistryTiers) return null;
        if (!Trigger.ByCondRow.TryGetValue(condRow, out var trigger) || trait.Rate[tier] < 100 || trait.Percent[tier] <= 0) return null;
        return new Chemistry(trait.Stat, trait.WholeTeam, trait.Percent[tier], trigger);
    }

    /// <summary>The race or class a mission affinity names by this text, if any.</summary>
    public AffinityTarget? AffinityTarget(string name) => AffinityTargets.FirstOrDefault(t => t.Name == name);

    public string ResidentName(uint residentId)
    {
        if (residentNames.TryGetValue(residentId, out var name)) return name;
        name = residents.GetRowOrDefault(residentId)?.Singular.ExtractText() is { Length: > 0 } singular ? singular : $"#{residentId}";
        residentNames[residentId] = name;
        return name;
    }
}
