using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace PreviewLimit.Housing;

/// <summary>
/// Keeps housing catalog previews alive so several can be shown at once.
/// <para>
/// The previewed furnishing is a <see cref="SharedGroupLayoutInstance"/> referenced by
/// AgentHousingCatalogPreview (+0x288). Each new preview is added to <see cref="Pins"/> right away
/// as a live entry (still owned by the game). When the game releases it, with <c>Deinit()</c> then
/// <c>Dtor(1)</c> on the next preview or when the preview closes, auto-pin blocks those calls and
/// the entry becomes owned by us. We release owned entries the same way when the user removes them.
/// </para>
/// The hooked virtual functions are shared by every SharedGroupLayoutInstance in the game; only
/// instances in the list are ever touched.
/// </summary>
public sealed unsafe class PreviewPinner : IDisposable
{
    // ILayoutInstance virtual function indices (from ClientStructs).
    private const int VfDtor = 0;
    private const int VfDeinit = 2;
    private const int VfDestroyPrimary = 28;
    private const int VfSetActive = 63;

    private const int MaxLog = 50;

    private delegate nint DtorDelegate(nint self, byte freeFlags);
    private delegate void VoidDelegate(nint self);
    private delegate void SetActiveDelegate(nint self, byte active);

    private readonly List<Pin> pins = [];
    private readonly Dictionary<nint, Pin> tracked = [];

    // Instances we freed. The game may still hold a hidden reference to one (seen in testing) and
    // try to release it later; that call must not reach freed memory.
    private readonly HashSet<nint> released = [];

    // Removed entries handed back to the game because it still points at them (some pointers we don't
    // know). Kept hidden until the game releases them itself; never freed by us.
    private readonly List<Pin> handedBack = [];

    public int HandedBackCount => handedBack.Count;

    // The instance we are destroying ourselves right now; hooks let its calls through.
    private nint releasing;
    private readonly List<string> hookLog = [];

    private nint hookedVtable;

    // A zone change or logout is in progress (see OnFrameworkUpdate).
    private bool leaving;
    private Hook<DtorDelegate>? dtorHook;
    private Hook<VoidDelegate>? deinitHook;
    private Hook<VoidDelegate>? destroyPrimaryHook;
    private Hook<SetActiveDelegate>? setActiveHook;

    private readonly PreviewTracker tracker;

    // Last successful SetData on the indoor slot: the arguments the next new preview was created with.
    private SetDataArgs? lastSetData;
    private long lastSetDataTick;

    // A re-preview we started: the pin it replaces and where to put the new preview.
    private Pin? pendingPin;
    private Vector3 pendingPosition;
    private float pendingYaw;
    private byte pendingStain;
    private long pendingTick;

    private const long LinkWindowMs = 3000;

    // How long a re-preview may take to show up. The game sometimes spawns it only after ~3 s (seen in
    // testing); giving up earlier left that copy untracked, a ghost the list could no longer remove.
    private const long PendingWindowMs = 10000;
    private const long HoldMs = 1000;

    // A re-previewed instance being kept at its pin's position while the game finishes spawning it.
    private Pin? holdPin;
    private Vector3 holdPosition;
    private float holdYaw;
    private byte holdStain;
    private long holdUntil;

    public PreviewPinner(PreviewTracker tracker)
    {
        this.tracker = tracker;
        tracker.SetDataCalled += OnSetDataCalled;
        Plugin.ClientState.TerritoryChanged += OnTerritoryChanged;
        Plugin.ClientState.TerritoryChanged += OnTerritoryChangedCleanup;
        Plugin.Framework.Update += OnFrameworkUpdate;

        // Diagnostics: log what the game selects (clicks into the world), next to the pins it touches.
        if (HousingSelection.SelectItemAddress != 0)
        {
            try
            {
                selectItemHook = Plugin.GameInterop.HookFromAddress<SelectItemDelegate>(HousingSelection.SelectItemAddress, SelectItemDetour);
                selectItemHook.Enable();
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "PreviewLimit: could not hook SelectItem (diagnostics only).");
            }
        }
    }

    private delegate void SelectItemDelegate(nint structure, nint item);

    private Hook<SelectItemDelegate>? selectItemHook;

    private void SelectItemDetour(nint structure, nint item)
    {
        var before = $"{HousingSelection.State()} active={Describe(HousingSelection.ActiveItem())}";
        selectItemHook!.Original(structure, item);
        Plugin.Log.Information(
            $"PreviewLimit: SelectItem({Describe(item)}) by {(HousingSelection.Selecting ? "plugin" : "game")}: " +
            $"{before} -> {HousingSelection.State()} active={Describe(HousingSelection.ActiveItem())}");
    }

    /// <summary>Diagnostics: an instance pointer with what we know about it.</summary>
    private string Describe(nint instance)
    {
        if (instance == 0)
            return "0";

        if (tracked.TryGetValue(instance, out var pin))
        {
            var state = pin.Discard ? "handed back" : pin.Owned ? "owned" : "live";
            var listed = pins.Contains(pin) ? string.Empty : ", unlisted";
            return $"0x{instance:X} {pin.Name} ({state}{listed})";
        }

        if (released.Contains(instance))
            return $"0x{instance:X} (released)";

        var vtable = SafeMemory.ReadOrZero(instance);
        return hookedVtable != 0 && vtable == hookedVtable ? $"0x{instance:X} (UNTRACKED preview)" : $"0x{instance:X} (other)";
    }

    /// <summary>
    /// Research: every preview-type instance in the room's layout, labelled (placed furniture, ours, or
    /// unknown = ghost candidate). Framework thread only. Empty until the first preview set up the hooks.
    /// </summary>
    public List<LayoutScan.Entry> ScanLayout(IReadOnlyCollection<nint> heapHits)
    {
        var entries = LayoutScan.Scan(hookedVtable, instance => tracked.ContainsKey(instance) || released.Contains(instance) ? Describe(instance) : null, [.. tracked.Keys], heapHits);
        Plugin.Log.Information($"PreviewLimit layout scan:\n{LayoutScan.Format(entries)}");
        return entries;
    }

    /// <summary>Research: SetActive on an instance, e.g. a ghost found by <see cref="ScanLayout"/>.</summary>
    public void SetVisible(nint instance, bool visible)
    {
        var vtable = SafeMemory.ReadOrZero(instance);
        if (vtable == 0 || vtable != LayoutScan.FurnitureVtable())
            return;

        // Through the original function when hooked, so our own blocking rules don't apply.
        if (setActiveHook != null)
            setActiveHook.Original(instance, (byte)(visible ? 1 : 0));
        else
            ((delegate* unmanaged<nint, byte, void>)((nint*)vtable)[VfSetActive])(instance, (byte)(visible ? 1 : 0));

        Plugin.Log.Information($"PreviewLimit: {(visible ? "showed" : "hid")} {Describe(instance)}.");
    }

    /// <summary>Diagnostics: what every reference slot and the selection point at.</summary>
    private string DescribeSlots()
    {
        var parts = new List<string>();
        foreach (var slot in ReferenceSlots())
            parts.Add($"[0x{slot.Address:X}]={Describe(slot.Target())}");

        return $"mode {HousingSelection.Mode()}, state {HousingSelection.State()}, " +
               $"active={Describe(HousingSelection.ActiveItem())}, hovered={Describe(HousingSelection.HoveredItem())}; " +
               string.Join(" ", parts);
    }

    /// <summary>Raised on the framework thread when a new preview enters the list.</summary>
    public event Action<Pin>? PinAdded;

    /// <summary>Raised on the framework thread when the game enters preview mode.</summary>
    public event Action? PreviewOpened;

    /// <summary>Raised on the framework thread when the game leaves preview mode.</summary>
    public event Action? PreviewClosed;

    public IReadOnlyList<Pin> Pins => pins;

    public IReadOnlyList<string> HookLog => hookLog;

    public string LastMessage { get; private set; } = string.Empty;

    /// <summary>Whether new previews start out pinned.</summary>
    /// <summary>
    /// Whether new previews start out pinned. Turning it on also pins the items that aren't yet;
    /// turning it off leaves pinned items alone (unpinning them would make them vanish on the next preview).
    /// </summary>
    public bool AutoPin
    {
        get => autoPin;
        set
        {
            if (value && !autoPin)
            {
                foreach (var pin in pins)
                    pin.Keep = true;
            }

            autoPin = value;
        }
    }

    private bool autoPin = true;

    private bool previewWasOpen;

    /// <summary>
    /// Pinned entries stay until removed. Unpinned ones behave like the vanilla preview: they are removed
    /// as soon as another item is previewed, or when the preview window closes.
    /// </summary>
    public void SetPinned(Pin pin, bool pinned) => pin.Keep = pinned;

    private void RemoveUnpinned()
    {
        foreach (var pin in pins.ToArray())
        {
            if (!pin.Keep)
                RemoveEntry(pin);
        }
    }

    public bool HooksReady => hookedVtable != 0;

    public void Remove(Pin pin)
    {
        Plugin.Framework.RunOnFrameworkThread(() =>
        {
            if (pins.Contains(pin))
                RemoveEntry(pin);
        });
    }

    public System.Threading.Tasks.Task RemoveAll()
    {
        return Plugin.Framework.RunOnFrameworkThread(() =>
        {
            foreach (var pin in pins.ToArray())
                RemoveEntry(pin);
        });
    }

    /// <summary>True while <see cref="ResetPreviews"/> runs.</summary>
    public bool Resetting => resetting;

    private volatile bool resetting;

    // Flags1 of a top-level preview copy (and of the plugin's pins). Copies with other values in the
    // furniture layout (0x0A, 0x1A, ...) sit inside placed furniture and must not be touched.
    private const byte PreviewFlags1 = 0x0C;

    /// <summary>
    /// Removes every pin, then hides every preview copy left in the room that nothing knows about any
    /// more: ghosts from missed re-previews, and old copies the game never freed. They are found by
    /// searching memory for the furniture vtable (<see cref="MemoryScan"/>), which takes a few seconds.
    /// Placed furniture, the house itself and the game's current preview are never touched.
    /// </summary>
    public System.Threading.Tasks.Task ResetPreviews()
    {
        if (resetting)
            return System.Threading.Tasks.Task.CompletedTask;

        resetting = true;
        return System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var vtable = Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    foreach (var pin in pins.ToArray())
                        RemoveEntry(pin);
                    return LayoutScan.FurnitureVtable();
                }).GetAwaiter().GetResult();

                if (vtable == 0)
                    return;

                var hits = MemoryScan.FindVtable(vtable);
                Plugin.Framework.RunOnFrameworkThread(() => HideGhosts(hits, vtable)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "PreviewLimit: reset failed.");
            }
            finally
            {
                resetting = false;
            }
        });
    }

    private void HideGhosts(List<nint> hits, nint vtable)
    {
        if (IsLeaving())
            return;

        var furniture = LayoutScan.FurnitureInstances();
        var layouts = new HashSet<nint>();
        foreach (var f in furniture)
            layouts.Add((nint)((ILayoutInstance*)f)->Layout);

        // The game's current preview is still in use: leave it alone.
        var keep = new HashSet<nint>(furniture);
        foreach (var slot in ReferenceSlots())
            keep.Add(slot.Target());

        var hidden = 0;
        var skipped = new Dictionary<byte, int>();
        foreach (var hit in hits)
        {
            if (keep.Contains(hit) || SafeMemory.ReadOrZero(hit) != vtable)
                continue;

            var instance = (SharedGroupLayoutInstance*)hit;
            if (!layouts.Contains((nint)instance->Layout))
                continue;

            if (instance->Flags1 != PreviewFlags1)
            {
                skipped[instance->Flags1] = skipped.GetValueOrDefault(instance->Flags1) + 1;
                continue;
            }

            if (setActiveHook != null)
                setActiveHook.Original(hit, 0);
            else
                ((delegate* unmanaged<nint, byte, void>)((nint*)vtable)[VfSetActive])(hit, 0);
            hidden++;
        }

        LastMessage = hidden == 0 ? "Reset: no leftover previews found." : $"Reset: hid {hidden} leftover preview(s).";
        Plugin.Log.Information($"PreviewLimit: {LastMessage} Skipped copies inside furniture by flags: " +
                               string.Join(", ", skipped.Select(kv => $"f1={kv.Key:X2} x{kv.Value}")));
    }

    /// <summary>How selecting a pin hands it to the game's own move/rotate controls.</summary>
    public ActivationMode Mode { get; set; } = ActivationMode.Repreview;

    /// <summary>Selects how a pin is made the game's active preview.</summary>
    public void Activate(Pin pin)
    {
        switch (Mode)
        {
            case ActivationMode.Repreview:
                Repreview(pin);
                break;
            case ActivationMode.SwapReferences:
                SwapReferences(pin);
                break;
        }
    }

    /// <summary>
    /// Makes <paramref name="pin"/> active by asking the game to preview its item again (repeating the
    /// SetData call the game made for it). The game builds a fully working preview; when it appears it is
    /// moved to the pin's position, takes the pin's place in the list, and the old copy is freed.
    /// Only while a preview is open.
    /// </summary>
    private void Repreview(Pin pin)
    {
        Plugin.Framework.RunOnFrameworkThread(() =>
        {
            if (!pins.Contains(pin) || !IsAlive(pin) || pendingPin != null)
                return;

            var agent = AgentProbe.Agent;
            var current = agent == null ? 0 : *(nint*)(agent + AgentProbe.ModelPointerOffset);
            if (current == 0)
            {
                LastMessage = "Open a preview first.";
                return;
            }

            if (current == pin.Instance)
                return;

            if (pin.Source is not { } source)
            {
                LastMessage = $"{pin.Name}: no preview data recorded.";
                return;
            }

            pendingPin = pin;
            pendingPosition = ReadPosition(pin);
            pendingYaw = ReadYaw(pin);
            pendingStain = ReadStain(pin);
            pendingTick = Environment.TickCount64;
            Plugin.Log.Information($"PreviewLimit: before re-preview of {pin.Name}: {DescribeSlots()}");

            var ok = tracker.CallSetData(source);
            LastMessage = $"Re-preview {pin.Name}: SetData -> {ok}, dye {pendingStain}";
            Plugin.Log.Information($"PreviewLimit: {LastMessage} ({source})");
            if (!ok)
                pendingPin = null;
        });
    }

    /// <summary>
    /// Makes <paramref name="pin"/> the game's current preview so its own move/rotate controls act on
    /// it: every known reference to the current preview is pointed at the pin, and the agent's
    /// transform is set to the pin's so the controls start from where it is.
    /// The previously active instance stays in the list, owned by us.
    /// Only works while a preview is open (the agent has a model).
    /// </summary>
    private void SwapReferences(Pin pin)
    {
        Plugin.Framework.RunOnFrameworkThread(() =>
        {
            if (!pins.Contains(pin) || !IsAlive(pin))
                return;

            var agent = AgentProbe.Agent;
            if (agent == null)
                return;

            var current = *(nint*)(agent + AgentProbe.ModelPointerOffset);
            if (current == 0 || current == pin.Instance)
                return;

            // Both now live outside the game's normal lifecycle: block any release the game attempts.
            if (tracked.TryGetValue(current, out var outgoing))
                outgoing.Owned = true;
            pin.Owned = true;

            *(Vector3*)(agent + AgentProbe.TransformOffset) = ReadPosition(pin);
            *(float*)(agent + AgentProbe.TransformOffset + 0x10) = ReadYaw(pin);

            var swapped = ReplaceReferences(current, pin.Instance);
            LastMessage = $"Activated {pin.Name} ({swapped} refs).";
        });
    }

    /// <summary>
    /// Places where the game references its current preview instance (found with RefScanner):
    /// agent +0x288, the placement/move controller's fields (see PlacementController),
    /// [LayoutWorld+0x40]+0x38 / +0x88, and [[LayoutWorld+0x40]+0x1D0]+0x0.
    /// </summary>
    private static List<RefSlot> ReferenceSlots()
    {
        var slots = new List<RefSlot>();

        var agent = AgentProbe.Agent;
        if (agent != null)
            slots.Add(new RefSlot((nint)(agent + AgentProbe.ModelPointerOffset), 0));

        PlacementController.AddSlots(slots);

        // Reverse-engineered pointers can hold garbage in some states (seen in a yard), so every hop is
        // read safely, and a slot is only listed when its address is readable.
        var world = LayoutWorld.Instance();
        if (world != null)
        {
            var obj = SafeMemory.ReadOrZero((nint)world + 0x40);
            if (obj != 0)
            {
                slots.Add(new RefSlot(obj + 0x38, 0));
                slots.Add(new RefSlot(obj + 0x88, 0));

                // +0x1D0 points to a list whose first entry is the active preview. If this one is left
                // on the old model, the game clears the placement controller's reference
                // ([IndoorTerritory+0x12818]+0x5B0) and the move controls switch off.
                var list = SafeMemory.ReadOrZero(obj + 0x1D0);
                if (list != 0)
                    slots.Add(new RefSlot(list, 0));
            }
        }

        slots.RemoveAll(slot => !SafeMemory.TryRead(slot.Address, out _));
        return slots;
    }

    /// <summary>Points every reference slot that holds <paramref name="from"/> at <paramref name="to"/>.</summary>
    private static int ReplaceReferences(nint from, nint to)
    {
        var count = 0;
        foreach (var slot in ReferenceSlots())
        {
            if (!slot.Holds(from))
                continue;

            if (slot.Set(to))
                count++;
        }

        return count;
    }

    public void ClearHookLog() => hookLog.Clear();

    /// <summary>The vtable is still the one we saw first (freed or reused memory usually breaks this).</summary>
    public static bool IsAlive(Pin pin) => SafeMemory.ReadOrZero(pin.Instance) == pin.Vtable;

    public static Vector3 ReadPosition(Pin pin)
        => ((SharedGroupLayoutInstance*)pin.Instance)->Transform.Translation;

    /// <summary>The dye picked for this instance (index into the object stain table), 0 for its default.</summary>
    public static byte ReadStain(Pin pin)
    {
        var info = ((SharedGroupLayoutInstance*)pin.Instance)->StainInfo;
        return info == null ? (byte)0 : info->ChosenStainIndex;
    }

    /// <summary>
    /// Whether the item can be dyed: its preview supports stains, and (when the agent's row id is the
    /// item's id, checked by name) the item has a dye channel.
    /// </summary>
    public static bool CanDye(Pin pin)
    {
        if (!IsAlive(pin) || ((SharedGroupLayoutInstance*)pin.Instance)->StainInfo == null)
            return false;

        var items = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        if (items.TryGetRow(pin.RowId, out var item) && item.Name.ExtractText() == pin.Name)
            return item.DyeCount > 0;

        return true;
    }

    /// <summary>Dyes a pin (0 = its default dye). A later re-preview keeps it.</summary>
    public void SetStain(Pin pin, byte stain)
    {
        Plugin.Framework.RunOnFrameworkThread(() =>
        {
            if (!pins.Contains(pin) || !IsAlive(pin))
                return;

            ApplyStain(pin, stain);
            if (holdPin == pin)
                holdStain = stain;
        });
    }

    /// <summary>Dyes the instance; 0 restores its default dye.</summary>
    private static void ApplyStain(Pin pin, byte stain)
    {
        var instance = (SharedGroupLayoutInstance*)pin.Instance;
        if (instance->StainInfo == null)
            return;

        instance->TryApplyStain(stain);
    }

    /// <summary>Yaw in radians, assuming the rotation is around the vertical axis only (true for furniture).</summary>
    public static float ReadYaw(Pin pin)
    {
        var q = ((SharedGroupLayoutInstance*)pin.Instance)->Transform.Rotation;
        var yaw = 2f * MathF.Atan2(q.Y, q.W);

        // q and -q are the same rotation; keep the angle in [-pi, pi].
        if (yaw > MathF.PI)
            yaw -= 2f * MathF.PI;
        else if (yaw < -MathF.PI)
            yaw += 2f * MathF.PI;

        return yaw;
    }

    public static string ReadFlags(Pin pin)
    {
        var inst = (ILayoutInstance*)pin.Instance;
        return $"f1={inst->Flags1:X2} f2={inst->Flags2:X2} f3={inst->Flags3:X2}";
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnFrameworkUpdate;
        tracker.SetDataCalled -= OnSetDataCalled;
        Plugin.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Plugin.ClientState.TerritoryChanged -= OnTerritoryChangedCleanup;

        // Don't leave orphaned instances behind when the plugin unloads.
        if (pins.Count > 0 || handedBack.Count > 0)
        {
            Plugin.Framework.RunOnFrameworkThread(() =>
            {
                foreach (var pin in pins.ToArray())
                    RemoveEntry(pin);
                ForgetHandedBack();
            }).Wait(TimeSpan.FromSeconds(5));
        }

        dtorHook?.Dispose();
        deinitHook?.Dispose();
        destroyPrimaryHook?.Dispose();
        setActiveHook?.Dispose();
        selectItemHook?.Dispose();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        // Release owned pins once, as soon as a zone change or logout starts, while the layout still
        // exists. The game doesn't know about them, so their models would otherwise stay in the scene
        // until the game is closed. After that, don't touch game memory until the next area is loaded:
        // the housing territory and layout are being torn down.
        if (IsLeaving())
        {
            if (!leaving)
            {
                leaving = true;
                if (pins.Count > 0 || handedBack.Count > 0)
                    Plugin.Log.Information($"PreviewLimit: leaving the area, releasing {pins.Count} pinned preview(s).");

                foreach (var leavingPin in pins.ToArray())
                    RemoveEntry(leavingPin);
                ForgetHandedBack();
                pendingPin = null;
                holdPin = null;
            }

            return;
        }

        leaving = false;

        var now = Environment.TickCount64;

        if (pendingPin != null && now - pendingTick > PendingWindowMs)
        {
            LastMessage = $"Re-preview of {pendingPin.Name} was not detected.";
            Plugin.Log.Warning($"PreviewLimit: {LastMessage} {DescribeSlots()}");
            pendingPin = null;
        }

        HoldPlacement(now);

        // Preview mode is the catalog preview agent being active (Show/Hide). The model only appears
        // once an item is spawned, so it can't be used to detect entering preview mode.
        var agentInterface = (AgentInterface*)AgentHousingCatalogPreview.Instance();
        var previewActive = agentInterface != null && agentInterface->IsAgentActive();
        if (previewActive && !previewWasOpen)
        {
            PreviewOpened?.Invoke();
        }
        else if (!previewActive && previewWasOpen)
        {
            // The preview window closed: unpinned entries go with it.
            RemoveUnpinned();
            PreviewClosed?.Invoke();
        }

        previewWasOpen = previewActive;

        var ptr = FindCurrentPreview();
        if (ptr == 0)
            return;

        if (tracked.TryGetValue(ptr, out var existing))
        {
            // Live entry: the name may arrive a little after the model. Only take it while the agent
            // still shows the item this entry was created for.
            if (!existing.Owned && !existing.Discard && AgentProbe.ReadUInt(AgentProbe.RowIdOffset) == existing.RowId)
                existing.Name = AgentProbe.ReadName();
            return;
        }

        var vtable = SafeMemory.ReadOrZero(ptr);
        if (vtable == 0)
            return;

        EnsureHooks(vtable);

        // The allocator reused a freed address for this new preview.
        released.Remove(ptr);


        // A previous live preview the game did not release (possible after our own SetData call)
        // is no longer the game's: it is ours now.
        foreach (var p in pins)
        {
            if (!p.Owned && !p.Discard)
                p.Owned = true;
        }

        // The new instance is the game's current preview now. When the preview was started by our own
        // SetData call, the game skipped its usual release of the previous one, so some of its references
        // can still point at an older pin. Point them at the current preview; otherwise that pin counts
        // as "in use by the game" and can never be freed.
        var redirected = 0;
        foreach (var p in pins)
            redirected += ReplaceReferences(p.Instance, ptr);

        if (redirected > 0)
            Plugin.Log.Information($"PreviewLimit: redirected {redirected} stale game reference(s) to the new preview 0x{ptr:X}.");

        var pin = new Pin(ptr, vtable)
        {
            Name = AgentProbe.ReadName(),
            RowId = AgentProbe.ReadUInt(AgentProbe.RowIdOffset),
            Keep = AutoPin,
        };
        // A SetData call (by the game, e.g. a new catalog preview) after our re-preview that isn't ours
        // means this new instance is that item, not the re-preview.
        var otherSetData = pendingPin != null && lastSetData is { } last && lastSetDataTick >= pendingTick && last != pendingPin.Source;

        if (lastSetData is { } args && (now - lastSetDataTick < LinkWindowMs || (pendingPin != null && args == pendingPin.Source)))
            pin.Source = args;
        lastSetData = null;

        var index = pins.Count;
        if (pendingPin is { } replaced && !otherSetData && now - pendingTick < PendingWindowMs && pins.Contains(replaced))
        {
            if (now - pendingTick > LinkWindowMs)
                Plugin.Log.Information($"PreviewLimit: re-preview of {replaced.Name} showed up late, after {now - pendingTick} ms.");

            // Our re-preview: the new preview stands in for the pin it replaces.
            pin.Name = replaced.Name;
            pin.RowId = replaced.RowId;
            pin.Source ??= replaced.Source;
            pin.Keep = replaced.Keep;
            index = pins.IndexOf(replaced);
            PlaceLive(pin, pendingPosition, pendingYaw);

            // SetData only carries the catalog's default dye; reapply the one picked for the old copy.
            ApplyStain(pin, pendingStain);

            // The game may still set its own spawn position (in front of the player) after this frame.
            holdPin = pin;
            holdPosition = pendingPosition;
            holdYaw = pendingYaw;
            holdStain = pendingStain;
            holdUntil = now + HoldMs;
            holdSteadyFrames = 0;

            // The game keeps a pointer to the copy it previewed before and releases it again on a later
            // preview (seen in testing, after we had already freed it). So hide it and let the game free it.
            replaced.Owned = false;
            DiscardLive(replaced);
            LastMessage = $"Re-previewed {replaced.Name}: old copy hidden, handed back to the game.";
            Plugin.Log.Information($"PreviewLimit: {LastMessage} old=0x{replaced.Instance:X} new=0x{ptr:X}");
            index = Math.Min(index, pins.Count);
        }

        pendingPin = null;

        pins.Insert(index, pin);
        tracked[ptr] = pin;

        // Like the vanilla preview: previewing something else drops every unpinned item.
        foreach (var other in pins.ToArray())
        {
            if (other != pin && !other.Keep)
                RemoveEntry(other);
        }

        PinAdded?.Invoke(pin);
    }

    /// <summary>
    /// The game's current preview instance. Normally agent +0x288. A preview started by our own SetData
    /// call does not update the agent, only the placement controller / layout slots, so while a
    /// re-preview is pending those are checked for an instance we don't know yet (same vtable as every
    /// preview). Found there, it is also written to the agent so both agree.
    /// </summary>
    private nint FindCurrentPreview()
    {
        var agent = AgentProbe.Agent;
        if (agent == null)
            return 0;

        var agentSlot = (nint*)(agent + AgentProbe.ModelPointerOffset);
        var ptr = *agentSlot;

        // Only for our own re-preview: other slots can hold stale pointers. The agent slot can be 0 at
        // this point (the game released the current preview just before), so search regardless.
        if (pendingPin == null || hookedVtable == 0)
            return ptr;

        foreach (var slot in ReferenceSlots())
        {
            var candidate = slot.Target();
            if (candidate == 0 || candidate == ptr || tracked.ContainsKey(candidate) || released.Contains(candidate))
                continue;

            if (SafeMemory.ReadOrZero(candidate) != hookedVtable)
                continue;

            Plugin.Log.Information($"PreviewLimit: new preview 0x{candidate:X} found outside the agent; updating agent +0x288.");
            *agentSlot = candidate;
            return candidate;
        }

        return ptr;
    }

    /// <summary>Keeps a freshly re-previewed instance at its pin's position for a short time.</summary>
    private void HoldPlacement(long now)
    {
        if (holdPin == null)
            return;

        if (!pins.Contains(holdPin) || !IsAlive(holdPin))
        {
            holdPin = null;
            return;
        }

        if (now > holdUntil)
        {
            EndHold();
            return;
        }

        // Only step in when the game moved it (to its spawn point in front of the player). Writing the
        // transform every frame fights the vanilla controls, which take the item a moment after it spawns.
        var drift = Vector3.Distance(ReadPosition(holdPin), holdPosition);
        var turn = MathF.Abs(MathF.IEEERemainder(ReadYaw(holdPin) - holdYaw, 2f * MathF.PI));
        if (drift > 0.01f || turn > 0.01f)
        {
            PlaceLive(holdPin, holdPosition, holdYaw);
            holdSteadyFrames = 0;
        }
        else if (++holdSteadyFrames >= HoldSteadyFrames)
        {
            // It stayed put: the game is done spawning it; hand it over to the vanilla controls.
            EndHold();
            return;
        }

        if (ReadStain(holdPin) != holdStain)
            ApplyStain(holdPin, holdStain);
    }

    /// <summary>
    /// Whether a re-previewed item is selected for the vanilla controls once it sits in its spot, as if
    /// clicked. Only in Rotate mode: in Move mode a selected item follows the cursor.
    /// </summary>
    public bool AutoSelect { get; set; } = true;

    /// <summary>Raised (framework thread) after a re-previewed item was selected for the vanilla controls.</summary>
    public event Action<Pin>? ItemSelected;

    private void EndHold()
    {
        var pin = holdPin;
        holdPin = null;

        if (!AutoSelect || pin == null || !pins.Contains(pin) || !IsAlive(pin))
            return;

        if (HousingSelection.Mode() != HousingSelection.LayoutMode.Rotate || HousingSelection.ActiveItem() == pin.Instance)
            return;

        if (HousingSelection.Select(pin.Instance))
        {
            Plugin.Log.Information($"PreviewLimit: selected {pin.Name} for rotating (state {HousingSelection.State()}).");
            ItemSelected?.Invoke(pin);
        }
    }

    // Frames the re-previewed item must stay in place before the hold ends early.
    private const int HoldSteadyFrames = 5;
    private int holdSteadyFrames;

    private void OnSetDataCalled(SetDataArgs args)
    {
        lastSetData = args;
        lastSetDataTick = Environment.TickCount64;
    }

    /// <summary>Puts the live preview at a position: the instance and the agent's transform, which the game's controls use.</summary>
    private static void PlaceLive(Pin pin, Vector3 position, float yaw)
    {
        var agent = AgentProbe.Agent;
        if (agent != null)
        {
            *(Vector3*)(agent + AgentProbe.TransformOffset) = position;
            *(float*)(agent + AgentProbe.TransformOffset + 0x10) = yaw;
        }

        var transform = ((SharedGroupLayoutInstance*)pin.Instance)->Transform;
        transform.Translation = position;
        transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        ((ILayoutInstance*)pin.Instance)->SetTransform(&transform);
    }

    private static bool IsLeaving()
    {
        var condition = Plugin.Condition;
        return condition[ConditionFlag.BetweenAreas]
               || condition[ConditionFlag.BetweenAreas51]
               || condition[ConditionFlag.LoggingOut];
    }

    private void OnTerritoryChanged(uint territoryType)
    {
        if (pins.Count == 0)
            return;

        // Fallback only: pins should already be released when the zone change started.
        // The old zone's layout is gone now, so calling Dtor could touch freed memory.
        Plugin.Log.Warning($"PreviewLimit: zone changed with {pins.Count} pinned preview(s) still held; dropping them.");
        pins.Clear();
        tracked.Clear();
    }

    private void OnTerritoryChangedCleanup(uint territoryType)
    {
        // The old zone (and any hidden references into it) is gone.
        released.Clear();
    }

    private void EnsureHooks(nint vtable)
    {
        if (hookedVtable != 0)
            return;

        hookedVtable = vtable;
        var functions = (nint*)vtable;

        try
        {
            dtorHook = Plugin.GameInterop.HookFromAddress<DtorDelegate>(functions[VfDtor], DtorDetour);
            deinitHook = Plugin.GameInterop.HookFromAddress<VoidDelegate>(functions[VfDeinit], DeinitDetour);
            destroyPrimaryHook = Plugin.GameInterop.HookFromAddress<VoidDelegate>(functions[VfDestroyPrimary], DestroyPrimaryDetour);
            setActiveHook = Plugin.GameInterop.HookFromAddress<SetActiveDelegate>(functions[VfSetActive], SetActiveDetour);

            dtorHook.Enable();
            deinitHook.Enable();
            destroyPrimaryHook.Enable();
            setActiveHook.Enable();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "PreviewLimit: failed to hook layout instance functions.");
        }
    }

    /// <summary>
    /// The game is releasing <paramref name="self"/>. Returns true when the call must be blocked:
    /// the entry is ours already, or it is the outgoing live preview and auto-pin keeps it.
    /// </summary>
    private bool OnGameRelease(nint self)
    {
        if (self == releasing)
            return false;

        if (released.Contains(self))
            return true;

        if (!tracked.TryGetValue(self, out var pin))
            return false;

        if (pin.Owned)
            return true;

        // Every outgoing preview stays while the preview window is open; unpinned ones are removed
        // when it closes (RemoveUnpinned).
        if (!pin.Discard)
        {
            pin.Owned = true;
            Plugin.Log.Information($"PreviewLimit: kept {pin.Name} (row {pin.RowId}, pinned={pin.Keep}) 0x{self:X}");
            return true;
        }

        // Not kept: let the game free it and drop the entry.
        Forget(pin);
        handedBack.Remove(pin);
        return false;
    }

    // Detours: fast path for every other SharedGroupLayoutInstance in the game.

    private nint DtorDetour(nint self, byte freeFlags)
    {
        if (OnGameRelease(self))
        {
            Log("Dtor", self, $"freeFlags={freeFlags}");
            return self;
        }

        return dtorHook!.Original(self, freeFlags);
    }

    private void DeinitDetour(nint self)
    {
        if (OnGameRelease(self))
        {
            Log("Deinit", self, string.Empty);
            return;
        }

        deinitHook!.Original(self);
    }

    private void DestroyPrimaryDetour(nint self)
    {
        if (self != releasing && tracked.TryGetValue(self, out var pin) && pin.Owned)
        {
            Log("DestroyPrimary", self, string.Empty);
            return;
        }

        destroyPrimaryHook!.Original(self);
    }

    private void SetActiveDetour(nint self, byte active)
    {
        // Owned pins stay visible; handed-back ones stay hidden (re-activating one made a ghost).
        if (self != releasing && tracked.TryGetValue(self, out var pin) &&
            ((active == 0 && pin.Owned) || (active != 0 && pin.Discard)))
        {
            Log("SetActive", self, $"active={active != 0}");
            return;
        }

        setActiveHook!.Original(self, active);
    }

    private void Log(string function, nint self, string details)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {function}(0x{self:X}) {details} -> BLOCKED";
        hookLog.Add(line);
        if (hookLog.Count > MaxLog)
            hookLog.RemoveAt(0);

        Plugin.Log.Debug($"PreviewLimit: {line}");
    }

    /// <summary>
    /// Removes a pin from the list. A pin the game still references (the active preview) is never
    /// freed here: the game reads it every frame, and freeing it or clearing those references crashed
    /// the game. It is handed back instead: hidden, and released by the game itself when the preview
    /// moves on or closes (also after the plugin unloads, through the unhooked functions).
    /// </summary>
    private void RemoveEntry(Pin pin)
    {
        if (!pin.Owned || IsReferencedByGame(pin.Instance))
        {
            pin.Owned = false;
            DiscardLive(pin);
            return;
        }

        Forget(pin);
        Release(pin);
    }

    private static bool IsReferencedByGame(nint instance)
    {
        foreach (var slot in ReferenceSlots())
        {
            if (slot.Holds(instance))
                return true;
        }

        return false;
    }

    private void Forget(Pin pin)
    {
        pins.Remove(pin);
        tracked.Remove(pin.Instance);
    }

    /// <summary>
    /// The game still owns (or references) this instance: hide it now, drop it from the list, and let
    /// the game free it normally when the preview moves on.
    /// </summary>
    private void DiscardLive(Pin pin)
    {
        pin.Discard = true;
        pins.Remove(pin);

        // Stays in `tracked` so a later frame doesn't re-add it; OnGameRelease forgets it on release.
        if (IsAlive(pin) && setActiveHook != null)
            setActiveHook.Original(pin.Instance, 0);

        if (!handedBack.Contains(pin))
            handedBack.Add(pin);
    }

    /// <summary>
    /// Stops tracking handed-back instances (leaving the area, unloading). The game releases them
    /// itself; from now on its calls go through unblocked.
    /// </summary>
    private void ForgetHandedBack()
    {
        foreach (var pin in handedBack)
            tracked.Remove(pin.Instance);
        handedBack.Clear();
    }

    /// <summary>
    /// Frees an owned pin the way the game would: Deinit, then Dtor(1).
    /// Only for pins no game reference points at (see <see cref="RemoveEntry"/>).
    /// </summary>
    private void Release(Pin pin)
    {
        if (!IsAlive(pin))
        {
            Plugin.Log.Warning($"PreviewLimit: pin 0x{pin.Instance:X} no longer looks alive; not destroying.");
            return;
        }

        // Our own Deinit/Dtor calls go through the hooks too; let them pass.
        releasing = pin.Instance;
        try
        {
            var instance = (ILayoutInstance*)pin.Instance;
            instance->Deinit();
            instance->Dtor(1);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"PreviewLimit: failed to destroy pinned preview 0x{pin.Instance:X}.");
        }
        finally
        {
            releasing = 0;
        }

        // Only now block late releases from the game's hidden reference.
        released.Add(pin.Instance);
    }

    public enum ActivationMode
    {
        Off,
        SwapReferences,
        Repreview,
    }

    /// <summary>
    /// A game field that references the current preview. It holds the instance address plus
    /// <paramref name="Delta"/> (some fields point into the object rather than at its start).
    /// </summary>
    public readonly record struct RefSlot(nint Address, int Delta)
    {
        public bool Holds(nint instance) => SafeMemory.TryRead(Address, out var value) && value == instance + Delta;

        public bool Set(nint instance) => SafeMemory.TryWrite(Address, instance + Delta);

        /// <summary>The instance this field points at, or 0 when empty or unreadable.</summary>
        public nint Target()
        {
            var value = SafeMemory.ReadOrZero(Address);
            return value == 0 ? 0 : value - Delta;
        }
    }

    public sealed class Pin(nint instance, nint vtable)
    {
        public nint Instance { get; } = instance;
        public nint Vtable { get; } = vtable;
        public uint RowId { get; set; }

        /// <summary>The SetData call that created this preview; repeating it previews the item again.</summary>
        public SetDataArgs? Source { get; set; }
        public string Name { get; set; } = string.Empty;

        /// <summary>Pinned: stays when another item is previewed or the preview window closes.</summary>
        public bool Keep { get; set; }

        /// <summary>False while the game still owns it as the current preview.</summary>
        public bool Owned { get; set; }

        /// <summary>Removed by the user while still live; let the game free it.</summary>
        public bool Discard { get; set; }

    }
}
