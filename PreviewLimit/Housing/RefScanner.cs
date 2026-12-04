using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PreviewLimit.Housing;

/// <summary>
/// Research helper: finds where the game references the live preview instance, besides agent +0x288.
/// The game's move controls (and its release on the next preview) use such a hidden reference.
/// <para>
/// Searches known structures plus the game's writable global data for the instance pointer (and the
/// pointer to its second base at +0x30). For the structures (not globals) it also follows every
/// pointer one level deep and searches the first bytes of the pointed-to object.
/// Memory is read with ReadProcessMemory so bad pointers fail instead of crashing.
/// </para>
/// </summary>
public static unsafe class RefScanner
{
    private const int FollowBytes = 0x800;
    private const int MaxResults = 120;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint process, nint address, byte[] buffer, nint size, out nint read);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    public static string ScanCurrentPreview()
    {
        var agent = AgentProbe.Agent;
        var instance = agent == null ? 0 : *(nint*)(agent + AgentProbe.ModelPointerOffset);
        if (instance == 0)
            return "No live preview (+0x288 is null). Open a fresh preview first.";

        var targets = new Dictionary<nint, string>
        {
            [instance] = "inst",
            [instance + 0x30] = "inst+0x30",
        };

        var sb = new StringBuilder();
        sb.AppendLine($"Searching refs to 0x{instance:X} ({AgentProbe.ReadName()})");
        Scan(sb, targets, instance);

        var text = sb.ToString();
        Plugin.Log.Information($"PreviewLimit ref scan:\n{text}");
        return text;
    }

    /// <summary>
    /// Searches references to every pin at once and compares each pin's header with the newest pin
    /// (the one the game created last). Run it after selecting an older pin: references still pointing
    /// at the previously active model, or header bytes only the live preview has, show what the move
    /// controls need.
    /// </summary>
    public static string ScanAllPins(IReadOnlyList<PreviewPinner.Pin> pins)
    {
        if (pins.Count == 0)
            return "No pins.";

        var agent = AgentProbe.Agent;
        var active = agent == null ? 0 : *(nint*)(agent + AgentProbe.ModelPointerOffset);

        var targets = new Dictionary<nint, string>();
        var sb = new StringBuilder();
        sb.AppendLine("Pins:");
        for (var i = 0; i < pins.Count; i++)
        {
            var pin = pins[i];
            var label = $"#{i + 1} {pin.Name}";
            targets[pin.Instance] = label;
            targets[pin.Instance + 0x30] = $"{label} (+0x30)";

            var state = pin.Owned ? "owned" : "game";
            var flags = PreviewPinner.IsAlive(pin) ? PreviewPinner.ReadFlags(pin) : "DEAD";
            sb.AppendLine($"  {label} 0x{pin.Instance:X} {state} {flags}{(pin.Instance == active ? " ACTIVE(+0x288)" : string.Empty)}");
        }

        sb.AppendLine("References:");
        Scan(sb, targets, active != 0 ? active : pins[^1].Instance);

        // Header comparison against the newest pin, skipping the transform (+0x50..+0x80).
        var newest = pins[^1];
        var reference = Read(newest.Instance, 0x1A0);
        if (reference != null)
        {
            for (var i = 0; i < pins.Count - 1; i++)
            {
                var other = Read(pins[i].Instance, 0x1A0);
                if (other == null)
                    continue;

                sb.AppendLine($"Header #{i + 1} vs #{pins.Count} (newest):");
                var lines = 0;
                for (var o = 0; o < 0x1A0; o += 8)
                {
                    if (o >= 0x50 && o < 0x80)
                        continue;

                    var a = BitConverter.ToUInt64(other, o);
                    var b = BitConverter.ToUInt64(reference, o);
                    if (a == b)
                        continue;

                    if (lines++ < 24)
                        sb.AppendLine($"  +0x{o:X3}: {Convert.ToHexString(other, o, 8)} vs {Convert.ToHexString(reference, o, 8)}");
                }

                if (lines == 0)
                    sb.AppendLine("  identical");
            }
        }

        var text = sb.ToString();
        Plugin.Log.Information($"PreviewLimit all-pins scan:\n{text}");
        return text;
    }

    private static void Scan(StringBuilder sb, Dictionary<nint, string> targets, nint layoutSource)
    {
        var results = 0;
        var visited = new HashSet<nint>();

        foreach (var (name, address, size) in Roots(layoutSource))
        {
            if (address == 0)
                continue;

            var bytes = Read(address, size);
            if (bytes == null)
            {
                sb.AppendLine($"  (could not read {name})");
                continue;
            }

            for (var i = 0; i + 8 <= bytes.Length; i += 8)
            {
                var value = (nint)BitConverter.ToInt64(bytes, i);
                if (targets.TryGetValue(value, out var t))
                    Add(sb, ref results, $"{name}+0x{i:X} = {t}");
            }

            // One level deeper, for structures only (globals are too big to follow).
            if (name.StartsWith("module"))
                continue;

            for (var i = 0; i + 8 <= bytes.Length; i += 8)
            {
                var ptr = (nint)BitConverter.ToInt64(bytes, i);
                if (!LooksLikeHeapPointer(ptr) || targets.ContainsKey(ptr) || !visited.Add(ptr))
                    continue;

                var inner = Read(ptr, FollowBytes);
                if (inner == null)
                    continue;

                for (var j = 0; j + 8 <= inner.Length; j += 8)
                {
                    var value = (nint)BitConverter.ToInt64(inner, j);
                    if (targets.TryGetValue(value, out var t))
                        Add(sb, ref results, $"[{name}+0x{i:X} -> 0x{ptr:X}]+0x{j:X} = {t}");
                }
            }
        }

        if (results == 0)
            sb.AppendLine("  no references found");
        else if (results > MaxResults)
            sb.AppendLine($"  ... {results - MaxResults} more");
    }

    private static List<(string Name, nint Address, int Size)> Roots(nint instance)
    {
        var roots = new List<(string Name, nint Address, int Size)>();
        roots.Add(("Agent", (nint)AgentProbe.Agent, 0x390));

        var housing = HousingManager.Instance();
        if (housing != null)
        {
            roots.Add(("HousingManager", (nint)housing, sizeof(HousingManager)));
            roots.Add(("IndoorTerritory", (nint)housing->IndoorTerritory, sizeof(IndoorTerritory)));
            roots.Add(("OutdoorTerritory", (nint)housing->OutdoorTerritory, sizeof(OutdoorTerritory)));

            // Holder found by the first scan (likely the placement/move controller); followed one level more.
            if (housing->IndoorTerritory != null)
                roots.Add(("Ctrl[Indoor+0x12818]", *(nint*)((byte*)housing->IndoorTerritory + 0x12818), 0x1000));
            if (housing->OutdoorTerritory != null)
                roots.Add(("Ctrl[Outdoor+0x6818]", *(nint*)((byte*)housing->OutdoorTerritory + PlacementController.OutdoorOffset), 0x1000));
        }

        var world = LayoutWorld.Instance();
        if (world != null)
        {
            roots.Add(("LayoutWorld", (nint)world, sizeof(LayoutWorld)));
            roots.Add(("ActiveLayout", (nint)world->ActiveLayout, sizeof(LayoutManager)));
            roots.Add(("GlobalLayout", (nint)world->GlobalLayout, sizeof(LayoutManager)));
            roots.Add(("Obj[LayoutWorld+0x40]", *(nint*)((byte*)world + 0x40), 0x400));
        }

        var inst = (ILayoutInstance*)instance;
        roots.Add(("inst.Layout", (nint)inst->Layout, sizeof(LayoutManager)));
        roots.Add(("inst.Layer", (nint)inst->Layer, sizeof(LayerManager)));

        foreach (var section in WritableModuleSections())
            roots.Add(section);

        return roots;
    }

    /// <summary>Writable sections (.data etc.) of ffxiv_dx11.exe: the game's global variables.</summary>
    private static List<(string Name, nint Address, int Size)> WritableModuleSections()
    {
        var sections = new List<(string Name, nint Address, int Size)>();
        var module = Process.GetCurrentProcess().MainModule!;
        var b = (byte*)module.BaseAddress;
        var pe = b + *(int*)(b + 0x3C);
        var sectionCount = *(ushort*)(pe + 6);
        var optionalHeaderSize = *(ushort*)(pe + 20);
        var section = pe + 24 + optionalHeaderSize;

        for (var i = 0; i < sectionCount; i++, section += 40)
        {
            var name = Encoding.ASCII.GetString(section, 8).TrimEnd('\0');
            var virtualSize = *(int*)(section + 8);
            var virtualAddress = *(int*)(section + 12);
            var characteristics = *(uint*)(section + 36);

            const uint memWrite = 0x80000000;
            if ((characteristics & memWrite) != 0)
                sections.Add(($"module{name}", (nint)(b + virtualAddress), virtualSize));
        }

        return sections;
    }

    private static bool LooksLikeHeapPointer(nint value)
        => value > 0x10000 && value < 0x7FFF_FFFF_FFFF && (value & 7) == 0;

    private static byte[]? Read(nint address, int size)
    {
        var buffer = new byte[size];
        return ReadProcessMemory(GetCurrentProcess(), address, buffer, size, out var read) && read == size
                   ? buffer
                   : null;
    }

    private static void Add(StringBuilder sb, ref int results, string line)
    {
        if (results++ < MaxResults)
            sb.AppendLine($"  {line}");
    }
}
