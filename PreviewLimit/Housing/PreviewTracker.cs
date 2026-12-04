using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace PreviewLimit.Housing;

/// <summary>
/// Observes the game's single housing preview slot.
/// <para>
/// The game keeps exactly one <see cref="HousingTemporaryObject"/> embedded in
/// <see cref="IndoorTerritory"/> (and one in <see cref="OutdoorTerritory"/>), which is why only
/// one catalog item can be previewed at a time. Every new preview calls
/// <see cref="HousingTemporaryObject.SetData"/> on that slot and overwrites the previous one.
/// </para>
/// This class hooks that call and records each preview, so we can later keep previous previews
/// alive instead of letting them be replaced.
/// </summary>
public sealed unsafe class PreviewTracker : IDisposable
{
    private const int MaxEvents = 100;

    // bool params/return are declared as byte so the marshaller doesn't widen them to 4-byte BOOLs.
    private delegate byte SetDataDelegate(
        HousingTemporaryObject* obj, byte kind, ushort modelKey, byte housingItemCategory, byte stainId, byte isPadModeEnabled);

    private readonly Hook<SetDataDelegate>? setDataHook;
    private readonly List<PreviewEvent> events = [];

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

        Plugin.Framework.Update += OnFrameworkUpdate;
    }

    public bool IsHooked => setDataHook is { IsEnabled: true };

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

    public bool LogToPluginLog { get; set; }

    /// <summary>Records per-frame state changes; only while the research window is open.</summary>
    public bool RecordState { get; set; }

    /// <summary>Recent SetData calls, newest last.</summary>
    public IReadOnlyList<PreviewEvent> Events => events;

    public void ClearEvents() => events.Clear();

    public void Dispose()
    {
        Plugin.Framework.Update -= OnFrameworkUpdate;
        setDataHook?.Dispose();
    }

    private string? lastStateSummary;

    /// <summary>Logs every change of the preview slot / moving / hovered / targeted objects.</summary>
    private void OnFrameworkUpdate(Dalamud.Plugin.Services.IFramework framework)
    {
        if (!RecordState)
            return;

        try
        {
            var s = ReadState();
            var summary =
                $"indoor={FormatSlot(s.Indoor)} outdoor={FormatSlot(s.Outdoor)} " +
                $"indoorBytes={(s.Indoor is { } i ? DumpBytes((HousingTemporaryObject*)i.Address) : "n/a")} " +
                $"moving={FormatObject(s.Moving)} hovered={FormatObject(s.Hovered)} targeted={FormatObject(s.Targeted)}";

            if (summary == lastStateSummary)
                return;

            lastStateSummary = summary;
            AddEvent(new PreviewEvent(DateTime.Now, 0, "state", 0, 0, 0, 0, false, false) { Text = summary });
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error while reading preview state.");
            Plugin.Framework.Update -= OnFrameworkUpdate;
        }
    }

    /// <summary>
    /// Hex dump of the whole 0x40-byte HousingTemporaryObject, grouped per 8 bytes.
    /// Bytes 0x00-0x07 are the vtable pointer (constant); Data starts at 0x08.
    /// </summary>
    private static string DumpBytes(HousingTemporaryObject* obj)
    {
        var bytes = new ReadOnlySpan<byte>(obj, 0x40);
        var sb = new System.Text.StringBuilder(0x40 * 2 + 8);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i > 0 && i % 8 == 0)
                sb.Append(' ');
            sb.Append(bytes[i].ToString("X2"));
        }

        return sb.ToString();
    }

    private static string FormatSlot(PreviewSlot? slot)
        => slot is not { } s ? "n/a"
           : !s.IsActive ? "empty"
           : $"{{kind={s.Kind} model={s.ModelKey} cat={s.HousingItemCategory} stain={s.StainId}}}";

    // Position rounded so small float jitter doesn't flood the log; movement still shows up.
    private static string FormatObject(HousingObjectInfo? obj)
        => obj is not { } o ? "none"
           : $"{{0x{o.Address:X} base={o.BaseId} idx={o.FurnitureIndex} pos=({o.Position.X:F1},{o.Position.Y:F1},{o.Position.Z:F1}) rot={o.Rotation:F1}}}";

    private void AddEvent(PreviewEvent evt)
    {
        events.Add(evt);
        if (events.Count > MaxEvents)
            events.RemoveAt(0);

        if (LogToPluginLog)
            Plugin.Log.Information($"PreviewLimit: {evt}");
    }

    /// <summary>Reads the live state of the preview slot(s) for the current housing territory.</summary>
    public PreviewState ReadState()
    {
        var manager = HousingManager.Instance();
        if (manager == null)
            return PreviewState.None;

        var state = new PreviewState { InHousingTerritory = manager->CurrentTerritory != null };

        var indoor = manager->IndoorTerritory;
        if (indoor != null)
        {
            state.Indoor = ReadSlot(&indoor->TemporaryObject);
            state.Targeted = ReadObject(indoor->TargetedHousingObject);
            state.Hovered = ReadObject(indoor->HoveredHousingObject);
            state.Moving = ReadObject(indoor->MovingHousingObject);
        }

        var outdoor = manager->OutdoorTerritory;
        if (outdoor != null)
            state.Outdoor = ReadSlot(&outdoor->TemporaryObject);

        return state;
    }

    private byte SetDataDetour(
        HousingTemporaryObject* obj, byte kind, ushort modelKey, byte housingItemCategory, byte stainId, byte isPadModeEnabled)
    {
        var result = setDataHook!.Original(obj, kind, modelKey, housingItemCategory, stainId, isPadModeEnabled);

        try
        {
            var evt = new PreviewEvent(
                DateTime.Now,
                (nint)obj,
                IdentifySlot(obj),
                kind,
                modelKey,
                housingItemCategory,
                stainId,
                isPadModeEnabled != 0,
                result != 0);

            AddEvent(evt);
            AddEvent(new PreviewEvent(DateTime.Now, (nint)obj, "raw-after-setdata", 0, 0, 0, 0, false, false)
            {
                Text = $"{FormatSlot(ReadSlot(obj))} bytes={DumpBytes(obj)}"
            });

            if (result != 0 && evt.Slot is "indoor" or "outdoor")
                SetDataCalled?.Invoke(new SetDataArgs(kind, modelKey, housingItemCategory, stainId, isPadModeEnabled != 0, evt.Slot == "outdoor"));
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error while recording preview SetData.");
        }

        return result;
    }

    private static string IdentifySlot(HousingTemporaryObject* obj)
    {
        var manager = HousingManager.Instance();
        if (manager == null)
            return "unknown";

        if (manager->IndoorTerritory != null && obj == &manager->IndoorTerritory->TemporaryObject)
            return "indoor";

        if (manager->OutdoorTerritory != null && obj == &manager->OutdoorTerritory->TemporaryObject)
            return "outdoor";

        return "other";
    }

    private static PreviewSlot ReadSlot(HousingTemporaryObject* obj)
    {
        var data = obj->Data;
        return new PreviewSlot(
            (nint)obj,
            data.Kind,
            (ushort)data.ModelKey,
            data.HousingItemCategory,
            data.Stain,
            data.IsPadModeEnabled,
            (nint)obj->InventoryItem);
    }

    private static HousingObjectInfo? ReadObject(HousingObject* obj)
    {
        if (obj == null)
            return null;

        return new HousingObjectInfo(
            (nint)obj,
            obj->GameObject.BaseId,
            obj->HousingFurnitureIndex,
            obj->GameObject.Position,
            obj->GameObject.Rotation);
    }
}

/// <summary>The arguments the game passed to HousingTemporaryObject.SetData, and whether it was the outdoor (yard) slot.</summary>
public readonly record struct SetDataArgs(byte Kind, ushort ModelKey, byte Category, byte StainId, bool IsPadModeEnabled, bool Outdoor);

public sealed record PreviewEvent(
    DateTime Time,
    nint Address,
    string Slot,
    byte Kind,
    ushort ModelKey,
    byte HousingItemCategory,
    byte StainId,
    bool IsPadModeEnabled,
    bool Result)
{
    /// <summary>Free-form text for non-SetData events (state changes).</summary>
    public string? Text { get; init; }

    public override string ToString()
        => Text != null ? $"[{Slot}] {Text}" : $"[SetData {Slot} 0x{Address:X}] kind={Kind} model={ModelKey} category={HousingItemCategory} " +
           $"stain={StainId} pad={IsPadModeEnabled} -> {Result}";
}

public readonly record struct PreviewSlot(
    nint Address,
    byte Kind,
    ushort ModelKey,
    byte HousingItemCategory,
    byte StainId,
    bool IsPadModeEnabled,
    nint InventoryItem)
{
    /// <summary>Kind is 76 for indoor furniture, 77 for yard objects, 0 when the slot is empty.</summary>
    public bool IsActive => Kind != 0;
}

public readonly record struct HousingObjectInfo(
    nint Address,
    uint BaseId,
    short FurnitureIndex,
    Vector3 Position,
    float Rotation);

public sealed class PreviewState
{
    public static readonly PreviewState None = new();

    public bool InHousingTerritory { get; init; }
    public PreviewSlot? Indoor { get; set; }
    public PreviewSlot? Outdoor { get; set; }
    public HousingObjectInfo? Targeted { get; set; }
    public HousingObjectInfo? Hovered { get; set; }
    public HousingObjectInfo? Moving { get; set; }
}
