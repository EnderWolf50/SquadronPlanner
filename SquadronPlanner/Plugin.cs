using System;
using System.Numerics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using SquadronPlanner.Domain;

namespace SquadronPlanner;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string Command = "/squadron";

    // The mission window updates every frame; the squadron and the selection change only on a click.
    private const long ReadIntervalMs = 250;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IAddonLifecycle lifecycle;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly GameReader reader;
    private readonly TeamAssigner assigner;
    private readonly UniqueOutfitMarker marker;
    private readonly PlannerWindow window;
    private readonly WindowSystem windows = new("SquadronPlanner");

    private long nextRead;
    private bool openPending;
    private bool readFailureLogged;

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commands, IAddonLifecycle lifecycle, IFramework framework, IDataManager data, IGameGui gameGui, ITextureProvider textures, IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        this.lifecycle = lifecycle;
        this.framework = framework;
        this.log = log;

        var sheets = SheetData.Load(data.Excel);
        reader = new GameReader(sheets, gameGui, log);
        assigner = new TeamAssigner(reader, log);
        marker = new UniqueOutfitMarker(sheets.UniqueOutfitNames, gameGui);
        window = new PlannerWindow(sheets, new StatIcons(textures), log, assigner);
        windows.AddWindow(window);

        pluginInterface.UiBuilder.Draw += windows.Draw;
        pluginInterface.UiBuilder.OpenMainUi += ToggleWindow;
        commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "開關冒險者小隊計算機\n/squadron debug → 把讀到的任務資料和小隊視窗的文字寫進 Dalamud 記錄（/xllog）",
        });

        lifecycle.RegisterListener(AddonEvent.PostSetup, GameReader.AddonName, OnSetup);
        lifecycle.RegisterListener(AddonEvent.PostRefresh, GameReader.AddonName, OnRefresh);
        lifecycle.RegisterListener(AddonEvent.PostUpdate, GameReader.AddonName, OnUpdate);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, GameReader.AddonName, OnFinalize);
        lifecycle.RegisterListener(AddonEvent.PostUpdate, marker.OnUpdate);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, marker.OnFinalize);
        framework.Update += OnFrameworkUpdate;
    }

    public void Dispose()
    {
        framework.Update -= OnFrameworkUpdate;
        lifecycle.UnregisterListener(OnSetup, OnRefresh, OnUpdate, OnFinalize, marker.OnUpdate, marker.OnFinalize);
        marker.Dispose();
        commands.RemoveHandler(Command);
        pluginInterface.UiBuilder.OpenMainUi -= ToggleWindow;
        pluginInterface.UiBuilder.Draw -= windows.Draw;
        windows.RemoveAllWindows();
    }

    private void OnCommand(string command, string args)
    {
        if (args.Trim().Equals("debug", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                reader.LogDebug();
            }
            catch (Exception e)
            {
                log.Error(e, "[debug] reading the mission window failed");
            }

            return;
        }

        ToggleWindow();
    }

    private void ToggleWindow()
    {
        if (!window.IsOpen) Read(reader.OpenAddon());
        window.Toggle();
    }

    private void OnSetup(AddonEvent type, AddonArgs args)
    {
        openPending = true;
        Read((AtkUnitBase*)args.Addon.Address);
    }

    private void OnRefresh(AddonEvent type, AddonArgs args) => Read((AtkUnitBase*)args.Addon.Address);

    private void OnUpdate(AddonEvent type, AddonArgs args)
    {
        var addon = args.Addon;
        window.Follow(addon.IsVisible ? (addon.Position, new Vector2(addon.ScaledWidth, addon.ScaledHeight)) : null);

        // Opened on the first visible update rather than at PostSetup, where the addon may not have its final position yet.
        if (openPending && addon.IsVisible)
        {
            openPending = false;
            window.IsOpen = true;
        }

        if (Environment.TickCount64 >= nextRead) Read((AtkUnitBase*)args.Addon.Address);
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        try
        {
            assigner.Tick();
        }
        catch (Exception e)
        {
            log.Error(e, "One-click assignment failed");
            assigner.Cancel("編入時發生錯誤，已停止。詳情見 /xllog。");
        }
    }

    private void OnFinalize(AddonEvent type, AddonArgs args)
    {
        assigner.Cancel("任務視窗已關閉，已停止編入。");
        openPending = false;
        window.Follow(null);
        window.IsOpen = false;
        window.Observe(default);
    }

    // A ClientStructs address that did not resolve on this client throws here; the window then works from pickers.
    private void Read(AtkUnitBase* addon)
    {
        nextRead = Environment.TickCount64 + ReadIntervalMs;
        try
        {
            window.Observe(reader.Read(addon));
        }
        catch (Exception e)
        {
            if (!readFailureLogged) log.Error(e, "Reading the squadron from the game failed");
            readFailureLogged = true;
        }
    }
}
