using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lumina;
using Lumina.Data;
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
        new(name, classJob, sheets.ClassJobName(classJob), level, sheets.MemberStats(classJob, level)!.Value, busy);

    private static void EndToEnd(SheetData sheets)
    {
        var recruits = SyntheticRecruits(sheets);
        var squadron = new Squadron(recruits, new Stats(140, 140, 120), Cap400);

        foreach (var (row, label) in new[] { (16u, "full"), (25u, "partial") })
        {
            var mission = sheets.Mission(row)!;
            var requirement = mission.Variants[0];
            var plans = Solver.Solve(squadron, mission, requirement, sheets.Regimens);
            var best = plans[0];
            Console.WriteLine($"  {label}: row {row} {mission.Name} lv{mission.RequiredLevel} needs {requirement.Required}; best {best.SuccessPercent}% after {best.TrainingCount} trainings, team {string.Join(" ", best.Team.Select(t => $"{t.Name}({t.ClassJobName}{t.Level})"))}, pool {squadron.Pool} -> {best.TargetPool} via {string.Join(" > ", best.Training.Select(t => t.Name))}, totals {best.Totals}");

            var teamStats = best.Team.Aggregate(Stats.Zero, (s, m) => s + sheets.MemberStats(m.ClassJobId, m.Level)!.Value);
            var valid = best.Team.Count == 4 && best.Team.Distinct().Count() == 4 && best.Team.All(m => !m.Busy)
                && best.Team.Any(m => m.Level >= mission.RequiredLevel) && best.Totals == teamStats + best.TargetPool
                && Replay(squadron.Pool, best.Training, Cap400) == best.TargetPool && best.Met == Met.Of(best.Totals, requirement.Required);
            Check($"EndToEnd ({label}): the plan is four ready recruits whose stats plus the trained pool give its totals", valid);

            var (bruteSuccess, bruteShortfall, bruteCount) = BruteBest(squadron, mission, requirement, sheets.Regimens);
            Check($"EndToEnd ({label}): best success, shortfall and training count equal the brute force over every team and every sequence up to {BruteDepth}",
                best.SuccessPercent == bruteSuccess && best.Shortfall == bruteShortfall && best.TrainingCount == bruteCount && best.TrainingCount <= BruteDepth,
                $"solver {best.SuccessPercent}%/short {best.Shortfall}/{best.TrainingCount}, brute {bruteSuccess}%/short {bruteShortfall}/{bruteCount}");

            if (label == "full")
            {
                Check("EndToEnd (full): the plan meets all three requirements", best.Met.All && best.SuccessPercent == 100
                    && best.Totals.Physical >= requirement.Required.Physical && best.Totals.Mental >= requirement.Required.Mental && best.Totals.Tactical >= requirement.Required.Tactical);
            }

            Check($"EndToEnd ({label}): one plan per team, ranked", plans.Select(p => string.Join(",", p.Team.Select(t => t.Name))).Distinct().Count() == plans.Count
                && plans.Zip(plans.Skip(1)).All(pair => Solver.Rank(pair.First, pair.Second) <= 0), $"{plans.Count} plans");
        }

        var tooHigh = sheets.Mission(25)!;
        var juniors = recruits.Select(r => r with { Level = 45, Stats = sheets.MemberStats(r.ClassJobId, 45)!.Value }).ToList();
        Check("EndToEnd: no plan when no recruit reaches the mission level", Solver.Solve(squadron with { Recruits = juniors }, tooHigh, tooHigh.Variants[0], sheets.Regimens).Count == 0);
        Check("EndToEnd: no plan with fewer than four ready recruits",
            Solver.Solve(squadron with { Recruits = recruits.Select((r, i) => r with { Busy = i > 2 }).ToList() }, sheets.Mission(16)!, sheets.Mission(16)!.Variants[0], sheets.Regimens).Count == 0);
    }

    private static void Timing(SheetData sheets)
    {
        var squadron = new Squadron(SyntheticRecruits(sheets).Select(r => r with { Busy = false }).ToList(), new Stats(140, 140, 120), Cap400);
        var mission = sheets.Mission(16)!;
        var requirement = mission.Variants[0];

        var watch = Stopwatch.StartNew();
        Solver.Solve(squadron, mission, requirement, sheets.Regimens);
        var cold = watch.Elapsed.TotalMilliseconds;

        var warm = new List<double>();
        var collections = GC.CollectionCount(0);
        for (var i = 0; i < 50; i++)
        {
            watch.Restart();
            Solver.Solve(squadron, mission, requirement, sheets.Regimens);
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

    private static (int Success, int Shortfall, int Count) BruteBest(Squadron squadron, Mission mission, Requirement requirement, IReadOnlyList<Regimen> regimens)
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
            var stats = team.Aggregate(Stats.Zero, (s, r) => s + r.Stats);
            foreach (var (pool, count) in pools)
            {
                var success = mission.SuccessPercent(requirement, Met.Of(stats + pool, requirement.Required));
                var shortfall = Plan.ShortfallOf(stats + pool, requirement.Required);
                if ((success, -shortfall, -count).CompareTo((best.Success, -best.Shortfall, -best.Count)) > 0) best = (success, shortfall, count);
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
