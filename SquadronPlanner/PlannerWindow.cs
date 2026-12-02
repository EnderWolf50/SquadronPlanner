using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using SquadronPlanner.Domain;

namespace SquadronPlanner;

internal sealed class PlannerWindow : Window
{
    private const int Alternatives = 3;
    private static readonly string[] StatNames = ["體能", "心智", "戰術"];

    private readonly SheetData sheets;

    private Squadron? squadron;
    private Reading reading;
    private Mission? mission;
    private uint? lastGameMissionId;

    // A week's requirement per mission, read from the game or picked by hand, so a later failed read keeps it.
    private readonly Dictionary<uint, int> variants = [];

    private (Squadron, Mission, Requirement)? solvedFor;
    private IReadOnlyList<Plan> plans = [];

    public PlannerWindow(SheetData sheets) : base("冒險者小隊計算機###SquadronPlanner")
    {
        this.sheets = sheets;
        Size = new Vector2(540, 600);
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

    /// <summary>Opens next to the game's mission window; game coordinates are relative to the main viewport.</summary>
    public void OpenBeside(Vector2 gamePosition)
    {
        Position = ImGuiHelpers.MainViewport.Pos + gamePosition;
        PositionCondition = ImGuiCond.Appearing;
        IsOpen = true;
    }

    public override void Draw()
    {
        if (squadron is null)
        {
            ImGui.TextWrapped("還沒有讀到小隊資料。請在遊戲中打開冒險者小隊的任務視窗，這裡會自動讀取小隊成員和任務需求。");
            return;
        }

        DrawMissionPicker();
        if (mission is null)
        {
            ImGui.TextWrapped("請選擇任務。");
            return;
        }

        var requirement = DrawRequirement(mission);
        ImGui.Text($"小隊訓練值：{Format(squadron.Pool)}（上限 {squadron.Cap}）");
        ImGui.Separator();

        if (requirement is not null) DrawPlans(squadron, mission, requirement);

        if (ImGui.CollapsingHeader("小隊成員")) DrawRoster(squadron);
        ImGui.Spacing();
        ImGui.PushTextWrapPos();
        ImGui.TextDisabled("未計入吉兆、任務指定種族或職業的加成，以及訓練期間的升級。這些只會讓實際數值更高，所以照這裡的安排只會更保險。");
        ImGui.PopTextWrapPos();
    }

    private void DrawMissionPicker()
    {
        var fromGame = mission is not null && reading.Mission == mission;
        ImGui.SetNextItemWidth(-1);
        using var combo = ImRaii.Combo("##mission", mission is null ? "選擇任務" : $"{mission.Name}（Lv{mission.RequiredLevel} {mission.TypeName}）{(fromGame ? "（遊戲中選擇的任務）" : "")}");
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
            ImGui.Text($"本週需求：{Format(current.Variants[read].Required)}（從遊戲讀取）");
        }
        else
        {
            ImGui.Text("本週需求：");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            using var combo = ImRaii.Combo("##variant", index is { } picked ? Format(current.Variants[picked].Required) : "請選擇遊戲中顯示的數值");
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
            ImGui.TextColored(ImGuiColors.DalamudOrange, $"遊戲畫面讀到 {Format(shown)}，與這個任務的資料不符，請確認任務和需求。");
        }

        return variants.TryGetValue(current.RowId, out var chosen) ? current.Variants[chosen] : null;
    }

    private void DrawPlans(Squadron current, Mission currentMission, Requirement requirement)
    {
        var key = (current, currentMission, requirement);
        if (solvedFor != key)
        {
            plans = Solver.Solve(current, currentMission, requirement, sheets.Regimens);
            solvedFor = key;
        }

        if (plans.Count == 0)
        {
            var ready = current.Recruits.Count(r => !r.Busy);
            ImGui.TextColored(ImGuiColors.DalamudRed, ready < Solver.TeamSize
                ? $"可出擊的小隊成員只有 {ready} 人，至少要 {Solver.TeamSize} 人（出任務中或訓練中的成員不能出擊）。"
                : $"沒有可出擊的成員達到任務等級 Lv{currentMission.RequiredLevel}，至少要有一人達到。");
            ImGui.Separator();
            return;
        }

        var best = plans[0];
        if (best.SuccessPercent < 100)
        {
            ImGui.PushTextWrapPos();
            ImGui.TextColored(ImGuiColors.DalamudOrange, $"目前的小隊成員怎麼訓練都無法達到 100%，最高成功率 {best.SuccessPercent}%。");
            ImGui.PopTextWrapPos();
        }

        DrawPlan(best, requirement, "best");

        foreach (var (plan, i) in plans.Skip(1).Take(Alternatives).Select((p, i) => (p, i + 1)))
        {
            if (ImGui.CollapsingHeader($"其他安排 {i}：成功率 {plan.SuccessPercent}%，{TrainingSummary(plan)}###alternative{i}")) DrawPlan(plan, requirement, $"alternative{i}");
        }

        ImGui.Separator();
    }

    private static void DrawPlan(Plan plan, Requirement requirement, string id)
    {
        ImGui.TextColored(plan.SuccessPercent >= 100 ? ImGuiColors.HealerGreen : ImGuiColors.DalamudOrange, $"成功率 {plan.SuccessPercent}%");
        ImGui.SameLine(0, 16);
        ImGui.Text(TrainingSummary(plan));

        using (var table = ImRaii.Table($"##team{id}", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit))
        {
            if (table)
            {
                ImGui.TableSetupColumn("出擊成員", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("職業");
                ImGui.TableSetupColumn("等級");
                foreach (var name in StatNames) ImGui.TableSetupColumn(name);
                ImGui.TableHeadersRow();

                foreach (var recruit in plan.Team) Row(recruit.Name, recruit.ClassJobName, recruit.Level.ToString(), recruit.Stats);
                Row("成員合計", "", "", plan.TeamStats);
                Row(plan.TrainingCount > 0 ? "訓練後的小隊訓練值" : "小隊訓練值", "", "", plan.TargetPool);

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

    private static void DrawRoster(Squadron current)
    {
        using var table = ImRaii.Table("##roster", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit);
        if (!table) return;

        ImGui.TableSetupColumn("小隊成員", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("職業");
        ImGui.TableSetupColumn("等級");
        foreach (var name in StatNames) ImGui.TableSetupColumn(name);
        ImGui.TableSetupColumn("狀態");
        ImGui.TableHeadersRow();

        foreach (var recruit in current.Recruits)
        {
            Row(recruit.Name, recruit.ClassJobName, recruit.Level.ToString(), recruit.Stats);
            ImGui.TableNextColumn();
            if (recruit.Busy) ImGui.TextColored(ImGuiColors.DalamudGrey, "出任務或訓練中");
            else ImGui.Text("可出擊");
        }
    }

    private static string TrainingSummary(Plan plan) => plan.TrainingCount == 0 ? "不需要訓練" : $"需要訓練 {plan.TrainingCount} 次";

    private static string Format(Stats stats) => $"體能 {stats.Physical}　心智 {stats.Mental}　戰術 {stats.Tactical}";
}
