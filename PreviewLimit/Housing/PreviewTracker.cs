using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Game;
using System;

namespace PreviewLimit.Housing;

/// <summary>
/// Watches the game's single housing preview slot.
/// <para>
/// The game keeps exactly one <see cref="HousingTemporaryObject"/> embedded in
/// <see cref="IndoorTerritory"/> (and one in <see cref="OutdoorTerritory"/>), which is why only
/// one catalog item can be previewed at a time. Every new preview calls
/// <see cref="HousingTemporaryObject.SetData"/> on that slot and overwrites the previous one.
/// </para>
/// This class hooks that call to learn each preview's arguments, and can repeat a call to preview an
/// item again.
/// </summary>
public sealed unsafe class PreviewTracker : IDisposable
{
    // bool params/return are declared as byte so the marshaller doesn't widen them to 4-byte BOOLs.
    private delegate byte SetDataDelegate(
        HousingTemporaryObject* obj, byte kind, ushort modelKey, byte housingItemCategory, byte stainId, byte isPadModeEnabled);

    private readonly Hook<SetDataDelegate>? setDataHook;

    public PreviewTracker()
    {
        try
        {
            setDataHook = Plugin.GameInterop.HookFromAddress<SetDataDelegate>(
                (nint)HousingTemporaryObject.MemberFunctionPointers.SetData,
                SetDataDetour);
            setDataHook.Enable();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to hook HousingTemporaryObject.SetData.");
        }
    }

    /// <summary>Raised (framework thread) for every successful SetData call on the indoor or outdoor slot.</summary>
    public event Action<SetDataArgs>? SetDataCalled;

    /// <summary>
    /// Asks the game to preview an item again by repeating the SetData call it made for it, on the
    /// slot (indoor or outdoor) it was made on. Returns the game's result. Framework thread only.
    /// </summary>
    public bool CallSetData(SetDataArgs args)
    {
        var manager = HousingManager.Instance();
        if (setDataHook == null || manager == null)
            return false;

        HousingTemporaryObject* slot;
        if (args.Outdoor)
        {
            if (manager->OutdoorTerritory == null)
                return false;
            slot = &manager->OutdoorTerritory->TemporaryObject;
        }
        else
        {
            if (manager->IndoorTerritory == null)
                return false;
            slot = &manager->IndoorTerritory->TemporaryObject;
        }

        return setDataHook.Original(slot, args.Kind, args.ModelKey, args.Category, args.StainId, args.IsPadModeEnabled ? (byte)1 : (byte)0) != 0;
    }

    public void Dispose()
    {
        setDataHook?.Dispose();
    }

    private byte SetDataDetour(
        HousingTemporaryObject* obj, byte kind, ushort modelKey, byte housingItemCategory, byte stainId, byte isPadModeEnabled)
    {
        var result = setDataHook!.Original(obj, kind, modelKey, housingItemCategory, stainId, isPadModeEnabled);

        try
        {
            var manager = HousingManager.Instance();
            if (result != 0 && manager != null)
            {
                var indoor = manager->IndoorTerritory != null && obj == &manager->IndoorTerritory->TemporaryObject;
                var outdoor = manager->OutdoorTerritory != null && obj == &manager->OutdoorTerritory->TemporaryObject;

                if (indoor || outdoor)
                    SetDataCalled?.Invoke(new SetDataArgs(kind, modelKey, housingItemCategory, stainId, isPadModeEnabled != 0, outdoor));
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error while handling preview SetData.");
        }

        return result;
    }
}

/// <summary>The arguments of a SetData call, and which slot it was made on.</summary>
public readonly record struct SetDataArgs(byte Kind, ushort ModelKey, byte Category, byte StainId, bool IsPadModeEnabled, bool Outdoor);
