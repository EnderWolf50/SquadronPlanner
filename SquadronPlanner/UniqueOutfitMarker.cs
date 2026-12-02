using System;
using System.Collections.Generic;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace SquadronPlanner;

/// <summary>
/// Colors the names of the unique-outfit recruits gold in every squadron window, the recruit application (志願書)
/// included. It changes only the text color of the nodes <see cref="GameReader.TextNodes"/> finds, and puts each
/// node's own color back once its text stops naming such a recruit.
/// </summary>
internal sealed unsafe class UniqueOutfitMarker(IReadOnlySet<string> names, IGameGui gameGui) : IDisposable
{
    private static readonly (byte R, byte G, byte B) Gold = (255, 200, 60);

    /// <summary>Per addon, by address: its name and the color each node had before it turned gold.</summary>
    private readonly Dictionary<nint, (string Name, Dictionary<nint, ByteColor> Originals)> marked = [];

    public void OnUpdate(AddonEvent type, AddonArgs args)
    {
        if (!args.AddonName.StartsWith(GameReader.SquadronAddonPrefix, StringComparison.Ordinal)) return;

        var addon = (AtkUnitBase*)args.Addon.Address;
        if (addon == null || !addon->IsVisible) return;

        marked.TryGetValue(args.Addon.Address, out var entry);
        foreach (var text in GameReader.TextNodes(addon))
        {
            var node = (AtkTextNode*)text.Address;
            if (names.Contains(text.Text.Trim()))
            {
                if (IsGold(node->TextColor)) continue;

                // Also taken when the game recolors a node that is already gold, so the restore uses the game's latest color.
                if (entry.Originals == null)
                {
                    entry = (args.AddonName, []);
                    marked[args.Addon.Address] = entry;
                }

                entry.Originals[text.Address] = node->TextColor;
                node->TextColor = new ByteColor { R = Gold.R, G = Gold.G, B = Gold.B, A = node->TextColor.A };
            }
            else if (entry.Originals != null && entry.Originals.Remove(text.Address, out var original) && IsGold(node->TextColor))
            {
                node->TextColor = original;
            }
        }
    }

    public void OnFinalize(AddonEvent type, AddonArgs args) => marked.Remove(args.Addon.Address);

    /// <summary>Puts the original colors back in the windows still open when the plugin unloads.</summary>
    public void Dispose()
    {
        foreach (var (address, (name, originals)) in marked)
        {
            if (gameGui.GetAddonByName(name).Address != address) continue;
            foreach (var (node, original) in originals)
            {
                var text = (AtkTextNode*)node;
                if (IsGold(text->TextColor)) text->TextColor = original;
            }
        }

        marked.Clear();
    }

    private static bool IsGold(ByteColor color) => color.R == Gold.R && color.G == Gold.G && color.B == Gold.B;
}
