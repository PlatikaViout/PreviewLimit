using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace PreviewLimit.Housing;

/// <summary>
/// Finds every place in the game's heap that starts with a given vtable, i.e. every live object of
/// that class. Used by Reset previews to find preview copies nothing references any more. Preview copies and placed furniture share one vtable, and a
/// released instance gets its base class vtable back, so a match is (almost always) a live instance.
/// Only reads (ReadProcessMemory), so it can run off the framework thread; takes a few seconds.
/// </summary>
public static class MemoryScan
{
    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;
    private const uint PageReadWrite = 0x04;
    private const int ChunkSize = 4 << 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll")]
    private static extern nint VirtualQuery(nint address, out MemoryBasicInformation info, nint length);

    [DllImport("kernel32.dll")]
    private static extern bool ReadProcessMemory(nint process, nint address, byte[] buffer, nint size, out nint read);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    public static List<nint> FindVtable(nint vtable)
    {
        var hits = new List<nint>();
        if (vtable == 0)
            return hits;

        var process = GetCurrentProcess();
        var buffer = new byte[ChunkSize];
        nint address = 0x10000;
        var size = Marshal.SizeOf<MemoryBasicInformation>();

        while (VirtualQuery(address, out var info, size) != 0)
        {
            var next = info.BaseAddress + info.RegionSize;
            if (next <= address)
                break;

            if (info.State == MemCommit && info.Type == MemPrivate && info.Protect == PageReadWrite)
            {
                for (var offset = (nint)0; offset < info.RegionSize; offset += ChunkSize)
                {
                    var length = (int)Math.Min(ChunkSize, info.RegionSize - offset);
                    var start = info.BaseAddress + offset;
                    if (!ReadProcessMemory(process, start, buffer, length, out var read))
                        continue;

                    var span = MemoryMarshal.Cast<byte, nint>(buffer.AsSpan(0, (int)read & ~7));
                    for (var i = 0; i < span.Length; i++)
                    {
                        if (span[i] == vtable)
                            hits.Add(start + i * 8);
                    }
                }
            }

            address = next;
        }

        return hits;
    }
}
