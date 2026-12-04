using System.Threading.Tasks;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using PreviewLimit.Housing;
using System;
using System.Linq;
using System.Numerics;

namespace PreviewLimit.UI;

public sealed unsafe class PreviewDebugWindow : Window, IDisposable
{
    private readonly PreviewTracker tracker;
    private readonly SnapshotDiff snapshotDiff;
    private readonly AgentProbe agentProbe = new();
    private readonly PreviewPinner pinner;
    private readonly AgentEventLogger agentEvents;
    private string refScanResult = string.Empty;

    public PreviewDebugWindow(PreviewTracker tracker, SnapshotDiff snapshotDiff, PreviewPinner pinner, AgentEventLogger agentEvents)
        : base("PreviewLimit Research")
    {
        this.tracker = tracker;
        this.snapshotDiff = snapshotDiff;
        this.pinner = pinner;
        this.agentEvents = agentEvents;

        Size = new Vector2(620, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void Dispose() { }

    // Research logging costs a little every frame, so it only runs while this window is open.
    public override void OnOpen()
    {
        tracker.RecordState = true;
        agentEvents.Enabled = true;
    }

    public override void OnClose()
    {
        tracker.RecordState = false;
        agentEvents.Enabled = false;
    }

    public override void Draw()
    {
        ImGui.TextColored(
            tracker.IsHooked ? new Vector4(0.4f, 1f, 0.4f, 1f) : new Vector4(1f, 0.4f, 0.4f, 1f),
            tracker.IsHooked ? "SetData hook active" : "SetData hook NOT active (check /xllog)");

        var state = tracker.ReadState();

        DrawHeader("Preview slots");
        if (!state.InHousingTerritory)
            ImGui.TextDisabled("Not in a housing territory.");

        DrawSlot("Indoor", state.Indoor);
        DrawSlot("Outdoor", state.Outdoor);

        DrawHeader("Housing objects (indoor)");
        DrawObject("Moving", state.Moving);
        DrawObject("Hovered", state.Hovered);
        DrawObject("Targeted", state.Targeted);

        DrawAgentEvents();
        DrawPins();
        DrawAgentProbe();
        DrawSnapshotDiff();

        DrawHeader("Events (SetData calls + state changes)");
        var log = tracker.LogToPluginLog;
        if (ImGui.Checkbox("Also write to /xllog", ref log))
            tracker.LogToPluginLog = log;

        ImGui.SameLine();
        if (ImGui.Button("Clear"))
            tracker.ClearEvents();

        ImGui.SameLine();
        if (ImGui.Button("Copy all"))
            ImGui.SetClipboardText(string.Join("\n", tracker.Events.Select(e => $"{e.Time:HH:mm:ss.fff} {e}")));

        using (var child = ImRaii.Child("events", new Vector2(0, 0), true))
        {
            if (child)
            {
                var events = tracker.Events;
                for (var i = events.Count - 1; i >= 0; i--)
                {
                    var evt = events[i];
                    ImGui.TextWrapped($"{evt.Time:HH:mm:ss} {evt}");
                }
            }
        }
    }

    private void DrawAgentEvents()
    {
        DrawHeader($"Agent events (hooked: {agentEvents.IsInstalled})");

        var enabled = agentEvents.Enabled;
        if (ImGui.Checkbox("Log##agentevents", ref enabled))
            agentEvents.Enabled = enabled;

        ImGui.SameLine();
        if (ImGui.SmallButton("Clear##agentevents"))
            agentEvents.Clear();

        ImGui.SameLine();
        if (ImGui.SmallButton("Copy##agentevents"))
            ImGui.SetClipboardText(string.Join("\n", agentEvents.Log));

        using var child = ImRaii.Child("agentevents", new Vector2(0, 140), true);
        if (!child)
            return;

        var log = agentEvents.Log;
        for (var i = log.Count - 1; i >= 0; i--)
            ImGui.TextUnformatted(log[i]);
    }

    private void DrawPins()
    {
        DrawHeader("Pins (manage them in /previewlimit)");
        ImGui.TextUnformatted($"hooks ready: {pinner.HooksReady}  auto-pin: {pinner.AutoPin}  handed back (hidden): {pinner.HandedBackCount}");

        var autoSelect = pinner.AutoSelect;
        if (ImGui.Checkbox("Select re-previewed item in Rotate mode", ref autoSelect))
            pinner.AutoSelect = autoSelect;

        ImGui.TextUnformatted(
            $"SelectItem found: {HousingSelection.Available}  mode: {HousingSelection.Mode()}  state: {HousingSelection.State()}  " +
            $"active item: 0x{HousingSelection.ActiveItem():X}");

        var mode = (int)pinner.Mode;
        ImGui.SetNextItemWidth(200);
        if (ImGui.Combo("Activate on select", ref mode, ["Off", "Swap game refs", "Re-preview item"]))
            pinner.Mode = (PreviewPinner.ActivationMode)mode;

        ImGui.TextUnformatted($"agent +0x320 now: 0x{AgentProbe.ReadPointer(AgentProbe.SelectionOffset):X}");

        if (pinner.LastMessage.Length > 0)
            ImGui.TextUnformatted(pinner.LastMessage);

        ImGui.TextUnformatted($"agent +0x288 now: 0x{AgentProbe.ReadPointer(AgentProbe.ModelPointerOffset):X}");

        foreach (var pin in pinner.Pins)
        {
            if (!PreviewPinner.IsAlive(pin))
            {
                ImGui.BulletText($"{pin.Name} 0x{pin.Instance:X}: DEAD (vtable changed)");
                continue;
            }

            var p = PreviewPinner.ReadPosition(pin);
            ImGui.BulletText(
                $"{pin.Name} (row {pin.RowId}) 0x{pin.Instance:X} alive {PreviewPinner.ReadFlags(pin)} stain={PreviewPinner.ReadStain(pin)} " +
                $"pos=({p.X:F2}, {p.Y:F2}, {p.Z:F2})");
        }

        DrawLayoutScan();

        ImGui.TextUnformatted("Calls on pinned instances:");
        ImGui.SameLine();
        if (ImGui.SmallButton("Clear##hooklog"))
            pinner.ClearHookLog();
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy##hooklog"))
            ImGui.SetClipboardText(string.Join("\n", pinner.HookLog));

        if (pinner.HookLog.Count == 0)
            ImGui.TextDisabled("  none yet");

        foreach (var line in pinner.HookLog)
            ImGui.TextUnformatted($"  {line}");
    }

    private List<LayoutScan.Entry> layoutScan = [];
    private volatile bool scanning;

    /// <summary>Finds the vtable (framework thread), searches the heap (background), then labels the hits.</summary>
    private void StartLayoutScan()
    {
        scanning = true;
        Task.Run(() =>
        {
            try
            {
                var vtable = Plugin.Framework.RunOnFrameworkThread(LayoutScan.FurnitureVtable).GetAwaiter().GetResult();
                var hits = MemoryScan.FindVtable(vtable);
                layoutScan = Plugin.Framework.RunOnFrameworkThread(() => pinner.ScanLayout(hits)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "PreviewLimit: room scan failed.");
            }
            finally
            {
                scanning = false;
            }
        });
    }

    /// <summary>Ghost hunting: lists the preview-type instances in the room that aren't placed furniture.</summary>
    private void DrawLayoutScan()
    {
        using (ImRaii.Disabled(scanning))
        {
            if (ImGui.Button(scanning ? "Scanning..." : "Scan room for preview copies"))
                StartLayoutScan();
        }

        ImGui.SameLine();
        if (ImGui.Button("Copy scan"))
            ImGui.SetClipboardText(LayoutScan.Format(layoutScan));

        if (layoutScan.Count == 0)
            return;

        // Only copies in the room's furniture layout; other hits are stale memory or other objects.
        var player = Plugin.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero;
        var candidates = layoutScan
                         .Where(e => e.Kind == "UNKNOWN" && e.Description.Contains("same layout"))
                         .OrderBy(e => Vector3.Distance(e.Position, player))
                         .ToList();

        ImGui.TextUnformatted($"{candidates.Count} unknown copies in the room (numbered in the world, nearest first):");
        var drawList = ImGui.GetForegroundDrawList();
        for (var i = 0; i < candidates.Count; i++)
        {
            var e = candidates[i];
            var instance = e.Instance;
            var distance = Vector3.Distance(e.Position, player);
            ImGui.BulletText($"#{i + 1} {distance:F1}y 0x{instance:X} {e.Flags} pos=({e.Position.X:F2}, {e.Position.Y:F2}, {e.Position.Z:F2})");
            var hovered = ImGui.IsItemHovered();

            ImGui.SameLine();
            if (ImGui.SmallButton($"Hide##{instance:X}"))
                Plugin.Framework.RunOnFrameworkThread(() => pinner.SetVisible(instance, false));
            hovered |= ImGui.IsItemHovered();

            ImGui.SameLine();
            if (ImGui.SmallButton($"Show##{instance:X}"))
                Plugin.Framework.RunOnFrameworkThread(() => pinner.SetVisible(instance, true));
            hovered |= ImGui.IsItemHovered();

            if (distance > 40 || !Plugin.GameGui.WorldToScreen(e.Position, out var screen))
                continue;

            var color = ImGui.GetColorU32(hovered ? new Vector4(1f, 0.3f, 0.3f, 1f) : new Vector4(0.3f, 0.9f, 1f, 0.9f));
            drawList.AddCircleFilled(screen, hovered ? 7f : 4f, color);
            drawList.AddText(screen + new Vector2(6, -8), color, $"#{i + 1}");
        }
    }

    private void DrawAgentProbe()
    {
        DrawHeader("AgentHousingCatalogPreview (live)");

        if (AgentProbe.Agent == null)
        {
            ImGui.TextDisabled("Agent not available.");
            return;
        }

        ImGui.TextUnformatted($"name (+0x1B0): {AgentProbe.ReadName()}");
        ImGui.TextUnformatted($"row id (+0x328): {AgentProbe.ReadUInt(AgentProbe.RowIdOffset)}");
        ImGui.TextUnformatted($"model ptr (+0x288): 0x{AgentProbe.ReadPointer(AgentProbe.ModelPointerOffset):X}");
        DrawTransform("transform (+0x230)", AgentProbe.TransformOffset);
        DrawTransform("previous (+0x2C0)", AgentProbe.PreviousTransformOffset);

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player != null)
        {
            var p = player.Position;
            ImGui.TextUnformatted($"player: pos=({p.X:F2}, {p.Y:F2}, {p.Z:F2}) rot={player.Rotation:F2}");
        }

        if (ImGui.Button("Find refs to +0x288"))
            refScanResult = RefScanner.ScanCurrentPreview();

        ImGui.SameLine();
        if (ImGui.Button("Find refs (all pins)"))
            refScanResult = RefScanner.ScanAllPins(pinner.Pins);

        ImGui.SameLine();
        ImGui.BeginDisabled(refScanResult.Length == 0);
        if (ImGui.Button("Copy refs"))
            ImGui.SetClipboardText(refScanResult);
        ImGui.EndDisabled();

        if (refScanResult.Length > 0)
        {
            using var refs = ImRaii.Child("refs", new Vector2(0, 160), true);
            if (refs)
                ImGui.TextUnformatted(refScanResult);
        }

        if (ImGui.Button("Inspect +0x288"))
            agentProbe.InspectModelPointer();

        ImGui.SameLine();
        ImGui.BeginDisabled(agentProbe.Inspection.Length == 0);
        if (ImGui.Button("Copy inspection"))
            ImGui.SetClipboardText(agentProbe.Inspection);
        ImGui.EndDisabled();

        if (agentProbe.Inspection.Length > 0)
        {
            using var child = ImRaii.Child("inspection", new Vector2(0, 160), true);
            if (child)
                ImGui.TextUnformatted(agentProbe.Inspection);
        }
    }

    private static void DrawTransform(string label, int offset)
    {
        ImGui.TextUnformatted(
            $"{label}: pos=({AgentProbe.ReadFloat(offset):F2}, {AgentProbe.ReadFloat(offset + 4):F2}, " +
            $"{AgentProbe.ReadFloat(offset + 8):F2}) rot={AgentProbe.ReadFloat(offset + 0x10):F2} " +
            $"scale={AgentProbe.ReadFloat(offset + 0x14):F2}");
    }

    private void DrawSnapshotDiff()
    {
        DrawHeader("Snapshot diff");
        ImGui.TextDisabled("1. No preview showing -> Baseline.  2. Preview showing -> Diff.");

        if (ImGui.Button("1. Baseline"))
            snapshotDiff.CaptureBaseline();

        ImGui.SameLine();
        ImGui.BeginDisabled(!snapshotDiff.HasBaseline);
        if (ImGui.Button("2. Diff"))
            snapshotDiff.CaptureAndDiff();
        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(snapshotDiff.Result.Length == 0);
        if (ImGui.Button("Copy diff"))
            ImGui.SetClipboardText(snapshotDiff.Result);
        ImGui.EndDisabled();

        if (snapshotDiff.Result.Length == 0)
            return;

        using var child = ImRaii.Child("diff", new Vector2(0, 180), true);
        if (child)
            ImGui.TextUnformatted(snapshotDiff.Result);
    }

    private static void DrawHeader(string text)
    {
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted(text);
    }

    private static void DrawSlot(string label, PreviewSlot? slot)
    {
        if (slot is not { } s)
        {
            ImGui.TextDisabled($"{label}: n/a");
            return;
        }

        if (!s.IsActive)
        {
            ImGui.TextUnformatted($"{label}: empty (0x{s.Address:X})");
            return;
        }

        ImGui.TextUnformatted(
            $"{label}: kind={s.Kind} model={s.ModelKey} category={s.HousingItemCategory} stain={s.StainId} " +
            $"pad={s.IsPadModeEnabled} item=0x{s.InventoryItem:X}");
    }

    private static void DrawObject(string label, HousingObjectInfo? obj)
    {
        if (obj is not { } o)
        {
            ImGui.TextDisabled($"{label}: none");
            return;
        }

        ImGui.TextUnformatted(
            $"{label}: 0x{o.Address:X} base={o.BaseId} index={o.FurnitureIndex} " +
            $"pos=({o.Position.X:F2}, {o.Position.Y:F2}, {o.Position.Z:F2}) rot={o.Rotation:F2}");
    }
}
