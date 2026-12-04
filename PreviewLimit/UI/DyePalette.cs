using Dalamud.Bindings.ImGui;
using Lumina.Excel.Sheets;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace PreviewLimit.UI;

/// <summary>The game's dyes (Stain sheet), grouped by shade like the vanilla dye window, drawn as a palette.</summary>
public sealed class DyePalette
{
    public readonly record struct Dye(byte Id, string Name, Vector4 Color);

    private readonly List<List<Dye>> groups;
    private readonly Dictionary<byte, Dye> byId;

    public DyePalette()
    {
        var dyes = Plugin.DataManager.GetExcelSheet<Stain>()
            .Where(row => row.RowId is > 0 and < 256 && !row.Name.IsEmpty)
            .Select(row => (Shade: row.Shade, Dye: new Dye((byte)row.RowId, row.Name.ExtractText(), ToColor(row.Color))))
            .ToList();

        groups = dyes.GroupBy(d => d.Shade).OrderBy(g => g.Key).Select(g => g.Select(d => d.Dye).ToList()).ToList();
        byId = dyes.ToDictionary(d => d.Dye.Id, d => d.Dye);
    }

    /// <summary>The dye with this id, if it is a known dye (0 is "no dye").</summary>
    public bool TryGet(byte id, out Dye dye) => byId.TryGetValue(id, out dye);

    /// <summary>Draws the palette; returns true and the picked id (0 = no dye) when one is clicked.</summary>
    public bool Draw(byte current, out byte picked)
    {
        picked = 0;
        var size = new Vector2(ImGui.GetFrameHeight());

        if (ImGui.Button("No dye"))
            return true;

        foreach (var group in groups)
        {
            for (var i = 0; i < group.Count; i++)
            {
                var dye = group[i];
                if (i > 0)
                    ImGui.SameLine(0, 2);

                var flags = ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop;
                if (dye.Id == current)
                    ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 2f);

                var clicked = ImGui.ColorButton($"##dye{dye.Id}", dye.Color, flags, size);

                if (dye.Id == current)
                    ImGui.PopStyleVar();

                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(dye.Name);

                if (clicked)
                {
                    picked = dye.Id;
                    return true;
                }
            }
        }

        return false;
    }

    // Stain colors are 0xRRGGBB.
    private static Vector4 ToColor(uint rgb)
        => new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);
}
