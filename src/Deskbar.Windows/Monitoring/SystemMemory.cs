using System.Runtime.InteropServices;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Monitoring;

// The PC's memory in one look (MemoryReading in Core says what it is for): physical and commit from GetPerformanceInfo, whose
// commit figures are the whole system's (GlobalMemoryStatusEx caps them at what this process may use), and the free page list
// from SystemMemoryListInformation. The last is not documented, but it is what the counter "Free & Zero Page List Bytes"
// shows, and it answered without administrator rights (checked 2026-12-26 on Windows 11); a refusal leaves it out.
internal static class SystemMemory
{
    const int SystemMemoryListInformation = 80;

    // SYSTEM_MEMORY_LIST_INFORMATION: 22 pointer-sized page counts, the zeroed pages first and the free pages second.
    const int ListCounts = 22;

    internal static Maybe<MemoryReading> Read()
    {
        var size = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>();
        if (!GetPerformanceInfo(out var info, size)) return Maybe<MemoryReading>.None;
        var page = (long)info.PageSize;
        return new MemoryReading((long)info.PhysicalTotal * page, (long)info.PhysicalAvailable * page,
            (long)info.CommitTotal * page, (long)info.CommitLimit * page, FreePages().Map(pages => pages * page));
    }

    static Maybe<long> FreePages()
    {
        var counts = new nint[ListCounts];
        return NtQuerySystemInformation(SystemMemoryListInformation, counts, counts.Length * nint.Size, out _) == 0
            ? counts[0] + (long)counts[1]
            : Maybe<long>.None;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache;
        public nuint KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION info, uint size);

    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int infoClass, [Out] nint[] buffer, int length, out int needed);
}
