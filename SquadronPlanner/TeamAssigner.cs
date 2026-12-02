using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace SquadronPlanner;

/// <summary>Where a one-click assignment stands. <see cref="Team"/> is the recruits it was started for.</summary>
internal abstract record Assignment
{
    private Assignment()
    {
    }

    public sealed record Idle : Assignment;

    public sealed record OpeningList(IReadOnlyList<string> Team, long Deadline) : Assignment;

    public sealed record Toggling(IReadOnlyList<string> Team, int Row, string Name, bool Select, long Deadline, int Toggles) : Assignment;

    public sealed record Done(IReadOnlyList<string> Team) : Assignment;

    public sealed record Failed(IReadOnlyList<string> Team, string Reason) : Assignment;

    public bool Running => this is OpeningList or Toggling;

    public IReadOnlyList<string> TeamOrEmpty => this switch
    {
        OpeningList o => o.Team,
        Toggling t => t.Team,
        Done d => d.Team,
        Failed f => f.Team,
        _ => [],
    };
}

/// <summary>
/// Picks a plan's four recruits in the game's squadron member list, one click per framework update, and never presses
/// the mission window's deploy button. Every <c>FireCallback</c> of the plugin is here. The callback values come from
/// LlamaLibrary's RemoteWindows/GcArmyMemberList.cs and Erisen8974's snd_scripts/squadron.lua on the global client:
/// <c>GcArmyExpedition</c> 13 opens the list, <c>GcArmyMemberList</c> (11, row) toggles a row.
/// </summary>
internal sealed unsafe class TeamAssigner(GameReader reader, IPluginLog log)
{
    private const int OpenListCallback = 13, ToggleCallback = 11;
    private const long StepTimeoutMs = 3000;

    // Eight rows each at most once off and once on.
    private const int MaxToggles = 16;

    public Assignment State { get; private set; } = new Assignment.Idle();

    // Loaded rather than visible: the member list may cover or hide the mission window while it is open.
    public bool MissionWindowOpen => reader.Loaded(GameReader.AddonName);

    public void Start(IReadOnlyList<string> team)
    {
        if (State.Running) return;

        if (reader.ReadMemberList() is { } list)
        {
            Next(team, list, 0);
            return;
        }

        var mission = reader.Ready(GameReader.AddonName);
        if (mission == null)
        {
            State = new Assignment.Failed(team, "任務視窗沒有打開。");
            return;
        }

        Fire(mission, OpenListCallback);
        State = new Assignment.OpeningList(team, Environment.TickCount64 + StepTimeoutMs);
    }

    public void Cancel(string reason)
    {
        if (State.Running) State = new Assignment.Failed(State.TeamOrEmpty, reason);
    }

    /// <summary>Advances at most one step; called on every framework update.</summary>
    public void Tick()
    {
        if (!State.Running) return;
        if (!MissionWindowOpen)
        {
            Cancel("任務視窗已關閉，已停止編入。");
            return;
        }

        var now = Environment.TickCount64;
        var list = reader.ReadMemberList();
        switch (State)
        {
            case Assignment.OpeningList opening:
                if (list is not null) Next(opening.Team, list, 0);
                else if (now > opening.Deadline) State = new Assignment.Failed(opening.Team, "沒有打開小隊成員名單。請在任務視窗手動打開名單後再按一次。");
                break;

            case Assignment.Toggling toggling:
                if (list?.Rows.FirstOrDefault(r => r.Index == toggling.Row) is { } row && row.Selected == toggling.Select) Next(toggling.Team, list, toggling.Toggles);
                else if (now > toggling.Deadline)
                    State = new Assignment.Failed(toggling.Team, $"{(toggling.Select ? "勾選" : "取消")}「{toggling.Name}」後名單沒有變化，已停止編入。");
                break;
        }
    }

    private void Next(IReadOnlyList<string> team, MemberList list, int toggles)
    {
        var missing = team.Where(name => list.Rows.All(r => r.Name != name)).ToList();
        if (missing.Count > 0)
        {
            State = new Assignment.Failed(team, $"小隊成員名單裡找不到：{string.Join("、", missing)}。{(toggles == 0 ? "沒有變更任何勾選。" : "")}");
            return;
        }

        // Unwanted rows first, so the list never holds more than four picks on the way.
        var clicks = list.Rows.Where(r => r.Selected && !team.Contains(r.Name)).Select(r => (Row: r, Select: false))
            .Concat(list.Rows.Where(r => !r.Selected && team.Contains(r.Name)).Select(r => (Row: r, Select: true)))
            .ToList();
        if (clicks.Count == 0)
        {
            State = new Assignment.Done(team);
            return;
        }

        var (row, select) = clicks[0];

        var addon = reader.Ready(GameReader.MemberListName);
        if (addon == null || toggles >= MaxToggles)
        {
            State = new Assignment.Failed(team, "小隊成員名單沒有回應，已停止編入。");
            return;
        }

        Fire(addon, ToggleCallback, row.Index);
        State = new Assignment.Toggling(team, row.Index, row.Name, select, Environment.TickCount64 + StepTimeoutMs, toggles + 1);
    }

    private void Fire(AtkUnitBase* addon, params int[] values)
    {
        var atk = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            atk[i].Type = ValueType.Int;
            atk[i].Int = values[i];
        }

        log.Debug($"FireCallback {addon->NameString} ({string.Join(", ", values)})");
        addon->FireCallback((uint)values.Length, atk, true);
    }
}
