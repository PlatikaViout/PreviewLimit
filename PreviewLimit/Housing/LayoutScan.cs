using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using System;
using System.Collections.Generic;
using System.Text;

namespace PreviewLimit.Housing;

/// <summary>
/// Research helper for ghosts: lists every instance in the room's layout that has the preview's vtable
/// (SharedGroupLayoutInstance), and says what each one is: placed furniture, one of our pins, a
/// handed-back copy, the game's current preview, or something we don't know (a ghost candidate).
/// </summary>
public static unsafe class LayoutScan
{
    public sealed record Entry(nint Instance, string Kind, string Description, System.Numerics.Vector3 Position, string Flags);

    /// <summary>What the last scan saw: map sizes, vtables, and whether furniture and pins are in the map.</summary>
    public static string LastSummary { get; private set; } = string.Empty;

    public static List<Entry> Scan(nint previewVtable, Func<nint, string?> describeTracked, IReadOnlyCollection<nint> trackedInstances, IReadOnlyCollection<nint> heapHits)
    {
        var result = new List<Entry>();
        var sb = new StringBuilder();
        var world = LayoutWorld.Instance();
        if (world == null || world->ActiveLayout == null)
        {
            LastSummary = "No active layout.";
            return result;
        }

        var furniture = FurnitureInstances();

        // Preview copies are SharedGroupLayoutInstances like placed furniture: take every vtable either uses.
        var vtables = new HashSet<nint>();
        if (previewVtable != 0)
            vtables.Add(previewVtable);
        foreach (var f in furniture)
        {
            var vt = SafeMemory.ReadOrZero(f);
            if (vt != 0)
                vtables.Add(vt);
        }

        sb.AppendLine($"preview vtable 0x{previewVtable:X}{(previewVtable == 0 ? " (preview something once after loading)" : string.Empty)}; " +
                      $"{furniture.Count} furniture instances, vtables: {string.Join(", ", ShortVtables(vtables))}");

        var seen = new HashSet<nint>();
        var types = new List<string>();
        foreach (var pair in world->ActiveLayout->InstancesByType)
        {
            var map = pair.Item2.Value;
            if (map == null)
                continue;

            var count = 0;
            foreach (var inner in *map)
            {
                count++;
                var instance = (nint)inner.Item2.Value;
                if (instance == 0 || !seen.Add(instance) || !vtables.Contains(SafeMemory.ReadOrZero(instance)))
                    continue;

                // The zone's own layout (walls, floors of the house shell): never ours.
                var sg = (SharedGroupLayoutInstance*)instance;
                var tracked = describeTracked(instance);
                result.Add(new Entry(instance, tracked != null ? "plugin" : "zone", tracked ?? string.Empty, sg->Transform.Translation, Flags(sg)));
            }

            types.Add($"{pair.Item1}:{count}");
        }

        var furnitureInMap = 0;
        foreach (var f in furniture)
            if (seen.Contains(f))
                furnitureInMap++;

        var pinsInMap = 0;
        foreach (var t in trackedInstances)
            if (seen.Contains(t))
                pinsInMap++;

        sb.AppendLine($"layout map: {seen.Count} instances ({string.Join(" ", types)})");
        sb.AppendLine($"furniture in the map: {furnitureInMap}/{furniture.Count}; plugin copies in the map: {pinsInMap}/{trackedInstances.Count}");
        AddHeapHits(sb, result, furniture, seen, describeTracked, heapHits, vtables);
        LastSummary = sb.ToString();
        return result;
    }

    private static string Flags(SharedGroupLayoutInstance* sg) => $"f1={sg->Flags1:X2} f2={sg->Flags2:X2} f3={sg->Flags3:X2}";

    /// <summary>
    /// Furniture isn't in the layout map, so the heap was searched for the vtable (<see cref="MemoryScan"/>).
    /// Every hit that isn't placed furniture, ours, or the zone's is a ghost candidate. The candidate's
    /// layout pointer is compared with the furniture's, as a sanity check.
    /// </summary>
    private static void AddHeapHits(StringBuilder sb, List<Entry> result, HashSet<nint> furniture, HashSet<nint> seen,
                                    Func<nint, string?> describeTracked, IReadOnlyCollection<nint> heapHits, HashSet<nint> vtables)
    {
        var layouts = new Dictionary<nint, int>();
        foreach (var f in furniture)
        {
            var layout = (nint)((ILayoutInstance*)f)->Layout;
            layouts[layout] = layouts.GetValueOrDefault(layout) + 1;
        }

        var furnitureHits = 0;
        foreach (var hit in heapHits)
        {
            if (furniture.Contains(hit))
            {
                furnitureHits++;
                continue;
            }

            if (seen.Contains(hit) || !vtables.Contains(SafeMemory.ReadOrZero(hit)))
                continue;

            var sg = (SharedGroupLayoutInstance*)hit;
            var layout = (nint)((ILayoutInstance*)hit)->Layout;
            var tracked = describeTracked(hit);
            var note = layouts.ContainsKey(layout) ? "same layout as furniture" : $"layout 0x{layout:X}";
            result.Add(new Entry(hit, tracked != null ? "plugin" : "UNKNOWN", $"{tracked} {note}".Trim(), sg->Transform.Translation, Flags(sg)));
        }

        sb.AppendLine($"heap hits for the vtable: {heapHits.Count} ({furnitureHits} placed furniture, {seen.Count} zone layout entries checked); " +
                      $"furniture layouts: {string.Join(", ", LayoutText(layouts))}");
    }

    private static IEnumerable<string> LayoutText(Dictionary<nint, int> layouts)
    {
        foreach (var (layout, count) in layouts)
            yield return $"0x{layout:X} x{count}";
    }

    /// <summary>The vtable placed furniture uses (the same as preview copies), or 0. Framework thread.</summary>
    public static nint FurnitureVtable()
    {
        foreach (var f in FurnitureInstances())
        {
            var vt = SafeMemory.ReadOrZero(f);
            if (vt != 0)
                return vt;
        }

        return 0;
    }

    private static IEnumerable<string> ShortVtables(HashSet<nint> vtables)
    {
        foreach (var v in vtables)
            yield return $"0x{v:X}";
    }

    /// <summary>The layout instances of the placed furniture (indoor or yard).</summary>
    public static HashSet<nint> FurnitureInstances()
    {
        var set = new HashSet<nint>();
        var manager = HousingManager.Instance();
        if (manager == null)
            return set;

        HousingObjectManager* objects = null;
        if (manager->IndoorTerritory != null)
            objects = &manager->IndoorTerritory->FurnitureManager.ObjectManager;
        else if (manager->OutdoorTerritory != null)
            objects = &manager->OutdoorTerritory->FurnitureManager.ObjectManager;

        if (objects == null)
            return set;

        foreach (var ptr in objects->ObjectArray.Objects)
        {
            var obj = (FFXIVClientStructs.FFXIV.Client.Game.Object.HousingObject*)ptr.Value;
            if (obj != null && obj->SharedGroupLayoutInstance != null)
                set.Add((nint)obj->SharedGroupLayoutInstance);
        }

        return set;
    }

    public static string Format(List<Entry> entries)
    {
        var sb = new StringBuilder();
        var furniture = 0;
        foreach (var e in entries)
        {
            if (e.Kind == "furniture")
            {
                furniture++;
                continue;
            }

            sb.AppendLine($"{e.Kind,-8} 0x{e.Instance:X} {e.Description} {e.Flags} pos=({e.Position.X:F2}, {e.Position.Y:F2}, {e.Position.Z:F2})");
        }

        sb.Insert(0, $"{LastSummary}{entries.Count} preview-type instances, {furniture} of them placed furniture.\n");
        return sb.ToString();
    }
}
