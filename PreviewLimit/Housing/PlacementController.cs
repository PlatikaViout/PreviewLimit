using FFXIVClientStructs.FFXIV.Client.Game;
using System.Collections.Generic;

namespace PreviewLimit.Housing;

/// <summary>
/// The housing placement/move controller: the object the game's own move/rotate controls act through.
/// It references the current preview, so its fields count as game references (found by searching memory for the preview pointer;
/// the tool is on the repository's research branch).
/// <list type="bullet">
/// <item>Indoors: [IndoorTerritory+0x12818], preview at +0x5B0.</item>
/// <item>Outdoors (yards): [OutdoorTerritory+0x6818], preview at +0x2A0, +0x308, +0x340 and +0x370, and
/// +0x338 points 0x30 bytes into it.</item>
/// </list>
/// </summary>
public static unsafe class PlacementController
{
    public const int IndoorOffset = 0x12818;
    public const int OutdoorOffset = 0x6818;

    private static readonly (int Field, int Delta)[] IndoorFields = [(0x5B0, 0)];
    private static readonly (int Field, int Delta)[] OutdoorFields = [(0x2A0, 0), (0x308, 0), (0x338, 0x30), (0x340, 0), (0x370, 0)];

    /// <summary>True while the player is in a yard/ward rather than inside a house.</summary>
    public static bool IsOutdoor()
    {
        var housing = HousingManager.Instance();
        return housing != null && housing->OutdoorTerritory != null &&
               (nint)housing->CurrentTerritory == (nint)housing->OutdoorTerritory;
    }

    /// <summary>The controller for the current territory, or 0.</summary>
    public static nint Controller()
    {
        var housing = HousingManager.Instance();
        if (housing == null)
            return 0;

        // Not always a valid pointer (seen in a yard): read it safely.
        if (IsOutdoor())
            return SafeMemory.ReadOrZero((nint)housing->OutdoorTerritory + OutdoorOffset);

        return housing->IndoorTerritory == null ? 0 : SafeMemory.ReadOrZero((nint)housing->IndoorTerritory + IndoorOffset);
    }

    /// <summary>The controller's fields that reference the current preview.</summary>
    public static void AddSlots(List<PreviewPinner.RefSlot> slots)
    {
        var controller = Controller();
        if (controller == 0)
            return;

        foreach (var (field, delta) in IsOutdoor() ? OutdoorFields : IndoorFields)
            slots.Add(new PreviewPinner.RefSlot(controller + field, delta));
    }
}
