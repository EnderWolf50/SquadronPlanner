using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lumina;
using Lumina.Data;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using SquadronPlanner.Domain;

// Dalamud's Lumina.dll carries assembly version 0.0.0.0, which Lumina.Excel's reference does not bind to on its own.
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var file = Path.Combine(AppContext.BaseDirectory, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(file) ? Assembly.LoadFrom(file) : null;
};
Console.OutputEncoding = System.Text.Encoding.UTF8;
return Checks.Run(args);

internal static class Checks
{
    private const int Cap400 = 400;
    private const int BruteDepth = 6;
    private static int failures;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(string[] args)
    {
        var sqpack = args.FirstOrDefault() ?? LocalSqpack();
        if (sqpack is null || !Directory.Exists(sqpack))
        {
            Console.Error.WriteLine("Pass the client's game\\sqpack folder as the first argument, or put {\"sqpack\": \"...\"} in .local/solvercheck.json at the repository root.");
            return 2;
        }

        var gameData = new GameData(sqpack, new LuminaOptions { PanicOnSheetChecksumMismatch = false, DefaultExcelLanguage = Language.TraditionalChinese });
        var sheets = SheetData.Load(gameData.Excel);
        Console.WriteLine($"sqpack: {sqpack}");

        MemberGrow(sheets);
        Sheets(sheets);
        Timing(sheets);
        Graph(sheets);
        Filling(sheets);
        Success(sheets);
        ChemistrySheets(sheets, gameData.Excel);
        UniqueOutfits(sheets, gameData.Excel);
        Screenshot(sheets);
        Triggers(sheets);
        AffinityRule(sheets);
        Ranking(sheets);
        EndToEnd(sheets);

        Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    private static void MemberGrow(SheetData sheets)
    {
        const uint marauder = 3;
        Check("MemberGrow: MRD level 1 = 60/12/24", sheets.MemberStats(marauder, 1) == new Stats(60, 12, 24), $"got {sheets.MemberStats(marauder, 1)}");
        Check("MemberGrow: MRD level 60 = 130/31/53", sheets.MemberStats(marauder, 60) == new Stats(130, 31, 53), $"got {sheets.MemberStats(marauder, 60)}");

        var classes = sheets.ClassJobIds.ToList();
        var broken = new List<string>();
        foreach (var cj in classes)
        {
            for (var level = 1; level <= Recruit.MaxLevel; level++)
            {
                var stats = sheets.MemberStats(cj, level);
                var previous = level > 1 ? sheets.MemberStats(cj, level - 1) : null;
                if (stats is not { } s || s.Sum == 0 || (previous is { } p && (s.Physical < p.Physical || s.Mental < p.Mental || s.Tactical < p.Tactical)))
                    broken.Add($"{sheets.ClassJobName(cj)} lv{level}={stats}");
            }
        }

        Check("MemberGrow: 9 classes, each with levels 1..60 present and non-decreasing", classes.Count == 9 && broken.Count == 0,
            $"{classes.Count} classes: {string.Join(", ", classes.Select(sheets.ClassJobName))}{(broken.Count > 0 ? "; broken " + string.Join(", ", broken.Take(5)) : "")}");
        Check("MemberGrow: out-of-range level has no stats", sheets.MemberStats(marauder, 0) is null && sheets.MemberStats(marauder, 61) is null);
    }

    private static void Sheets(SheetData sheets)
    {
        Check("GcArmyExpedition: 34 named missions", sheets.Missions.Count == 34, $"got {sheets.Missions.Count}");
        var voidsent = sheets.Mission(7)!;
        Check("GcArmyExpedition: row 7 variant 0 = 225/205/230, level 20", voidsent.Variants[0].Required == new Stats(225, 205, 230) && voidsent.RequiredLevel == 20,
            $"{voidsent.Name} {voidsent.Variants[0].Required} lv{voidsent.RequiredLevel}");

        var gains = sheets.Regimens.Select(r => (r.RowId, r.Gain)).ToArray();
        (uint, Stats)[] expected =
        [
            (1, new(40, 0, 0)), (2, new(0, 40, 0)), (3, new(0, 0, 40)),
            (4, new(20, 20, 0)), (5, new(20, 0, 20)), (6, new(0, 20, 20)),
        ];
        Check("GcArmyTraining: rows 1-6 with their gains, 綜合訓練 left out", gains.SequenceEqual(expected),
            string.Join(", ", sheets.Regimens.Select(r => $"{r.RowId} {r.Name} {r.Gain}")));

        Check("GcArmyProgress: caps 120/200/280/400 at progress 0/8/12/15, 400 at 19",
            sheets.Cap(0) == 120 && sheets.Cap(8) == 200 && sheets.Cap(12) == 280 && sheets.Cap(15) == 400 && sheets.Cap(19) == 400);

        var strongest = sheets.ClassJobIds.Max(cj => sheets.MemberStats(cj, Recruit.MaxLevel)!.Value.Sum);
        var beyondReach = sheets.Missions.Where(m => m.Variants.All(v => v.Required.Sum > 4 * strongest + Cap400)).Select(m => m.RowId).ToList();
        Check("GcArmyExpedition: only the nine level-50 Priority missions (rows 25-33) need more than four level-60 recruits and a full 400 pool, so they need chemistry for 100%",
            beyondReach.SequenceEqual(Enumerable.Range(25, 9).Select(i => (uint)i)), $"strongest level-60 class sum {strongest}, rows {string.Join(",", beyondReach)}");

        var escort = sheets.Mission(5)!;
        Check("FindVariant: row 5 showing 305/210/130 is variant 2", escort.FindVariant(new Stats(305, 210, 130)) == 2);
        Check("FindVariant: numbers of no variant match nothing", escort.FindVariant(new Stats(1, 2, 3)) is null);

        var wrong = sheets.Mission(6)!;
        Check("Identify: the shown numbers pick the candidate they belong to",
            Mission.Identify([wrong, escort], new Stats(210, 125, 310)) == (escort, 0));
        Check("Identify: unreadable numbers keep the first candidate, variant unknown",
            Mission.Identify([escort, wrong], null) == (escort, null));
        Check("Identify: a mission with one requirement needs no numbers",
            Mission.Identify([voidsent], null) == (voidsent, 0));
    }

    private static void Graph(SheetData sheets)
    {
        var start = new Stats(140, 140, 120);
        var graph = TrainingGraph.Build(start, Cap400, sheets.Regimens);
        var nodes = graph.Nodes;

        Check("Graph: the start pool is the first node, at distance 0", nodes[0].Pool == start && nodes[0].Distance == 0);
        var invalid = nodes.Where(n => n.Pool.Physical is < 0 or > Cap400 || n.Pool.Mental is < 0 or > Cap400 || n.Pool.Tactical is < 0 or > Cap400 || n.Pool.Sum != Cap400).ToList();
        Check("Graph: every node stays in [0, 400] and sums to the cap", invalid.Count == 0, $"{nodes.Count} nodes, {invalid.Count} invalid");
        Check("Graph: at most 231 pools at cap 400", nodes.Count <= 231, $"{nodes.Count}");

        var oneStep = nodes.FirstOrDefault(n => n.Pool == new Stats(180, 120, 100));
        Check("Graph: one 基礎訓練：體能 from 140/140/120 gives 180/120/100 at distance 1",
            oneStep is { Distance: 1 } && oneStep.Path[0].RowId == 1, $"{oneStep?.Distance} via {string.Join(",", oneStep?.Path.Select(r => r.Name) ?? [])}");

        var badReplay = nodes.Where(n => Replay(start, n.Path, Cap400) != n.Pool).ToList();
        Check("Graph: every node's path replays from the start to its pool", badReplay.Count == 0, $"{badReplay.Count} mismatches");

        var brute = BruteForce(start, Cap400, sheets.Regimens);
        var mismatched = brute.Where(kv => nodes.FirstOrDefault(n => n.Pool == kv.Key)?.Distance != kv.Value).ToList();
        var missing = nodes.Where(n => n.Distance <= BruteDepth && !brute.ContainsKey(n.Pool)).ToList();
        Check($"Graph: distances equal the brute-force minimum over every sequence up to {BruteDepth} trainings",
            mismatched.Count == 0 && missing.Count == 0, $"{brute.Count} pools within {BruteDepth}, {mismatched.Count} distance mismatches, {missing.Count} missing");

        var physical = sheets.Regimens.Single(r => r.RowId == 1).Gain;
        var tactical = sheets.Regimens.Single(r => r.RowId == 3).Gain;
        var physicalMental = sheets.Regimens.Single(r => r.RowId == 4).Gain;
        var mentalTactical = sheets.Regimens.Single(r => r.RowId == 6).Gain;
        Check("Apply: at the cap a single regimen costs the other two 20 each", TrainingGraph.Apply(new Stats(360, 40, 0), tactical, Cap400) == new Stats(340, 20, 40));
        Check("Apply: a combo regimen costs the third stat 40", TrainingGraph.Apply(new Stats(200, 200, 0), mentalTactical, Cap400) == new Stats(160, 220, 20));
        Check("Apply: shortfall, mental 0 so physical +40 costs tactical 40", TrainingGraph.Apply(new Stats(360, 0, 40), physical, Cap400) == new Stats(400, 0, 0),
            $"got {TrainingGraph.Apply(new Stats(360, 0, 40), physical, Cap400)}");
        Check("Apply: a combo the third stat cannot pay is refused", TrainingGraph.Apply(new Stats(360, 20, 20), physicalMental, Cap400) is null);
        Check("Apply: a stat already at the cap cannot rise", TrainingGraph.Apply(new Stats(400, 0, 0), physical, Cap400) is null);
    }

    private static void Filling(SheetData sheets)
    {
        var physical = sheets.Regimens.Single(r => r.RowId == 1).Gain;
        var mentalTactical = sheets.Regimens.Single(r => r.RowId == 6).Gain;
        Check("Filling: 80/40/40 under cap 200 after 基礎訓練：體能 is 120/40/40, nothing lost", TrainingGraph.Apply(new Stats(80, 40, 40), physical, 200) == new Stats(120, 40, 40),
            $"got {TrainingGraph.Apply(new Stats(80, 40, 40), physical, 200)}");
        Check("Filling: after a rank-up, 80/80/40 under cap 280 after 基礎訓練：體能 is 120/80/40", TrainingGraph.Apply(new Stats(80, 80, 40), physical, 280) == new Stats(120, 80, 40));
        Check("Filling: a combo that lands exactly on the cap costs nothing", TrainingGraph.Apply(new Stats(120, 40, 0), mentalTactical, 200) == new Stats(120, 60, 20));
        Check("Filling: past the cap from a sum the game never produces (180 of 200), the overflow is paid like at the cap",
            TrainingGraph.Apply(new Stats(100, 40, 40), physical, 200) == new Stats(140, 20, 40), $"got {TrainingGraph.Apply(new Stats(100, 40, 40), physical, 200)}");

        var graph = TrainingGraph.Build(new Stats(80, 80, 40), 280, sheets.Regimens);
        Check("Filling: from 80/80/40 under cap 280 the graph fills to the cap in two trainings and never passes it",
            graph.Nodes.All(n => n.Pool.Sum <= 280) && graph.Nodes.Where(n => n.Pool.Sum == 280).Min(n => n.Distance) == 2,
            $"{graph.Nodes.Count} nodes, sums {string.Join(",", graph.Nodes.Select(n => n.Pool.Sum).Distinct().Order())}");
    }

    private static void Success(SheetData sheets)
    {
        var flagged = sheets.Mission(7)!;
        var variant = flagged.Variants[0];
        int Percent(Mission m, Requirement r, Stats totals) => m.SuccessPercent(r, Met.Of(totals, r.Required));

        Check("Success: flagged row 7 gives 0% with two of three met", Percent(flagged, variant, new Stats(225, 205, 229)) == 0);
        Check("Success: flagged row 7 gives 0% with none met", Percent(flagged, variant, new Stats(0, 0, 0)) == 0);
        Check("Success: flagged row 7 gives 100% when 225/205/230 is met exactly", Percent(flagged, variant, new Stats(225, 205, 230)) == 100);

        var normal = sheets.Mission(8)!;
        var nv = normal.Variants[0];
        var r = nv.Required;
        var percents = new[]
        {
            Percent(normal, nv, Stats.Zero),
            Percent(normal, nv, new Stats(r.Physical, 0, 0)),
            Percent(normal, nv, new Stats(r.Physical, r.Mental, 0)),
            Percent(normal, nv, r),
        };
        Check("Success: a normal mission gives 20/40/60/100% for 0/1/2/3 stats met", percents.SequenceEqual([20, 40, 60, 100]), string.Join("/", percents));
        Check("Success: City Patrol (base 100) is 100% with nothing met", Percent(sheets.Mission(1)!, sheets.Mission(1)!.Variants[0], Stats.Zero) == 100);
    }

    private static void ChemistrySheets(SheetData sheets, ExcelModule excel)
    {
        var traits = excel.GetSheet<GcArmyExpeditionTrait>();
        string Row(uint id) => traits.GetRowOrDefault(id) is { } t
            ? $"{id} '{t.Unknown0.ExtractText()}' {t.Unknown1},{t.Unknown2},{t.Unknown3},{t.Unknown4},{t.Unknown5} rate {t.Unknown6},{t.Unknown7},{t.Unknown8},{t.Unknown9},{t.Unknown10}"
            : $"{id} missing";
        int[] Percents(uint row) => Enumerable.Range(0, SheetData.ChemistryTiers).Select(tier => sheets.Chemistry(row, 1, tier)?.Percent ?? -1).ToArray();

        uint[] selfRows = [1, 2, 3];
        uint[] teamRows = [4, 5, 6];
        Check("GcArmyExpeditionTrait: rows 1-3 give their owner physical/mental/tactical 10/10/15/15/20% by tier",
            selfRows.Select((row, i) => sheets.Chemistry(row, 1, 0) is { WholeTeam: false } c && (int)c.Stat == i && Percents(row).SequenceEqual([10, 10, 15, 15, 20])).All(ok => ok),
            string.Join("; ", selfRows.Select(Row)));
        Check("GcArmyExpeditionTrait: rows 4-6 give the whole team physical/mental/tactical 3/3/3/3/5% by tier",
            teamRows.Select((row, i) => sheets.Chemistry(row, 1, 0) is { WholeTeam: true } c && (int)c.Stat == i && Percents(row).SequenceEqual([3, 3, 3, 3, 5])).All(ok => ok),
            string.Join("; ", teamRows.Select(Row)));
        var statless = traits.Where(t => t.RowId > 6).Select(t => t.RowId).ToList();
        Check("GcArmyExpeditionTrait: rows 7 and up change no stat",
            statless.Count > 0 && statless.All(row => Enumerable.Range(0, SheetData.ChemistryTiers).All(tier => sheets.Chemistry(row, 1, tier) is null)),
            $"{statless.Count} rows, {string.Join("; ", statless.Take(3).Select(Row))}");
        Check("Chemistry: a tier outside 0..4 or an unknown condition counts nothing",
            sheets.Chemistry(3, 1, -1) is null && sheets.Chemistry(3, 1, SheetData.ChemistryTiers) is null && sheets.Chemistry(3, 0, 0) is null && sheets.Chemistry(3, 27, 0) is null);

        var conds = excel.GetSheet<GcArmyExpeditionTraitCond>();
        var condRows = conds.Where(c => !c.Unknown0.IsEmpty).Select(c => c.RowId).Order().ToList();
        Check("GcArmyExpeditionTraitCond: the trigger table covers exactly the sheet's rows", condRows.SequenceEqual(Trigger.ByCondRow.Keys.Order()),
            $"sheet rows {string.Join(",", condRows)}");

        var races = excel.GetSheet<Race>();
        var classJobs = excel.GetSheet<ClassJob>();
        var wrong = new List<string>();
        foreach (var (row, trigger) in Trigger.ByCondRow)
        {
            if (trigger is not Trigger.With with) continue;
            var text = conds.GetRow(row).Unknown0.ExtractText();
            var name = with.Facet == Facet.Race ? races.GetRow(with.Id).Masculine.ExtractText() : classJobs.GetRow(with.Id).Name.ExtractText();
            if (name.Length == 0 || !text.Contains(name)) wrong.Add($"{row} '{text}' vs {with.Facet} {with.Id} '{name}'");
        }

        Check("GcArmyExpeditionTraitCond: each race and class row (4-18) names the race or class its trigger checks",
            wrong.Count == 0 && Trigger.ByCondRow.Values.OfType<Trigger.With>().Count() == 15, string.Join("; ", wrong));

        string Cond(uint row) => conds.GetRow(row).Unknown0.ExtractText();
        uint[] fixedRows = [1, 2, 3, 19, 20, 21, 22, 23, 24, 25, 26];
        Check("GcArmyExpeditionTraitCond: rows 1-3 and 19-26 read as the trigger table assumes",
            Cond(1).Contains("執行任務") && Cond(2).Contains("所需等級") && Cond(3).Contains("50") && Cond(19).Contains("同種族") && Cond(20).Contains("種族不同")
            && Cond(21).Contains("同職業") && Cond(22).Contains("職業不同") && Cond(23).Contains("種族均不相同") && Cond(24).Contains("職業均不相同")
            && Cond(25).Contains("同種族者有3人以上") && Cond(26).Contains("同職業者有3人以上"),
            string.Join("; ", fixedRows.Select(r => $"{r} {Cond(r)}")));

        var targets = sheets.AffinityTargets.Select(t => (t.Facet, t.Id)).ToArray();
        (Facet, uint)[] expectedTargets =
        [
            (Facet.Race, 1), (Facet.Race, 2), (Facet.Race, 3), (Facet.Race, 4), (Facet.Race, 5), (Facet.Race, 6),
            (Facet.ClassJob, 1), (Facet.ClassJob, 2), (Facet.ClassJob, 3), (Facet.ClassJob, 4), (Facet.ClassJob, 5),
            (Facet.ClassJob, 6), (Facet.ClassJob, 7), (Facet.ClassJob, 26), (Facet.ClassJob, 29),
        ];
        Check("GcArmyExpeditionMemberBonus: affinity can name races 1-6 and the nine squadron classes", targets.SequenceEqual(expectedTargets),
            string.Join(", ", sheets.AffinityTargets.Select(t => $"{t.Facet} {t.Id} {t.Name}")));
        Check("Affinity: 精靈族, 格鬥士 and 貓魅族 resolve to race 2, class 2 and race 4",
            sheets.AffinityTarget("精靈族") is { Facet: Facet.Race, Id: 2 } && sheets.AffinityTarget("格鬥士") is { Facet: Facet.ClassJob, Id: 2 }
            && sheets.AffinityTarget("貓魅族") is { Facet: Facet.Race, Id: 4 } && sheets.AffinityTarget("不存在") is null);
    }

    private static void UniqueOutfits(SheetData sheets, ExcelModule excel)
    {
        // Inferred from the sheets, not documented: GcArmyMember row r is the recruit ENpcResident 1016923 + r.
        const uint residentOffset = 1016923;
        var rows = excel.GetSheet<GcArmyMember>().ToList();
        var flagged = rows.Where(r => r.Unknown1 != 0).ToList();
        Check("GcArmyMember: the rows with a non-zero Unknown1, plus 1016923, are exactly the wiki's twelve unique-outfit recruits",
            flagged.Select(r => r.RowId + residentOffset).Order().SequenceEqual(SheetData.UniqueOutfitResidents.Order()),
            $"{rows.Count} rows; Unknown1 {string.Join(",", flagged.Select(r => $"{r.RowId}={r.Unknown1}"))}");
        Check("UniqueOutfitNames: twelve distinct names from ENpcResident, 多爾芬 and 科爾琪 among them",
            sheets.UniqueOutfitNames.Count == 12 && sheets.UniqueOutfitNames.Contains("多爾芬") && sheets.UniqueOutfitNames.Contains("科爾琪"),
            string.Join("、", sheets.UniqueOutfitNames));
    }

    private static Recruit Member(SheetData sheets, string name, uint race, uint classJob, int level, Chemistry? chemistry = null) =>
        new(name, race, classJob, sheets.ClassJobName(classJob), level, sheets.MemberStats(classJob, level)!.Value, chemistry, false);

    private static uint CondWith(Facet facet, uint id) => Trigger.ByCondRow.Single(kv => kv.Value == new Trigger.With(facet, id)).Key;

    /// <summary>The user's in-game screenshot. Races are not in it, so each is picked outside the mission's affinity.</summary>
    private static void Screenshot(SheetData sheets)
    {
        const uint archer = 5, conjurer = 6, marauder = 3, arcanist = 26;
        Recruit[] team =
        [
            Member(sheets, "納納索米", 3, archer, 60, sheets.Chemistry(3, CondWith(Facet.ClassJob, marauder), 2)),
            Member(sheets, "塞西莉", 1, conjurer, 60, sheets.Chemistry(9, 3, 0)),
            Member(sheets, "哈斯塔爾烏雅", 5, marauder, 60, sheets.Chemistry(3, CondWith(Facet.ClassJob, conjurer), 0)),
            Member(sheets, "索菲娜", 1, arcanist, 60, null),
        ];
        var affinity = new Affinity(new[] { "精靈族", "格鬥士", "貓魅族" }.Select(n => sheets.AffinityTarget(n)!).ToList());
        var stats = TeamStats.Of(team, sheets.Mission(16)!, affinity);
        var pool = new Stats(140, 120, 140);

        Check("Screenshot: base stats 51/31/132, 31/142/41, 130/31/53, 31/108/75",
            team.Select(r => r.Stats).SequenceEqual([new Stats(51, 31, 132), new Stats(31, 142, 41), new Stats(130, 31, 53), new Stats(31, 108, 75)]),
            string.Join(", ", team.Select(r => r.Stats)));
        Check("Screenshot: the archer shows 51/31/151 and the marauder 130/31/58 with their chemistry",
            stats.Members[0].Effective == new Stats(51, 31, 151) && stats.Members[2].Effective == new Stats(130, 31, 58)
            && stats.Members[0].State == ChemistryState.Active && stats.Members[2].State == ChemistryState.Active && stats.Members[1].State == ChemistryState.None,
            string.Join(", ", stats.Members.Select(m => $"{m.Effective} {m.State}")));
        Check("Screenshot: the team with pool 140/120/140 totals the game's 目前戰力 383/432/465", stats.Total + pool == new Stats(383, 432, 465), $"got {stats.Total + pool}");
    }

    private static void Triggers(SheetData sheets)
    {
        var mission = sheets.Mission(25)!;
        bool Holds(Trigger trigger, Recruit self, params Recruit[] others) => trigger.Holds(self, [self, .. others], mission.RequiredLevel);

        var hyur = Member(sheets, "人", 1, 1, 60);
        var elezenMarauder = Member(sheets, "精", 2, 3, 60);
        var elezenArcher = Member(sheets, "精2", 2, 5, 60);
        var elezenLancer = Member(sheets, "精3", 2, 4, 60);
        var lalaMarauder = Member(sheets, "拉", 3, 3, 60);
        var roe = Member(sheets, "魯", 5, 6, 60);
        var young = Member(sheets, "幼", 1, 1, 49);

        Check("Trigger 執行任務: always", Holds(new Trigger.Always(), young, hyur, roe, lalaMarauder));
        Check($"Trigger 達到分隊任務所需等級: level {mission.RequiredLevel} holds, below it does not",
            Holds(new Trigger.AtMissionLevel(), hyur, roe) && !Holds(new Trigger.AtMissionLevel(), young, roe));
        Check("Trigger 等級達到50以上: 60 holds, 49 does not", Holds(new Trigger.AtLevel(50), hyur) && !Holds(new Trigger.AtLevel(50), young));
        Check("Trigger 與斧術士同行: another marauder holds, a marauder alone does not",
            Holds(new Trigger.With(Facet.ClassJob, 3), hyur, elezenMarauder) && !Holds(new Trigger.With(Facet.ClassJob, 3), elezenMarauder, hyur, roe, young));
        Check("Trigger 與精靈族同行: another Elezen holds, none does not",
            Holds(new Trigger.With(Facet.Race, 2), hyur, elezenMarauder) && !Holds(new Trigger.With(Facet.Race, 2), elezenMarauder, hyur, roe));
        Check("Trigger 與自己同種族人同行: another of my race holds, only me does not",
            Holds(new Trigger.WithSame(Facet.Race), elezenMarauder, elezenArcher, roe) && !Holds(new Trigger.WithSame(Facet.Race), elezenMarauder, hyur, roe, lalaMarauder));
        Check("Trigger 與自己同職業人同行: another of my class holds, only me does not",
            Holds(new Trigger.WithSame(Facet.ClassJob), elezenMarauder, lalaMarauder) && !Holds(new Trigger.WithSame(Facet.ClassJob), elezenMarauder, hyur, roe, elezenArcher));
        Check("Trigger 同行者與自己的種族不同: every other member must differ from me",
            Holds(new Trigger.OthersDiffer(Facet.Race), hyur, elezenMarauder, elezenArcher, roe) && !Holds(new Trigger.OthersDiffer(Facet.Race), hyur, elezenMarauder, young, roe));
        Check("Trigger 同行者與自己的職業不同: every other member must differ from me",
            Holds(new Trigger.OthersDiffer(Facet.ClassJob), elezenMarauder, hyur, roe, elezenArcher) && !Holds(new Trigger.OthersDiffer(Facet.ClassJob), elezenMarauder, hyur, roe, lalaMarauder));
        Check("Trigger 同行者的種族均不相同: all four distinct, a pair elsewhere in the team breaks it",
            Holds(new Trigger.AllDistinct(Facet.Race), hyur, elezenMarauder, lalaMarauder, roe) && !Holds(new Trigger.AllDistinct(Facet.Race), hyur, elezenMarauder, elezenArcher, roe));
        Check("Trigger 同行者的職業均不相同: all four distinct, a pair elsewhere in the team breaks it",
            Holds(new Trigger.AllDistinct(Facet.ClassJob), hyur, elezenMarauder, elezenArcher, roe) && !Holds(new Trigger.AllDistinct(Facet.ClassJob), hyur, elezenMarauder, lalaMarauder, roe));
        Check("Trigger 同種族者有3人以上: me and two others hold, me and one other do not",
            Holds(new Trigger.AtLeastSame(Facet.Race, 3), elezenMarauder, elezenArcher, elezenLancer, hyur) && !Holds(new Trigger.AtLeastSame(Facet.Race, 3), elezenMarauder, elezenArcher, hyur, roe));
        Check("Trigger 同職業者有3人以上: me and two others hold, me and one other do not",
            Holds(new Trigger.AtLeastSame(Facet.ClassJob, 3), elezenMarauder, lalaMarauder, Member(sheets, "斧", 1, 3, 60), hyur)
            && !Holds(new Trigger.AtLeastSame(Facet.ClassJob, 3), elezenMarauder, lalaMarauder, hyur, roe));

        var leader = Member(sheets, "隊長", 1, 3, 60, sheets.Chemistry(4, 1, 4));
        Recruit[] team = [leader, roe, elezenArcher, hyur];
        var stats = TeamStats.Of(team, mission, Affinity.None);
        var expected = team.Select(r => r.Stats with { Physical = r.Stats.Physical + r.Stats.Physical * 5 / 100 }).ToArray();
        Check("TeamStats: a whole-team physical +5% adds floor(physical × 5%) to each member",
            stats.Members.Select(m => m.Effective).SequenceEqual(expected) && stats.Total == expected.Aggregate(Stats.Zero, (s, x) => s + x),
            string.Join(", ", stats.Members.Select(m => m.Effective)));

        var unmet = Member(sheets, "未成", 1, 5, 60, sheets.Chemistry(3, CondWith(Facet.ClassJob, 3), 2));
        var inactive = TeamStats.Of([unmet, hyur, roe, elezenArcher], mission, Affinity.None).Members[0];
        Check("TeamStats: an unmet condition leaves the stats as they are and marks the chemistry inactive",
            inactive.Effective == unmet.Stats && inactive.State == ChemistryState.Inactive, $"{inactive.Effective} {inactive.State}");
    }

    private static void AffinityRule(SheetData sheets)
    {
        var mission = sheets.Mission(16)!;
        var archer = Member(sheets, "弓", 3, 5, 60, sheets.Chemistry(3, CondWith(Facet.ClassJob, 3), 2));
        Recruit[] team = [archer, Member(sheets, "人", 1, 1, 60), Member(sheets, "魯", 5, 6, 60), Member(sheets, "精", 2, 4, 60)];

        var byClass = new Affinity([sheets.AffinityTarget(sheets.ClassJobName(5))!]);
        var covered = TeamStats.Of(team, mission, byClass).Members[0];
        Check("Affinity: a member it covers has an unmet chemistry active at double the percentage (132 + floor(132 × 30%) = 171)",
            covered.State == ChemistryState.Active && covered.ByAffinity && covered.Percent == 30 && covered.Effective.Tactical == 171,
            $"{covered.Effective} {covered.State} {covered.Percent}%");

        var elezen = new Affinity([sheets.AffinityTarget("精靈族")!]);
        var notCovered = TeamStats.Of(team, mission, elezen).Members;
        Check("Affinity: it covers only its own races and classes, and gives no chemistry to a member without one",
            notCovered[0].State == ChemistryState.Inactive && notCovered[0].Effective == archer.Stats && notCovered[3].State == ChemistryState.None && notCovered[3].Effective == team[3].Stats);
        Check("Affinity: equal by targets, so a re-read does not trigger a new solve", new Affinity([sheets.AffinityTarget("精靈族")!]) == elezen && elezen != Affinity.None);
    }

    private static void Ranking(SheetData sheets)
    {
        var team = TeamStats.Of(SyntheticRecruits(sheets).Take(4).ToList(), sheets.Mission(16)!, Affinity.None);
        var required = new Stats(400, 400, 400);
        var regimen = sheets.Regimens[0];
        Plan Make(int trainings, Stats totals) =>
            new(team, Stats.Zero, Enumerable.Repeat(regimen, trainings).ToList(), totals, required, Met.Of(totals, required), 60, (totals - required).Sum);

        var fewerTrainings = Make(1, new Stats(400, 400, 300));
        var smallerShortfall = Make(3, new Stats(400, 400, 390));
        Check("Rank: at equal success, fewer trainings beat a smaller shortfall", Solver.Rank(fewerTrainings, smallerShortfall) < 0 && Solver.Rank(smallerShortfall, fewerTrainings) > 0,
            $"shortfalls {fewerTrainings.Shortfall} and {smallerShortfall.Shortfall}");
        Check("Rank: at equal trainings, the smaller shortfall leads", Solver.Rank(Make(2, new Stats(400, 400, 390)), Make(2, new Stats(400, 400, 300))) < 0);

        var recruits = SyntheticRecruits(sheets);
        Plan With(IReadOnlyList<Recruit> members) => new(TeamStats.Of(members, sheets.Mission(16)!, Affinity.None), Stats.Zero, [], required, required, Met.Of(required, required), 100, 0);
        var higher = With([recruits[0], recruits[3], recruits[5], recruits[1]]);
        var lower = With([recruits[1], recruits[2], recruits[4], recruits[6]]);
        Check("Rank: otherwise equal, the higher total level leads", Solver.Rank(higher, lower) < 0 && Solver.Rank(lower, higher) > 0,
            $"total levels {higher.TotalLevel} and {lower.TotalLevel}");
    }

    private static List<Recruit> SyntheticRecruits(SheetData sheets) =>
    [
        Make(sheets, "甲", 3, 60, false),
        Make(sheets, "乙", 1, 58, false),
        Make(sheets, "丙", 2, 55, false),
        Make(sheets, "丁", 4, 60, false),
        Make(sheets, "戊", 5, 52, false),
        Make(sheets, "己", 6, 60, false),
        Make(sheets, "庚", 7, 57, false),
        Make(sheets, "辛", 26, 60, true),
    ];

    private static Recruit Make(SheetData sheets, string name, uint classJob, int level, bool busy) =>
        new(name, 1, classJob, sheets.ClassJobName(classJob), level, sheets.MemberStats(classJob, level)!.Value, null, busy);

    private static void EndToEnd(SheetData sheets)
    {
        var recruits = SyntheticRecruits(sheets);
        recruits[0] = recruits[0] with { Chemistry = sheets.Chemistry(3, CondWith(Facet.ClassJob, 6), 4) };
        recruits[4] = recruits[4] with { Race = 2, Chemistry = sheets.Chemistry(1, 1, 2) };
        recruits[5] = recruits[5] with { Chemistry = sheets.Chemistry(5, CondWith(Facet.ClassJob, 1), 0) };
        var affinity = new Affinity([sheets.AffinityTarget("精靈族")!]);
        var squadron = new Squadron(recruits, new Stats(140, 140, 120), Cap400);

        foreach (var (row, label) in new[] { (16u, "full"), (25u, "partial") })
        {
            var mission = sheets.Mission(row)!;
            var requirement = mission.Variants[0];
            var plans = Solver.Solve(squadron, mission, requirement, sheets.Regimens, affinity);
            var best = plans[0];
            Console.WriteLine($"  {label}: row {row} {mission.Name} lv{mission.RequiredLevel} needs {requirement.Required}; best {best.SuccessPercent}% after {best.TrainingCount} trainings, team {string.Join(" ", best.Team.Recruits.Select(t => $"{t.Name}({t.ClassJobName}{t.Level})"))}, pool {squadron.Pool} -> {best.TargetPool} via {string.Join(" > ", best.Training.Select(t => t.Name))}, totals {best.Totals}");

            var team = best.Team.Recruits.ToList();
            var teamStats = TeamStats.Of(team, mission, affinity).Total;
            var valid = team.Count == 4 && team.Distinct().Count() == 4 && team.All(m => !m.Busy)
                && team.Any(m => m.Level >= mission.RequiredLevel) && best.Totals == teamStats + best.TargetPool
                && Replay(squadron.Pool, best.Training, Cap400) == best.TargetPool && best.Met == Met.Of(best.Totals, requirement.Required);
            Check($"EndToEnd ({label}): the plan is four ready recruits whose stats plus the trained pool give its totals", valid);

            var (bruteSuccess, bruteShortfall, bruteCount) = BruteBest(squadron, mission, requirement, sheets.Regimens, affinity);
            Check($"EndToEnd ({label}): best success, training count and shortfall equal the brute force over every team and every sequence up to {BruteDepth}",
                best.SuccessPercent == bruteSuccess && best.Shortfall == bruteShortfall && best.TrainingCount == bruteCount && best.TrainingCount <= BruteDepth,
                $"solver {best.SuccessPercent}%/short {best.Shortfall}/{best.TrainingCount}, brute {bruteSuccess}%/short {bruteShortfall}/{bruteCount}");

            if (label == "full")
            {
                Check("EndToEnd (full): the plan meets all three requirements", best.Met.All && best.SuccessPercent == 100
                    && best.Totals.Physical >= requirement.Required.Physical && best.Totals.Mental >= requirement.Required.Mental && best.Totals.Tactical >= requirement.Required.Tactical);
            }

            Check($"EndToEnd ({label}): one plan per team, ranked", plans.Select(p => string.Join(",", p.Team.Recruits.Select(t => t.Name))).Distinct().Count() == plans.Count
                && plans.Zip(plans.Skip(1)).All(pair => Solver.Rank(pair.First, pair.Second) <= 0), $"{plans.Count} plans");
        }

        var tooHigh = sheets.Mission(25)!;
        var juniors = recruits.Select(r => r with { Level = 45, Stats = sheets.MemberStats(r.ClassJobId, 45)!.Value }).ToList();
        Check("EndToEnd: no plan when no recruit reaches the mission level", Solver.Solve(squadron with { Recruits = juniors }, tooHigh, tooHigh.Variants[0], sheets.Regimens, affinity).Count == 0);
        Check("EndToEnd: no plan with fewer than four ready recruits",
            Solver.Solve(squadron with { Recruits = recruits.Select((r, i) => r with { Busy = i > 2 }).ToList() }, sheets.Mission(16)!, sheets.Mission(16)!.Variants[0], sheets.Regimens, affinity).Count == 0);
    }

    private static void Timing(SheetData sheets)
    {
        var squadron = new Squadron(SyntheticRecruits(sheets).Select(r => r with { Busy = false }).ToList(), new Stats(140, 140, 120), Cap400);
        var mission = sheets.Mission(16)!;
        var requirement = mission.Variants[0];

        var watch = Stopwatch.StartNew();
        Solver.Solve(squadron, mission, requirement, sheets.Regimens, Affinity.None);
        var cold = watch.Elapsed.TotalMilliseconds;

        var warm = new List<double>();
        var collections = GC.CollectionCount(0);
        for (var i = 0; i < 50; i++)
        {
            watch.Restart();
            Solver.Solve(squadron, mission, requirement, sheets.Regimens, Affinity.None);
            warm.Add(watch.Elapsed.TotalMilliseconds);
        }

        warm.Sort();
        Check("Timing: 8 recruits (70 teams) at cap 400, every solve under 100 ms", cold < 100 && warm[^1] < 100,
            $"first call {cold:F1} ms including JIT, warm median {warm[warm.Count / 2]:F2} ms, warm max {warm[^1]:F2} ms over {warm.Count} runs, {GC.CollectionCount(0) - collections} gen0 collections during them");
    }

    private static Stats? Replay(Stats start, IEnumerable<Regimen> path, int cap)
    {
        Stats? pool = start;
        foreach (var regimen in path) pool = pool is { } p ? TrainingGraph.Apply(p, regimen.Gain, cap) : null;
        return pool;
    }

    private static Dictionary<Stats, int> BruteForce(Stats start, int cap, IReadOnlyList<Regimen> regimens)
    {
        var best = new Dictionary<Stats, int>();
        void Walk(Stats pool, int depth)
        {
            if (best.TryGetValue(pool, out var known) && known <= depth) return;
            best[pool] = depth;
            if (depth == BruteDepth) return;
            foreach (var regimen in regimens)
            {
                if (TrainingGraph.Apply(pool, regimen.Gain, cap) is { } next) Walk(next, depth + 1);
            }
        }

        Walk(start, 0);
        return best;
    }

    private static (int Success, int Shortfall, int Count) BruteBest(Squadron squadron, Mission mission, Requirement requirement, IReadOnlyList<Regimen> regimens, Affinity affinity)
    {
        var pools = BruteForce(squadron.Pool, squadron.Cap, regimens);
        var ready = squadron.Recruits.Where(r => !r.Busy).ToArray();
        (int Success, int Shortfall, int Count) best = (-1, int.MaxValue, int.MaxValue);
        for (var a = 0; a < ready.Length; a++)
        for (var b = a + 1; b < ready.Length; b++)
        for (var c = b + 1; c < ready.Length; c++)
        for (var d = c + 1; d < ready.Length; d++)
        {
            Recruit[] team = [ready[a], ready[b], ready[c], ready[d]];
            if (!team.Any(r => r.Level >= mission.RequiredLevel)) continue;
            var stats = TeamStats.Of(team, mission, affinity).Total;
            foreach (var (pool, count) in pools)
            {
                var success = mission.SuccessPercent(requirement, Met.Of(stats + pool, requirement.Required));
                var shortfall = Plan.ShortfallOf(stats + pool, requirement.Required);
                if ((success, -count, -shortfall).CompareTo((best.Success, -best.Count, -best.Shortfall)) > 0) best = (success, shortfall, count);
            }
        }

        return best;
    }

    private static string? LocalSqpack()
    {
        for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, ".local", "solvercheck.json");
            if (File.Exists(file)) return JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("sqpack").GetString();
        }

        return null;
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}{(detail.Length > 0 ? $" ({detail})" : "")}");
        if (!ok) failures++;
    }
}
