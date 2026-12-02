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
    private readonly ExcelSheet<ENpcResident> residents;
    private readonly Dictionary<uint, string> residentNames = [];

    private SheetData(
        IReadOnlyList<Mission> missions,
        IReadOnlyList<Regimen> regimens,
        Dictionary<uint, (string, Stats[])> classes,
        Dictionary<uint, int> capByProgress,
        ExcelSheet<ENpcResident> residents)
    {
        Missions = missions;
        Regimens = regimens;
        missionsById = missions.ToDictionary(m => m.RowId);
        this.classes = classes;
        this.capByProgress = capByProgress;
        this.residents = residents;
    }

    public IReadOnlyList<Mission> Missions { get; }

    /// <summary>The six stat regimens; 綜合訓練, which changes no stat, is left out.</summary>
    public IReadOnlyList<Regimen> Regimens { get; }

    public IEnumerable<uint> ClassJobIds => classes.Keys;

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

        return new SheetData(missions, regimens, classes, caps, excel.GetSheet<ENpcResident>());
    }

    public Mission? Mission(uint rowId) => missionsById.GetValueOrDefault(rowId);

    public IEnumerable<Mission> MissionsNamed(string name) => Missions.Where(m => m.Name == name);

    public int? Cap(uint progress) => capByProgress.TryGetValue(progress, out var cap) ? cap : null;

    public Stats? MemberStats(uint classJobId, int level) =>
        level is >= 1 and <= Recruit.MaxLevel && classes.TryGetValue(classJobId, out var grow) ? grow.ByLevel[level] : null;

    public string ClassJobName(uint classJobId) => classes.TryGetValue(classJobId, out var grow) ? grow.Name : $"#{classJobId}";

    /// <summary>A recruit from raw game values. An unknown class or level counts as zero stats, which only understates the team.</summary>
    public Recruit ToRecruit(uint residentId, uint classJobId, int level, bool busy) =>
        new(ResidentName(residentId), classJobId, ClassJobName(classJobId), level, MemberStats(classJobId, level) ?? Stats.Zero, busy);

    private string ResidentName(uint residentId)
    {
        if (residentNames.TryGetValue(residentId, out var name)) return name;
        name = residents.GetRowOrDefault(residentId)?.Singular.ExtractText() is { Length: > 0 } singular ? singular : $"#{residentId}";
        residentNames[residentId] = name;
        return name;
    }
}
