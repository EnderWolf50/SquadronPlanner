using System.Collections.Generic;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text.ReadOnly;
using SquadronPlanner.Domain;

namespace SquadronPlanner;

/// <summary>What one look at the game gave. Any part can be missing; the window falls back to pickers for those.</summary>
internal readonly record struct Reading(Squadron? Squadron, Mission? Mission, int? Variant, Stats? Shown);

/// <summary>Turns raw game memory into domain values. Every pointer and count is checked here and nowhere else.</summary>
internal sealed unsafe class GameReader(SheetData sheets, IGameGui gameGui, IPluginLog log)
{
    public const string AddonName = "GcArmyExpedition";

    // Not named in ClientStructs: Squadronista reads the selected GcArmyExpedition row id here (Utils.SelectedMission).
    private const int SelectedMissionOffset = 6536;

    // The required-attributes block of the mission window and the P/M/T components inside it, by Squadronista's
    // TryReadRequiredAttributesFromUld: root NodeList[16], then the components with NodeId 2, 4 and 6.
    private const int RequirementContainerIndex = 16;
    private const uint PhysicalNodeId = 2, MentalNodeId = 4, TacticalNodeId = 6;

    private const int MaxRequirement = 9999;

    public Reading Read(AtkUnitBase* addon)
    {
        var shown = ReadShownRequirement(addon);
        var (mission, variant) = Mission.Identify(MissionCandidates(), shown);
        return new Reading(ReadSquadron(), mission, variant, shown);
    }

    public AtkUnitBase* OpenAddon()
    {
        var addon = gameGui.GetAddonByName(AddonName);
        return addon.IsNull ? null : (AtkUnitBase*)addon.Address;
    }

    private Squadron? ReadSquadron()
    {
        var manager = GcArmyManager.Instance();
        if (manager == null || manager->Data == null) return null;

        var data = manager->Data;
        if (sheets.Cap(data->Progress) is not { } cap) return null;

        var recruits = new List<Recruit>();
        foreach (ref readonly var member in data->Members)
        {
            if (member.ENpcResidentId == 0) continue;
            var busy = (member.Flags & (GcArmyMemberFlag.OnSquadronMission | GcArmyMemberFlag.InTraining)) != 0;
            recruits.Add(sheets.ToRecruit(member.ENpcResidentId, member.Race, member.ClassJob, member.Level, null, busy));
        }

        return new Squadron(recruits, new Stats(data->BonusPhysical, data->BonusMental, data->BonusTactical), cap);
    }

    private List<Mission> MissionCandidates()
    {
        var candidates = new List<Mission>();
        if (ReadOffsetRow() is int row and > 0 && sheets.Mission((uint)row) is { } byOffset) candidates.Add(byOffset);
        if (ReadListedName() is { Length: > 0 } name) candidates.AddRange(sheets.MissionsNamed(name));
        return candidates;
    }

    private static GcArmyExpeditionData* ExpeditionData()
    {
        var agent = AgentGcArmyExpedition.Instance();
        return agent == null || !agent->IsAgentActive() ? null : agent->ExpeditionData;
    }

    private static int? ReadOffsetRow()
    {
        var data = ExpeditionData();
        return data == null ? null : *(int*)((byte*)data + SelectedMissionOffset);
    }

    private static string? ReadListedName()
    {
        var data = ExpeditionData();
        if (data == null) return null;

        var row = AgentGcArmyExpedition.Instance()->SelectedRow;
        if (row < 0 || row >= data->NumEntries || row >= data->MissionInfo.Length) return null;
        return Text(ref data->MissionInfo[row].Name);
    }

    private static Stats? ReadShownRequirement(AtkUnitBase* addon)
    {
        if (addon == null || !addon->IsVisible) return null;

        ref var root = ref addon->UldManager;
        if (root.NodeList == null || root.NodeListCount <= RequirementContainerIndex) return null;

        var container = Component(root.NodeList[RequirementContainerIndex]);
        if (container == null) return null;

        int? Shown(uint nodeId) => FirstNumber(Component(FindNode(ref container->UldManager, nodeId)));
        return Shown(PhysicalNodeId) is { } p && Shown(MentalNodeId) is { } m && Shown(TacticalNodeId) is { } t ? new Stats(p, m, t) : null;
    }

    private static AtkResNode* FindNode(ref AtkUldManager uld, uint nodeId)
    {
        if (uld.NodeList == null) return null;
        for (var i = 0; i < uld.NodeListCount; i++)
        {
            var node = uld.NodeList[i];
            if (node != null && node->NodeId == nodeId) return node;
        }

        return null;
    }

    private static AtkComponentBase* Component(AtkResNode* node) =>
        node == null || (ushort)node->Type < 1000 ? null : ((AtkComponentNode*)node)->Component;

    private static int? FirstNumber(AtkComponentBase* component)
    {
        if (component == null || component->UldManager.NodeList == null) return null;

        ref var uld = ref component->UldManager;
        for (var i = 0; i < uld.NodeListCount; i++)
        {
            var node = uld.NodeList[i];
            if (node == null || node->Type != NodeType.Text) continue;
            if (ParseNumber(Text(ref ((AtkTextNode*)node)->NodeText)) is { } value) return value;
        }

        return null;
    }

    private static int? ParseNumber(string text)
    {
        var value = 0;
        var digits = 0;
        foreach (var c in text)
        {
            var digit = c is >= '0' and <= '9' ? c - '0' : c is >= '０' and <= '９' ? c - '０' : -1;
            if (digit < 0) continue;
            value = value * 10 + digit;
            if (++digits > 4) return null;
        }

        return digits > 0 && value <= MaxRequirement ? value : null;
    }

    private static string Text(ref Utf8String text) => new ReadOnlySeStringSpan(text.AsSpan()).ExtractText();

    public void LogDebug()
    {
        var data = ExpeditionData();
        if (data == null)
        {
            log.Info("[debug] AgentGcArmyExpedition is inactive or has no ExpeditionData");
        }
        else
        {
            var agent = AgentGcArmyExpedition.Instance();
            log.Info($"[debug] SelectedTab={agent->SelectedTab} SelectedRow={agent->SelectedRow} NumEntries={data->NumEntries} int@{SelectedMissionOffset}={ReadOffsetRow()} listed name '{ReadListedName()}'");
        }

        var addon = gameGui.GetAddonByName(AddonName);
        var reading = Read(OpenAddon());
        log.Info($"[debug] shown requirement {reading.Shown?.ToString() ?? "unread"}; identified row {reading.Mission?.RowId} '{reading.Mission?.Name}' variant {reading.Variant}");
        log.Info($"[debug] squadron {(reading.Squadron is { } s ? $"pool {s.Pool} cap {s.Cap}, {s.Recruits.Count} recruits" : "unread")}");
        if (reading.Squadron is { } squadron)
        {
            foreach (var r in squadron.Recruits) log.Info($"[debug]   {r.Name} {r.ClassJobName} lv{r.Level} {r.Stats}{(r.Busy ? " busy" : "")}");
        }

        if (addon.IsNull)
        {
            log.Info($"[debug] {AddonName} is not open");
            return;
        }

        var index = 0;
        foreach (var value in addon.AtkValues) log.Info($"[debug] AtkValue[{index++}] {value.ValueType} {value.GetValue()}");

        var unit = (AtkUnitBase*)addon.Address;
        LogTextNodes(ref unit->UldManager, "root", 0);
    }

    private void LogTextNodes(ref AtkUldManager uld, string path, int depth)
    {
        if (uld.NodeList == null || depth > 3) return;
        for (var i = 0; i < uld.NodeListCount; i++)
        {
            var node = uld.NodeList[i];
            if (node == null) continue;

            var here = $"{path}[{i}]#{node->NodeId}";
            if (node->Type == NodeType.Text && Text(ref ((AtkTextNode*)node)->NodeText) is { Length: > 0 } text) log.Info($"[debug] {here} '{text}'");
            var component = Component(node);
            if (component != null) LogTextNodes(ref component->UldManager, here, depth + 1);
        }
    }
}
