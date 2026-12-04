using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using System;

namespace PreviewLimit.Housing;

/// <summary>
/// The game's housing layout state and its "select this item" function, as used by Burning Down the
/// House (github.com/LeonBlade/BDTHPlugin, PluginMemory.cs / Structs.cs, v1.7.4.2).
/// <para>
/// The housing structure is [LayoutWorld+0x40] (the same object whose +0x38 / +0x88 reference the
/// preview): +0x0 layout mode, +0x8 item state, +0x10 hovered item, +0x18 active item.
/// SelectItem(housingStructure, item) is what a click on an item in the world calls.
/// </para>
/// </summary>
public static unsafe class HousingSelection
{
    public enum LayoutMode { None, Move, Rotate, Store, Place, Remove = 6 }

    /// <summary>+0x8. A first SelectItem only soft-selects; calling it again picks the item up.</summary>
    public enum ItemState { None, Hover, SoftSelect, Active }

    private const string SelectItemSignature = "48 85 D2 0F 84 ?? ?? ?? ?? 53 41 ?? 48 83 ?? ?? 48 89";

    private const int ModeOffset = 0x0;
    private const int StateOffset = 0x8;
    private const int ActiveItemOffset = 0x18;

    private static readonly delegate* unmanaged<nint, nint, void> SelectItemFn = Resolve();

    public static bool Available => SelectItemFn != null;

    /// <summary>SelectItem's address, for hooking (0 if not found).</summary>
    public static nint SelectItemAddress => (nint)SelectItemFn;

    /// <summary>True while <see cref="Select"/> is calling the game (to tell our calls from clicks).</summary>
    public static bool Selecting { get; private set; }

    /// <summary>+0x10: the item under the cursor.</summary>
    public static nint HoveredItem()
    {
        var structure = Structure();
        return structure == 0 ? 0 : SafeMemory.ReadOrZero(structure + 0x10);
    }

    private static delegate* unmanaged<nint, nint, void> Resolve()
    {
        try
        {
            if (Plugin.SigScanner.TryScanText(SelectItemSignature, out var address))
                return (delegate* unmanaged<nint, nint, void>)address;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "PreviewLimit: housing SelectItem signature scan failed.");
        }

        Plugin.Log.Warning("PreviewLimit: housing SelectItem not found; items won't be selected automatically.");
        return null;
    }

    /// <summary>[LayoutWorld+0x40], or 0.</summary>
    public static nint Structure()
    {
        var world = LayoutWorld.Instance();
        return world == null ? 0 : SafeMemory.ReadOrZero((nint)world + 0x40);
    }

    public static LayoutMode Mode()
    {
        var structure = Structure();
        return structure == 0 ? LayoutMode.None : (LayoutMode)(int)SafeMemory.ReadOrZero(structure + ModeOffset);
    }

    public static ItemState State()
    {
        var structure = Structure();
        return structure == 0 ? ItemState.None : (ItemState)(int)SafeMemory.ReadOrZero(structure + StateOffset);
    }

    public static nint ActiveItem()
    {
        var structure = Structure();
        return structure == 0 ? 0 : SafeMemory.ReadOrZero(structure + ActiveItemOffset);
    }

    /// <summary>
    /// Selects <paramref name="instance"/> for the vanilla controls, like clicking it. The first call only
    /// soft-selects it; BDTH's PickUpSoftSelectedItem calls SelectItem again to pick it up, which is what
    /// a click into the world otherwise does. Framework thread only.
    /// </summary>
    public static bool Select(nint instance)
    {
        var structure = Structure();
        if (SelectItemFn == null || structure == 0 || instance == 0)
            return false;

        Selecting = true;
        try
        {
            SelectItemFn(structure, instance);

            if (State() == ItemState.SoftSelect && ActiveItem() == instance)
                SelectItemFn(structure, instance);
        }
        finally
        {
            Selecting = false;
        }

        return true;
    }
}
