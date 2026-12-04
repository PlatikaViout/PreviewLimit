using System.Runtime.InteropServices;

namespace PreviewLimit.Housing;

/// <summary>
/// Reads and writes game memory through pointers the plugin doesn't own (reverse-engineered offsets
/// that can hold garbage in some states). A bad pointer fails here instead of crashing the game:
/// an access violation can't be caught in .NET.
/// </summary>
public static unsafe class SafeMemory
{
    private const uint MemCommit = 0x1000;
    private const uint PageGuard = 0x100;
    private const uint PageNoAccess = 0x01;
    private const uint WritableMask = 0x04 | 0x08 | 0x40 | 0x80; // READWRITE, WRITECOPY, EXECUTE_READWRITE, EXECUTE_WRITECOPY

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

    [DllImport("kernel32.dll", SetLastError = false)]
    private static extern bool ReadProcessMemory(nint process, nint address, out nint buffer, nint size, out nint read);

    [DllImport("kernel32.dll", SetLastError = false)]
    private static extern nint VirtualQuery(nint address, out MemoryBasicInformation info, nint length);

    // GetCurrentProcess() is always this pseudo handle.
    private static readonly nint CurrentProcess = -1;

    public static bool LooksLikePointer(nint value)
        => value > 0x10000 && value < 0x7FFF_FFFF_FFFF && (value & 7) == 0;

    /// <summary>Reads a pointer-sized value; false when the address isn't readable.</summary>
    public static bool TryRead(nint address, out nint value)
    {
        value = 0;
        if (!LooksLikePointer(address))
            return false;

        return ReadProcessMemory(CurrentProcess, address, out value, sizeof(nint), out var read) && read == sizeof(nint);
    }

    /// <summary>Reads a pointer-sized value, or 0 when the address isn't readable.</summary>
    public static nint ReadOrZero(nint address) => TryRead(address, out var value) ? value : 0;

    /// <summary>Writes a pointer-sized value only when the address is committed, writable memory.</summary>
    public static bool TryWrite(nint address, nint value)
    {
        if (!LooksLikePointer(address) || VirtualQuery(address, out var info, sizeof(MemoryBasicInformation)) == 0)
            return false;

        if (info.State != MemCommit || (info.Protect & (PageGuard | PageNoAccess)) != 0 || (info.Protect & WritableMask) == 0)
            return false;

        // The value must not straddle into the next region.
        if (address + sizeof(nint) > info.BaseAddress + info.RegionSize)
            return false;

        *(nint*)address = value;
        return true;
    }
}
