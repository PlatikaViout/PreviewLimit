using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PreviewLimit.Housing;

/// <summary>
/// Research helper for <see cref="AgentHousingCatalogPreview"/>.
/// Offsets below come from a snapshot diff (baseline vs. preview showing) and are not in ClientStructs yet:
/// <list type="bullet">
/// <item>+0x1B0 item name (inline text)</item>
/// <item>+0x230 Vector3 + rotation + scale (current transform?)</item>
/// <item>+0x2C0 previous value of +0x230</item>
/// <item>+0x288 pointer, set while a preview is shown (the previewed model?)</item>
/// <item>+0x328 uint, 7976 for "Model Star Globe" (item / furniture row id?)</item>
/// </list>
/// </summary>
public sealed unsafe class AgentProbe
{
    public const int NameOffset = 0x1B0;
    public const int TransformOffset = 0x230;
    public const int PreviousTransformOffset = 0x2C0;
    public const int ModelPointerOffset = 0x288;
    public const int RowIdOffset = 0x328;

    // Set when the preview is clicked (selected for the vanilla move/rotate controls): points at agent + 0x180.
    // Read-only: writing it ourselves made the game spawn an extra copy that was never released.
    public const int SelectionOffset = 0x320;

    private Dictionary<nint, string>? knownVtables;

    public string Inspection { get; private set; } = string.Empty;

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

    public static float ReadFloat(int offset) => Agent == null ? float.NaN : *(float*)(Agent + offset);

    public static nint ReadPointer(int offset) => Agent == null ? 0 : *(nint*)(Agent + offset);

    public static uint ReadUInt(int offset) => Agent == null ? 0 : *(uint*)(Agent + offset);

    /// <summary>Identifies the object behind +0x288 by vtable and dumps its first bytes.</summary>
    public void InspectModelPointer()
    {
        var target = ReadPointer(ModelPointerOffset);
        if (target == 0)
        {
            Inspection = "+0x288 is null (no preview showing?)";
            return;
        }

        var sb = new StringBuilder();
        var vtable = *(nint*)target;
        var module = Process.GetCurrentProcess().MainModule!;
        var moduleBase = module.BaseAddress;
        var inModule = vtable >= moduleBase && vtable < moduleBase + module.ModuleMemorySize;

        sb.AppendLine($"+0x288 -> 0x{target:X}");
        sb.AppendLine(inModule
                          ? $"vtable 0x{vtable:X} = ffxiv_dx11.exe+0x{vtable - moduleBase:X}"
                          : $"vtable 0x{vtable:X} (not inside the game module, so maybe not a vtable)");

        knownVtables ??= CollectKnownVtables();
        sb.AppendLine(knownVtables.TryGetValue(vtable, out var typeName)
                          ? $"ClientStructs type: {typeName}"
                          : $"ClientStructs type: unknown ({knownVtables.Count} vtables checked)");

        sb.AppendLine("first 0x100 bytes (offset: hex | as floats):");
        for (var i = 0; i < 0x100; i += 0x10)
        {
            var row = new ReadOnlySpan<byte>((byte*)target + i, 0x10);
            var f = MemoryMarshal.Cast<byte, float>(row);
            sb.AppendLine($"  +0x{i:X3}: {Convert.ToHexString(row)} | {f[0]:G4} {f[1]:G4} {f[2]:G4} {f[3]:G4}");
        }

        Inspection = sb.ToString();
        Plugin.Log.Information($"PreviewLimit +0x288 inspection:\n{Inspection}");
    }

    /// <summary>
    /// Every ClientStructs type declared with [VirtualTable] exposes a static StaticVirtualTablePointer.
    /// Resolve them all once so an unknown pointer can be matched by its vtable.
    /// </summary>
    private static Dictionary<nint, string> CollectKnownVtables()
    {
        var result = new Dictionary<nint, string>();
        Type[] types;
        try
        {
            types = typeof(AgentHousingCatalogPreview).Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = Array.FindAll(ex.Types, t => t != null)!;
        }

        foreach (var type in types)
        {
            var prop = type.GetProperty("StaticVirtualTablePointer", BindingFlags.Public | BindingFlags.Static);
            if (prop == null)
                continue;

            try
            {
                if (prop.GetValue(null) is Pointer p)
                {
                    var address = (nint)Pointer.Unbox(p);
                    if (address != 0)
                        result.TryAdd(address, type.FullName ?? type.Name);
                }
            }
            catch
            {
                // Unresolved signature for this type: ignore.
            }
        }

        return result;
    }
}
