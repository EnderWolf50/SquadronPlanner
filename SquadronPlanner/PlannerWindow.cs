using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using SquadronPlanner.Domain;

namespace SquadronPlanner;

internal sealed class PlannerWindow : Window
{
    private const int ShownPlans = 4;

    private readonly SheetData sheets;
    private readonly StatIcons icons;
    private readonly IPluginLog log;
    private readonly TeamAssigner assigner;

    private Squadron? squadron;
    private Reading reading;
    private Mission? mission;
    private uint? lastGameMissionId;

    // A week's requirement per mission, read from the game or picked by hand, so a later failed read keeps it.
    private readonly Dictionary<uint, int> variants = [];

    private (Squadron, Mission, Requirement, Affinity)? solvedFor;
    private IReadOnlyList<Plan> plans = [];

    // Teams whose computed totals differed from the game's 目前戰力, logged once each.
    private readonly HashSet<string> loggedMismatches = [];

    private (Vector2 Position, Vector2 Size)? gameWindow;
    private Vector2 drawnSize;

    public PlannerWindow(SheetData sheets, StatIcons icons, IPluginLog log, TeamAssigner assigner) : base("冒險者小隊計算機###SquadronPlanner")
    {
        this.sheets = sheets;
        this.icons = icons;
        this.log = log;
        this.assigner = assigner;
        Size = new Vector2(540, 600);
        drawnSize = Size.Value * ImGuiHelpers.GlobalScale;
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(380, 240) };
    }

    public void Observe(Reading next)
    {
        reading = next;
        if (next.Squadron is not null) squadron = next.Squadron;
        if (next.Mission is not { } seen) return;

        if (seen.RowId != lastGameMissionId)
        {
            lastGameMissionId = seen.RowId;
            mission = seen;
        }

        if (next.Variant is { } variant) variants[seen.RowId] = variant;
    }

    /// <summary>Keeps the window beside the game's mission window, given in game coordinates (relative to the main viewport); null frees it.</summary>
    public void Follow((Vector2 Position, Vector2 Size)? next) => gameWindow = next;

    public override void PreDraw()
    {
        if (gameWindow is not { } game)
        {
            Position = null;
            return;
        }

        var viewport = ImGuiHelpers.MainViewport;
        var right = viewport.Pos + game.Position + new Vector2(game.Size.X, 0);
        Position = right.X + drawnSize.X <= viewport.Pos.X + viewport.Size.X
            ? right
            : viewport.Pos + game.Position - new Vector2(drawnSize.X, 0);
        PositionCondition = ImGuiCond.Always;
    }

    public override void Draw()
    {
        drawnSize = ImGui.GetWindowSize();
        if (squadron is null)
        {
            ImGui.TextWrapped("請在軍營打開小隊任務視窗。");
            return;
        }

        DrawMissionPicker();
        if (mission is null)
        {
            ImGui.TextWrapped("請選擇任務");
            return;
        }

        var requirement = DrawRequirement(mission);
        var affinity = DrawAffinity(mission);
        ImGui.Text("小隊訓練值：");
        ImGui.SameLine(0, 0);
        DrawStats(squadron.Pool);
        ImGui.SameLine(0, 0);
        ImGui.Text($"（上限 {squadron.Cap}）");
        ImGui.Separator();

        if (requirement is not null) DrawPlans(squadron, mission, requirement, affinity);
        DrawGameCheck(squadron, mission, affinity);

        if (ImGui.CollapsingHeader("小隊成員")) DrawRoster(squadron);
    }

    private void DrawMissionPicker()
    {
        ImGui.SetNextItemWidth(-1);
        using var combo = ImRaii.Combo("##mission", mission is null ? "選擇任務" : $"{mission.Name}（Lv{mission.RequiredLevel} {mission.TypeName}）");
        if (!combo) return;

        foreach (var group in sheets.Missions.GroupBy(m => (m.TypeId, m.TypeName)).OrderBy(g => g.Key.TypeId))
        {
            ImGui.TextDisabled(group.Key.TypeName);
            foreach (var m in group)
            {
                if (ImGui.Selectable($"  Lv{m.RequiredLevel} {m.Name}##{m.RowId}", m == mission)) mission = m;
            }
        }
    }

    private Requirement? DrawRequirement(Mission current)
    {
        var index = variants.TryGetValue(current.RowId, out var known) ? known : (int?)null;
        var readNow = reading.Mission == current && reading.Variant is not null;

        if (readNow && index is { } read)
        {
            ImGui.Text("本週需求：");
            ImGui.SameLine(0, 0);
            DrawStats(current.Variants[read].Required);
        }
        else
        {
            ImGui.Text("本週需求：");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            using var combo = ImRaii.Combo("##variant", index is { } picked ? Format(current.Variants[picked].Required) : "選擇遊戲顯示的數值");
            if (combo)
            {
                foreach (var (variant, i) in current.Variants.Select((v, i) => (v, i)).DistinctBy(x => x.v.Required))
                {
                    if (ImGui.Selectable($"{Format(variant.Required)}##{i}", i == index)) variants[current.RowId] = i;
                }
            }
        }

        if (reading.Mission == current && reading.Shown is { } shown && current.FindVariant(shown) is null)
        {
            ImGui.TextColored(ImGuiColors.DalamudOrange, $"遊戲顯示 {Format(shown)}，與任務資料不符");
        }

        return variants.TryGetValue(current.RowId, out var chosen) ? current.Variants[chosen] : null;
    }

    /// <summary>The affinity the game shows for this mission; none for a mission picked by hand, which never overstates the team.</summary>
    private Affinity DrawAffinity(Mission current)
    {
        if (reading.Mission != current || reading.Affinity is not { } affinity) return Affinity.None;

        ImGui.Text($"隨機獎勵：{(affinity.Targets.Count == 0 ? "無" : string.Join("、", affinity.Targets.Select(t => t.Name)))}");
        return affinity;
    }

    private void DrawPlans(Squadron current, Mission currentMission, Requirement requirement, Affinity affinity)
    {
        var key = (current, currentMission, requirement, affinity);
        if (solvedFor != key)
        {
            plans = Solver.Solve(current, currentMission, requirement, sheets.Regimens, affinity);
            solvedFor = key;
        }

        if (plans.Count == 0)
        {
            var ready = current.Recruits.Count(r => !r.Busy);
            ImGui.TextColored(ImGuiColors.DalamudRed, ready < Solver.TeamSize
                ? $"可出擊成員不足 {Solver.TeamSize} 人（目前 {ready} 人）"
                : $"沒有可出擊成員達到 Lv{currentMission.RequiredLevel}");
            ImGui.Separator();
            return;
        }

        if (plans[0].SuccessPercent < 100) ImGui.TextColored(ImGuiColors.DalamudOrange, $"當前任務成功率最高 {plans[0].SuccessPercent}%");

        using (var tabs = ImRaii.TabBar("##plans"))
        {
            if (tabs)
            {
                foreach (var (plan, i) in plans.Take(ShownPlans).Select((p, i) => (p, i)))
                {
                    using var tab = ImRaii.TabItem($"{plan.SuccessPercent}%・{TrainingSummary(plan)}###plan{i}");
                    if (tab) DrawPlan(plan, requirement, $"plan{i}");
                }
            }
        }

        ImGui.Separator();
    }

    private void DrawPlan(Plan plan, Requirement requirement, string id)
    {
        DrawAssign(plan, id);

        using (var table = ImRaii.Table($"##team{id}", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit))
        {
            if (table)
            {
                SetupColumns(["出擊成員", "職業", "等級"], ["吉兆"]);

                foreach (var member in plan.Team.Members)
                {
                    Row(member.Recruit.Name, member.Recruit.ClassJobName, member.Recruit.Level.ToString(), member.Effective);
                    ImGui.TableNextColumn();
                    DrawChemistry(member);
                }

                Row("成員合計", "", "", plan.Team.Total);
                Row(plan.TrainingCount > 0 ? "訓練後訓練值" : "訓練值", "", "", plan.TargetPool);

                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.Text("總計");
                ImGui.TableNextColumn();
                ImGui.TableNextColumn();
                for (var i = 0; i < Stats.Count; i++)
                {
                    ImGui.TableNextColumn();
                    var shortfall = requirement.Required[i] - plan.Totals[i];
                    ImGui.TextColored(plan.Met[i] ? ImGuiColors.HealerGreen : ImGuiColors.DalamudRed, shortfall > 0 ? $"{plan.Totals[i]} (-{shortfall})" : plan.Totals[i].ToString());
                }

                Row("需求", "", "", requirement.Required);
            }
        }

        if (plan.TrainingCount == 0) return;
        ImGui.Text("訓練順序：");
        for (var i = 0; i < plan.Training.Count; i++) ImGui.BulletText($"{i + 1}. {plan.Training[i].Name}");
    }

    /// <summary>The one-click button that picks this plan's recruits in the game's member list, and how that went.</summary>
    private void DrawAssign(Plan plan, string id)
    {
        var team = plan.Team.Recruits.Select(r => r.Name).ToList();
        var state = assigner.State;
        var mine = state.TeamOrEmpty.SequenceEqual(team);
        var reason = state.Running ? (mine ? null : "編入中") : !assigner.MissionWindowOpen ? "未開任務視窗" : null;

        using (ImRaii.Disabled(state.Running || reason is not null))
        {
            if (ImGui.Button($"一鍵編入遊戲##{id}")) assigner.Start(team);
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("在成員名單勾選這四人");
        if (reason is not null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(reason);
        }

        if (!mine) return;
        ImGui.PushTextWrapPos();
        switch (state)
        {
            case Assignment.OpeningList:
                ImGui.Text("打開名單…");
                break;
            case Assignment.Toggling toggling:
                ImGui.Text($"{(toggling.Select ? "勾選" : "取消")} {toggling.Name}…");
                break;
            case Assignment.Failed failed:
                ImGui.TextColored(ImGuiColors.DalamudOrange, failed.Reason);
                break;
        }

        ImGui.PopTextWrapPos();
    }

    private static void DrawChemistry(TeamMember member)
    {
        if (member.Recruit.Chemistry is not { } chemistry) return;

        var text = ChemistryText(chemistry, member.Percent) + (member.ByAffinity ? "（隨機獎勵）" : "");
        var active = member.State == ChemistryState.Active;
        ImGui.TextColored(active ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey, text);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(active ? "已計入" : "條件未達成");
    }

    private static string ChemistryText(Chemistry chemistry, int percent) =>
        $"{(chemistry.WholeTeam ? "全員" : "")}{StatIcons.Names[(int)chemistry.Stat]}＋{percent}%";

    /// <summary>
    /// While the game's member list has four recruits picked, their totals as computed here next to the window's
    /// 目前戰力, so a wrong chemistry or affinity reading shows at once.
    /// </summary>
    private void DrawGameCheck(Squadron current, Mission currentMission, Affinity affinity)
    {
        if (reading.Mission != currentMission || reading.List is not { } list || reading.CurrentTotals is not { } shown) return;

        var picked = list.Selected.ToList();
        if (picked.Count != Solver.TeamSize) return;

        var team = picked.Select(row => current.Recruits.FirstOrDefault(r => r.Name == row.Name)).ToList();
        if (team.Any(r => r is null)) return;

        var totals = TeamStats.Of(team!, currentMission, affinity).Total + current.Pool;
        ImGui.PushTextWrapPos();
        if (totals == shown)
        {
            ImGui.TextColored(ImGuiColors.HealerGreen, $"目前戰力 {totals} 與計算相符");
        }
        else
        {
            ImGui.TextColored(ImGuiColors.DalamudOrange, $"目前戰力 {shown}，計算 {totals}，不符");
            var names = string.Join("、", picked.Select(r => r.Name));
            if (loggedMismatches.Add($"{names} {totals} {shown}"))
                log.Warning($"Computed totals {totals} differ from the game's 目前戰力 {shown} for {names} (pool {current.Pool}, affinity [{string.Join(", ", affinity.Targets.Select(t => t.Name))}])");
        }

        ImGui.PopTextWrapPos();
        ImGui.Separator();
    }

    private static void Row(string name, string classJob, string level, Stats stats)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.Text(name);
        ImGui.TableNextColumn();
        ImGui.Text(classJob);
        ImGui.TableNextColumn();
        ImGui.Text(level);
        for (var i = 0; i < Stats.Count; i++)
        {
            ImGui.TableNextColumn();
            ImGui.Text(stats[i].ToString());
        }
    }

    private void DrawRoster(Squadron current)
    {
        using var table = ImRaii.Table("##roster", 8, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit);
        if (!table) return;

        SetupColumns(["小隊成員", "職業", "等級"], ["吉兆", "狀態"]);

        foreach (var recruit in current.Recruits)
        {
            Row(recruit.Name, recruit.ClassJobName, recruit.Level.ToString(), recruit.Stats);
            ImGui.TableNextColumn();
            if (recruit.Chemistry is { } chemistry) ImGui.Text(ChemistryText(chemistry, chemistry.Percent));
            ImGui.TableNextColumn();
            if (recruit.Busy) ImGui.TextColored(ImGuiColors.DalamudGrey, "忙碌");
            else ImGui.Text("可出擊");
        }
    }

    /// <summary>Sets up the text columns around the three stat columns and draws a header row with the stat icons.</summary>
    private void SetupColumns(string[] leading, string[] trailing)
    {
        for (var i = 0; i < leading.Length; i++) ImGui.TableSetupColumn(leading[i], i == 0 ? ImGuiTableColumnFlags.WidthStretch : ImGuiTableColumnFlags.None);
        foreach (var name in StatIcons.Names) ImGui.TableSetupColumn(name);
        foreach (var name in trailing) ImGui.TableSetupColumn(name);

        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        foreach (var name in leading)
        {
            ImGui.TableNextColumn();
            ImGui.TableHeader(name);
        }

        for (var i = 0; i < Stats.Count; i++)
        {
            ImGui.TableNextColumn();
            var cell = ImGui.GetCursorPos();
            ImGui.TableHeader($"##{StatIcons.Names[i]}");
            ImGui.SetCursorPos(cell);
            icons.Draw(i);
        }

        foreach (var name in trailing)
        {
            ImGui.TableNextColumn();
            ImGui.TableHeader(name);
        }
    }

    private void DrawStats(Stats stats)
    {
        for (var i = 0; i < Stats.Count; i++)
        {
            if (i > 0) ImGui.SameLine();
            icons.Draw(i);
            ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
            ImGui.Text(stats[i].ToString());
        }
    }

    private static string TrainingSummary(Plan plan) => plan.TrainingCount == 0 ? "免訓練" : $"訓練 {plan.TrainingCount} 次";

    private static string Format(Stats stats) => $"{StatIcons.Names[0]} {stats.Physical}　{StatIcons.Names[1]} {stats.Mental}　{StatIcons.Names[2]} {stats.Tactical}";
}
