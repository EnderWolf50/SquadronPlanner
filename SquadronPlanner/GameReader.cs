using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text.ReadOnly;
using SquadronPlanner.Domain;
using ValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace SquadronPlanner;

/// <summary>
/// What one look at the game gave. Any part can be missing; the window falls back to pickers for those. A missing
/// affinity counts as none, which never overstates the team. <see cref="CurrentTotals"/> is the window's 目前戰力.
/// </summary>
internal readonly record struct Reading(Squadron? Squadron, Mission? Mission, int? Variant, Stats? Shown, Affinity? Affinity, Stats? CurrentTotals, MemberList? List);

/// <summary>One row of the squadron member list (<c>GcArmyMemberList</c>): the recruit's name and whether it is picked for the mission.</summary>
internal readonly record struct MemberListRow(int Index, string Name, bool Selected, int State);

internal sealed record MemberList(IReadOnlyList<MemberListRow> Rows)
{
    public IEnumerable<MemberListRow> Selected => Rows.Where(r => r.Selected);
}

/// <summary>A non-empty text node of an addon: its address, its path of node-list indices and NodeIds from the root, and its text.</summary>
internal readonly record struct TextNode(nint Address, string Path, string Text);

/// <summary>Turns raw game memory into domain values. Every pointer and count is checked here and nowhere else.</summary>
internal sealed unsafe class GameReader(SheetData sheets, IGameGui gameGui, IPluginLog log)
{
    public const string AddonName = "GcArmyExpedition";
    public const string MemberListName = "GcArmyMemberList";

    /// <summary>Every squadron window's addon name starts with this.</summary>
    public const string SquadronAddonPrefix = "GcArmy";

    // List rows sit in item renderer components inside a list component, three levels below the root.
    private const int MaxComponentDepth = 4;

    // Not named in ClientStructs: Squadronista reads the selected GcArmyExpedition row id here (Utils.SelectedMission).
    private const int SelectedMissionOffset = 6536;

    // Unnamed in ClientStructs: the 0-based tier (0..4) of GcArmyMember.ActiveTrait, after ActiveTraitCond at 0x20.
    // From SquadronScribe's probe on the global client.
    private const int ChemistryTierOffset = 0x21;

    // Root nodes of the mission window, from /squadron debug on the Taiwan client: the requirement block and the
    // current team's totals (目前戰力) each hold P/M/T components with NodeId 2, 4 and 6; the affinity (隨機獎勵)
    // names sit in text nodes 27-29.
    private const uint RequirementNodeId = 40, CurrentTotalsNodeId = 43;
    private const uint PhysicalNodeId = 2, MentalNodeId = 4, TacticalNodeId = 6;
    private static readonly uint[] AffinityNodeIds = [27, 28, 29];

    // GcArmyMemberList AtkValues, per LlamaLibrary's RemoteWindows/GcArmyMemberList.cs and Erisen8974's squadron.lua:
    // row i has its state at 5 + 15i (bit 1 set when picked) and its name at 6 + 15i.
    private const int MemberListRows = 8, MemberRowStride = 15, MemberStateIndex = 5, MemberNameIndex = 6, SelectedBit = 2;

    private const int MaxRequirement = 9999;

    private readonly HashSet<(uint, byte)> loggedTiers = [];

    public Reading Read(AtkUnitBase* addon)
    {
        var shown = ReadStats(addon, RequirementNodeId);
        var (mission, variant) = Mission.Identify(MissionCandidates(), shown);
        return new Reading(ReadSquadron(), mission, variant, shown, ReadAffinity(addon), ReadStats(addon, CurrentTotalsNodeId), ReadMemberList());
    }

    /// <summary>Whether the addon of this name exists, visible or not.</summary>
    public bool Loaded(string name) => !gameGui.GetAddonByName(name).IsNull;

    /// <summary>The visible, set-up addon of this name, or null.</summary>
    public AtkUnitBase* Ready(string name)
    {
        var addon = gameGui.GetAddonByName(name);
        if (addon.IsNull) return null;
        var unit = (AtkUnitBase*)addon.Address;
        return unit->IsVisible && unit->IsReady ? unit : null;
    }

    /// <summary>The member list's rows while it is open, or null.</summary>
    public MemberList? ReadMemberList()
    {
        var addon = Ready(MemberListName);
        if (addon == null || addon->AtkValues == null) return null;

        var rows = new List<MemberListRow>();
        for (var i = 0; i < MemberListRows; i++)
        {
            var nameIndex = MemberNameIndex + MemberRowStride * i;
            if (nameIndex >= addon->AtkValuesCount) break;
            if (IntValue(addon->AtkValues[MemberStateIndex + MemberRowStride * i]) is not { } state) continue;
            if (StringValue(addon->AtkValues[nameIndex]) is not { Length: > 0 } name) continue;
            rows.Add(new MemberListRow(i, name, (state & SelectedBit) != 0, state));
        }

        return new MemberList(rows);
    }

    private static int? IntValue(in AtkValue value) => value.Type switch
    {
        ValueType.Int => value.Int,
        ValueType.UInt => (int)value.UInt,
        _ => null,
    };

    private static string? StringValue(in AtkValue value)
    {
        var type = value.Type & ValueType.TypeMask;
        if ((type != ValueType.String && type != ValueType.String8) || !value.String.HasValue) return null;
        return new ReadOnlySeStringSpan(value.String.AsSpan()).ExtractText().Trim();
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
        foreach (var member in data->Members)
        {
            if (member.ENpcResidentId == 0) continue;
            var busy = (member.Flags & (GcArmyMemberFlag.OnSquadronMission | GcArmyMemberFlag.InTraining)) != 0;
            recruits.Add(sheets.ToRecruit(member.ENpcResidentId, member.Race, member.ClassJob, member.Level, ReadChemistry(member), busy));
        }

        return new Squadron(recruits, new Stats(data->BonusPhysical, data->BonusMental, data->BonusTactical), cap);
    }

    private Chemistry? ReadChemistry(GcArmyMember member)
    {
        var tier = ChemistryTier(member);
        if (member.ActiveTrait != 0 && tier >= SheetData.ChemistryTiers && loggedTiers.Add((member.ENpcResidentId, tier)))
            log.Warning($"Recruit {member.ENpcResidentId} has chemistry tier byte {tier}, outside 0..{SheetData.ChemistryTiers - 1}; counting no chemistry for it");
        return sheets.Chemistry(member.ActiveTrait, member.ActiveTraitCond, tier);
    }

    private static byte ChemistryTier(GcArmyMember member) => ((byte*)&member)[ChemistryTierOffset];

    private Affinity? ReadAffinity(AtkUnitBase* addon)
    {
        if (addon == null || !addon->IsVisible) return null;

        var targets = new List<AffinityTarget>();
        foreach (var nodeId in AffinityNodeIds)
        {
            var node = FindNode(ref addon->UldManager, nodeId);
            if (node == null || node->Type != NodeType.Text || !Visible(node)) continue;
            if (sheets.AffinityTarget(Text(ref ((AtkTextNode*)node)->NodeText).Trim()) is { } target) targets.Add(target);
        }

        return new Affinity(targets);
    }

    private static bool Visible(AtkResNode* node)
    {
        for (var depth = 0; node != null && depth < 16; node = node->ParentNode, depth++)
        {
            if (!node->IsVisible()) return false;
        }

        return true;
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

    /// <summary>The physical, mental and tactical numbers of a stats block at the mission window's root.</summary>
    private static Stats? ReadStats(AtkUnitBase* addon, uint containerNodeId)
    {
        if (addon == null || !addon->IsVisible) return null;

        var container = Component(FindNode(ref addon->UldManager, containerNodeId));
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
        LogMembers();
        log.Info($"[debug] affinity {(reading.Affinity is { } a ? $"[{string.Join(", ", a.Targets.Select(t => $"{t.Facet} {t.Id} {t.Name}"))}]" : "unread")}; current totals {reading.CurrentTotals?.ToString() ?? "unread"}");
        if (reading.List is { } list)
        {
            log.Info($"[debug] {MemberListName} open, {list.Rows.Count} rows");
            foreach (var row in list.Rows) log.Info($"[debug]   row {row.Index} '{row.Name}' state {row.State}{(row.Selected ? " selected" : "")}");
        }
        else
        {
            log.Info($"[debug] {MemberListName} is not open");
        }

        LogSquadronAddons();

        if (addon.IsNull)
        {
            log.Info($"[debug] {AddonName} is not open");
            return;
        }

        var index = 0;
        foreach (var value in addon.AtkValues) log.Info($"[debug] AtkValue[{index++}] {value.ValueType} {value.GetValue()}");

    }

    private void LogMembers()
    {
        var manager = GcArmyManager.Instance();
        if (manager == null || manager->Data == null) return;

        var applicant = manager->Data->RecruitMember.ENpcResidentId;
        log.Info($"[debug] RecruitMember resident {applicant} '{(applicant == 0 ? "" : sheets.ResidentName(applicant))}' unique outfit {SheetData.HasUniqueOutfit(applicant)}");

        foreach (var member in manager->Data->Members)
        {
            if (member.ENpcResidentId == 0) continue;
            var r = sheets.ToRecruit(member.ENpcResidentId, member.Race, member.ClassJob, member.Level, ReadChemistry(member), false);
            var chemistry = r.Chemistry is { } c ? $"{c.Stat} {c.Percent}%{(c.WholeTeam ? " team" : "")} when {c.Trigger}" : "none";
            log.Info($"[debug]   {r.Name} race {member.Race} {r.ClassJobName} lv{r.Level} {r.Stats} flags {member.Flags} trait {member.ActiveTrait} cond {member.ActiveTraitCond} tier byte {ChemistryTier(member)} -> chemistry {chemistry}");
        }
    }

    private void LogSquadronAddons()
    {
        var manager = RaptureAtkUnitManager.Instance();
        if (manager == null) return;

        ref var units = ref manager->AllLoadedUnitsList;
        for (var i = 0; i < units.Count; i++)
        {
            var unit = units.Entries[i].Value;
            if (unit == null || !unit->IsVisible) continue;
            var name = unit->NameString;
            if (!name.StartsWith(SquadronAddonPrefix, System.StringComparison.Ordinal)) continue;

            var nodes = TextNodes(unit);
            log.Info($"[debug] {name} visible, {nodes.Count} text nodes");
            foreach (var node in nodes) log.Info($"[debug]   {node.Path} '{node.Text}'");
        }
    }

    /// <summary>The non-empty text nodes of an addon, through its root and its components' node lists.</summary>
    public static List<TextNode> TextNodes(AtkUnitBase* addon)
    {
        var nodes = new List<TextNode>();
        if (addon != null) CollectTextNodes(ref addon->UldManager, "root", 0, nodes);
        return nodes;
    }

    private static void CollectTextNodes(ref AtkUldManager uld, string path, int depth, List<TextNode> into)
    {
        if (uld.NodeList == null || depth > MaxComponentDepth) return;
        for (var i = 0; i < uld.NodeListCount; i++)
        {
            var node = uld.NodeList[i];
            if (node == null) continue;

            var here = $"{path}[{i}]#{node->NodeId}";
            if (node->Type == NodeType.Text && Text(ref ((AtkTextNode*)node)->NodeText) is { Length: > 0 } text) into.Add(new TextNode((nint)node, here, text));
            var component = Component(node);
            if (component != null) CollectTextNodes(ref component->UldManager, here, depth + 1, into);
        }
    }
}
