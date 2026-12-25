using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Deskbar.Windows.Monitoring;

// EVERY PROCESS WITH ITS START TIME AND PARENT, WITHOUT OPENING ANY OF THEM.
//
// WHY. ProcessTree opens each process to ask when it started, and Windows refuses that for a process of another account
// (a service, somebody else signed in on a server). The memory snapshot then showed age "?" for nearly every large process
// on a Windows Server (Deskbar-reports #197, #198). NtQuerySystemInformation(SystemProcessInformation) is what Task
// Manager and Process.GetProcesses read: one call answers for all processes, whoever they belong to. .NET reads the same
// block and does not hand out the start time or the parent from it.
//
// MEASURED 2026-12-25 on Windows 11 (697 processes): 233 could not be opened and all of them had a start time here; for the
// 467 that could, the start time equalled GetProcessTimes to the tick. The stop guard depends on that equality, because
// ProcessMemory.EndOne compares this value with the one it reads off the handle.
//
// The offsets are the 64-bit layout (Deskbar ships 64-bit only, as ProcessCommandLine also assumes).
// SystemProcessListTests compares them with System.Diagnostics.Process.
static class SystemProcessList
{
    /// <summary>One process as Windows lists it. ParentProcessId is raw: that pid may have been reused since.</summary>
    internal sealed record Row(int ProcessId, string Name, int ParentProcessId, int SessionId, long PrivateBytes, DateTimeOffset Started);

    const int SystemProcessInformation = 5;
    const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    const int NextEntryOffset = 0x00, CreateTime = 0x20, ImageNameLength = 0x38, ImageNameBuffer = 0x40,
        UniqueProcessId = 0x50, InheritedFromProcessId = 0x58, Session = 0x64, PrivatePageCount = 0xC8;

    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int infoClass, nint buffer, int length, out int needed);

    /// <summary>The list now. Throws when Windows does not answer, as Process.GetProcesses does: there is no half an answer to give.</summary>
    internal static IReadOnlyList<Row> Read()
    {
        // The list grows between the call that names the size and the next one, so each retry leaves room to spare.
        var size = 1 << 20;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out var needed);
                if (status == 0) return Rows(buffer).ToArray();
                if (status != StatusInfoLengthMismatch) throw new Win32Exception($"Windows gave no process list (status 0x{status:X8})");
                size = Math.Max(size, needed) + (1 << 18);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new Win32Exception("Windows gave no process list: it kept growing");
    }

    // The entries are chained by the offset to the next one, 0 on the last.
    static IEnumerable<Row> Rows(nint buffer)
    {
        for (var entry = buffer; ;)
        {
            yield return RowAt(entry);
            var next = Marshal.ReadInt32(entry, NextEntryOffset);
            if (next == 0) yield break;
            entry += next;
        }
    }

    static Row RowAt(nint entry)
    {
        var pid = (int)Marshal.ReadIntPtr(entry, UniqueProcessId);
        return new Row(
            pid,
            NameAt(entry, pid),
            (int)Marshal.ReadIntPtr(entry, InheritedFromProcessId),
            Marshal.ReadInt32(entry, Session),
            Marshal.ReadInt64(entry, PrivatePageCount),
            DateTimeOffset.FromFileTime(Marshal.ReadInt64(entry, CreateTime)));
    }

    // "python.exe" -> "python", as Process.ProcessName gives it. Only the idle process (pid 0) has no name.
    static string NameAt(nint entry, int pid)
    {
        var characters = (ushort)Marshal.ReadInt16(entry, ImageNameLength) / 2; // the length is in bytes
        var text = Marshal.ReadIntPtr(entry, ImageNameBuffer);
        var name = text == 0 || characters == 0 ? "" : Marshal.PtrToStringUni(text, characters);
        return name.Length == 0 ? (pid == 0 ? "Idle" : pid.ToString())
            : name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4]
            : name;
    }
}
