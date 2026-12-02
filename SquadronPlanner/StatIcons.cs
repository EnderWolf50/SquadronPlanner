using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;

namespace SquadronPlanner;

internal sealed class StatIcons(ITextureProvider textures)
{
    public static readonly string[] Names = ["體能", "心智", "戰術"];

    // Parts 2, 3 and 4 of part list 4 in ui/uld/GcArmyExpeditionSelect.uld: 26x26 at y 36, x 56/82/108 of the 134x118
    // ui/uld/GcArmy.tex. Normalized, the same rects address the 268x236 GcArmy_hr1.tex.
    private static readonly (Vector2 Uv0, Vector2 Uv1)[] Rects =
    [
        (new Vector2(56f / 134, 36f / 118), new Vector2(82f / 134, 62f / 118)),
        (new Vector2(82f / 134, 36f / 118), new Vector2(108f / 134, 62f / 118)),
        (new Vector2(108f / 134, 36f / 118), new Vector2(134f / 134, 62f / 118)),
    ];

    private readonly ISharedImmediateTexture texture = textures.GetFromGame("ui/uld/GcArmy_hr1.tex");

    /// <summary>Draws the game's icon for stat <paramref name="stat"/> (the <see cref="Domain.Stats"/> index) one text line tall, named on hover.</summary>
    public void Draw(int stat)
    {
        var size = ImGui.GetTextLineHeight();
        ImGui.Image(texture.GetWrapOrEmpty().Handle, new Vector2(size), Rects[stat].Uv0, Rects[stat].Uv1);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(Names[stat]);
    }
}
