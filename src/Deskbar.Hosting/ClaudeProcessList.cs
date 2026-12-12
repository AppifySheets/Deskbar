using System.Diagnostics;
using Deskbar.Core.Remote;

namespace Deskbar.Hosting;

// THE `claude` PROCESSES ON THIS MACHINE, counted for the load report and the hosted start's cap (server-first placement
// PR 2). Kept small on purpose: the listing is System.Diagnostics.Process, which works on Windows and Linux alike, and every
// decision about what the processes mean (which are sessions, what the memory adds up to) is ClaudeProcesses.Tally in Core,
// where it is unit-tested.
//
// The command line is what tells a session from Claude's helpers, and .NET has no portable way to read another process's.
// So the host hands in its own reader: the Windows app the PEB reader it already uses for windows (ProcessCommandLine), and
// on Linux /proc/<pid>/cmdline, which is built in here. A reader that answers null makes the process count as a session.
public static class ClaudeProcessList
{
    // The process name of Claude Code's native build on both OSes (claude.exe on Windows lists as "claude"). An npm install
    // runs under node and is not seen; the native install is the one this project uses.
    const string ProcessName = "claude";

    /// <summary>The sessions and memory of every `claude` process now. Never throws: a process that exits while it is read is
    /// skipped, and a listing that fails altogether counts as none.</summary>
    public static ClaudeTally Now(Func<int, string?>? commandLineOf = null)
    {
        var read = commandLineOf ?? DefaultCommandLine;
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(ProcessName);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            return ClaudeTally.None;
        }
        try
        {
            return ClaudeProcesses.Tally(processes.Select(p => Of(p, read)).OfType<ClaudeProcess>().ToList());
        }
        finally
        {
            processes.ToList().ForEach(p => p.Dispose());
        }
    }

    // One process, or null when it exited or refused to be read between the listing and here.
    static ClaudeProcess? Of(Process p, Func<int, string?> read)
    {
        try
        {
            return new ClaudeProcess(read(p.Id), p.PrivateMemorySize64);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException
                                      or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static string? DefaultCommandLine(int pid) => OperatingSystem.IsLinux() ? LinuxCommandLine(pid) : null;

    /// <summary>A Linux process's command line from /proc, its arguments separated by spaces (the file separates them with
    /// NUL bytes); null when it cannot be read.</summary>
    public static string? LinuxCommandLine(int pid)
    {
        try
        {
            var raw = File.ReadAllText($"/proc/{pid}/cmdline");
            return raw.Length == 0 ? null : raw.TrimEnd('\0').Replace('\0', ' ');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
