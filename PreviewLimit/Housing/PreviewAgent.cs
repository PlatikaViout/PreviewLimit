using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using System;
using System.Text;

namespace PreviewLimit.Housing;

/// <summary>
/// Fields of <see cref="AgentHousingCatalogPreview"/> that aren't in ClientStructs yet, found by
/// comparing memory with and without a preview showing:
/// <list type="bullet">
/// <item>+0x1B0 item name (inline text)</item>
/// <item>+0x230 Vector3 position, then the rotation at +0x240 (the transform the vanilla controls use)</item>
/// <item>+0x288 the current preview instance, set while a preview is shown</item>
/// <item>+0x328 uint, the previewed item's row id</item>
/// </list>
/// </summary>
public static unsafe class PreviewAgent
{
    public const int NameOffset = 0x1B0;
    public const int TransformOffset = 0x230;
    public const int ModelPointerOffset = 0x288;
    public const int RowIdOffset = 0x328;

    public static byte* Agent => (byte*)AgentHousingCatalogPreview.Instance();

    public static string ReadName()
    {
        var agent = Agent;
        if (agent == null)
            return "n/a";

        var span = new ReadOnlySpan<byte>(agent + NameOffset, 0x40);
        var end = span.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end >= 0 ? span[..end] : span);
    }

    public static uint ReadUInt(int offset) => Agent == null ? 0 : *(uint*)(Agent + offset);
}
