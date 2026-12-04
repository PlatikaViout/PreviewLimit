using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

namespace PreviewLimit.Housing;

/// <summary>
/// Research helper: take a snapshot without a preview, take another with a preview showing,
/// and report what changed. Used to find where the game actually keeps the previewed furnishing.
/// </summary>
public sealed unsafe class SnapshotDiff
{
    private const int MaxRegionLines = 80;

    private Snapshot? baseline;

    public bool HasBaseline => baseline != null;

    public string Result { get; private set; } = string.Empty;

    public void CaptureBaseline()
    {
        baseline = Capture();
        Result = $"Baseline captured at {baseline.Time:HH:mm:ss}: " +
                 $"{string.Join(", ", baseline.Regions.Select(r => $"{r.Key} {r.Value.Bytes.Length:X}h bytes"))}, " +
                 $"{baseline.Objects.Count} objects.";
    }

    public void CaptureAndDiff()
    {
        if (baseline == null)
        {
            Result = "Capture a baseline first.";
            return;
        }

        var current = Capture();
        var sb = new StringBuilder();
        sb.AppendLine($"Diff {baseline.Time:HH:mm:ss} -> {current.Time:HH:mm:ss}");

        foreach (var (name, now) in current.Regions)
        {
            if (!baseline.Regions.TryGetValue(name, out var before))
            {
                sb.AppendLine($"== {name}: not present in baseline");
                continue;
            }

            if (before.Address != now.Address)
            {
                sb.AppendLine($"== {name}: moved 0x{before.Address:X} -> 0x{now.Address:X}, skipped");
                continue;
            }

            DiffRegion(sb, name, before, now);
        }

        DiffObjects(sb, baseline.Objects, current.Objects);

        Result = sb.ToString();
        Plugin.Log.Information($"PreviewLimit snapshot diff:\n{Result}");
    }

    private static Snapshot Capture()
    {
        var snapshot = new Snapshot(DateTime.Now);

        var agent = AgentHousingCatalogPreview.Instance();
        if (agent != null)
            snapshot.AddRegion("AgentHousingCatalogPreview", agent, sizeof(AgentHousingCatalogPreview));

        var manager = HousingManager.Instance();
        if (manager != null)
        {
            snapshot.AddRegion("HousingManager", manager, sizeof(HousingManager));

            if (manager->IndoorTerritory != null)
            {
                // Skip FurnitureManager (0x10..0x125C0): it is huge and its LastUpdate ticks constantly.
                var start = (byte*)manager->IndoorTerritory + 0x125C0;
                snapshot.AddRegion("IndoorTerritory+125C0", start, sizeof(IndoorTerritory) - 0x125C0, 0x125C0);
            }

            if (manager->OutdoorTerritory != null)
                snapshot.AddRegion("OutdoorTerritory", manager->OutdoorTerritory, sizeof(OutdoorTerritory));

            // The placement/move controller of the current territory (indoor or yard).
            var controller = PlacementController.Controller();
            if (controller != 0)
                snapshot.AddRegion("Controller", (void*)controller, 0x1000);
        }

        foreach (var obj in Plugin.ObjectTable)
        {
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            snapshot.Objects[obj.Address] = new ObjectInfo(
                obj.ObjectKind.ToString(),
                native->BaseId,
                obj.Name.TextValue,
                obj.Position);
        }

        return snapshot;
    }

    private static void DiffRegion(StringBuilder sb, string name, Region before, Region now)
    {
        var lines = 0;
        var changed = 0;
        var header = false;

        // Compare per 8-byte word so pointers and small structs are readable.
        for (var i = 0; i + 8 <= now.Bytes.Length; i += 8)
        {
            var a = BitConverter.ToUInt64(before.Bytes, i);
            var b = BitConverter.ToUInt64(now.Bytes, i);
            if (a == b)
                continue;

            changed++;
            if (!header)
            {
                sb.AppendLine($"== {name} @0x{now.Address:X}");
                header = true;
            }

            if (lines++ < MaxRegionLines)
                sb.AppendLine($"  +0x{now.BaseOffset + i:X5}: {Hex(before.Bytes, i)} -> {Hex(now.Bytes, i)}");
        }

        if (!header)
            sb.AppendLine($"== {name}: no changes");
        else if (lines > MaxRegionLines)
            sb.AppendLine($"  ... {changed - MaxRegionLines} more changed words");
    }

    private static void DiffObjects(StringBuilder sb, Dictionary<nint, ObjectInfo> before, Dictionary<nint, ObjectInfo> now)
    {
        sb.AppendLine("== Objects");
        var any = false;

        foreach (var (addr, info) in now.Where(o => !before.ContainsKey(o.Key)))
        {
            sb.AppendLine($"  + 0x{addr:X} {info}");
            any = true;
        }

        foreach (var (addr, info) in before.Where(o => !now.ContainsKey(o.Key)))
        {
            sb.AppendLine($"  - 0x{addr:X} {info}");
            any = true;
        }

        if (!any)
            sb.AppendLine("  no objects added or removed");
    }

    // Little-endian bytes as stored in memory, e.g. "4C00FFFF00000000".
    private static string Hex(byte[] bytes, int offset)
        => Convert.ToHexString(bytes, offset, 8);

    private sealed class Snapshot(DateTime time)
    {
        public DateTime Time { get; } = time;
        public Dictionary<string, Region> Regions { get; } = [];
        public Dictionary<nint, ObjectInfo> Objects { get; } = [];

        public void AddRegion(string name, void* address, int size, int baseOffset = 0)
            => Regions[name] = new Region((nint)address, baseOffset, new ReadOnlySpan<byte>(address, size).ToArray());
    }

    private sealed record Region(nint Address, int BaseOffset, byte[] Bytes);

    private sealed record ObjectInfo(string Kind, uint BaseId, string Name, Vector3 Position)
    {
        public override string ToString()
            => $"{Kind} base={BaseId} \"{Name}\" pos=({Position.X:F2}, {Position.Y:F2}, {Position.Z:F2})";
    }
}
