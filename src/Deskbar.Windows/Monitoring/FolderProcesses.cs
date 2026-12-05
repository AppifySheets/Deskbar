using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Monitoring;

// WHAT STILL RUNS FROM A FOLDER (Deskbar task f3a15645, the worktree sweep): a worktree can only be removed once nothing
// holds it, and WorktreeSweep.Judge decides which of these processes are leftover helpers to end (testhost.exe,
// VBCSCompiler.exe, node.exe, build dotnet.exe) and which mean "keep the worktree". This class only finds and ends them.
//
// A process counts as "from the folder" when its image lies under it, or when its command line names it (a dotnet.exe
// from the SDK folder running `...\worktrees\x\bin\Foo.dll`, a node.exe running a script there). Both are compared
// case-insensitively and with slashes normalised to backslashes, since a command line may carry either.
//
// NAMES CARRY THEIR EXTENSION ("testhost.exe"), because WorktreeSweep.IsHelper compares against names written that way.
// ProcessTree.NameOf strips the extension, so it is not reused.
public static class FolderProcesses
{
    // LIMITED rather than QUERY_INFORMATION, as ProcessTree does: granted for other users' and elevated processes too, and
    // enough for the image path. A process that still cannot be opened is skipped: it is not ours to judge.
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint OpenProcess(uint access, bool inheritHandle, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(nint handle);

    // CharSet.Unicode: without it the W entry point silently fails and every process reads as having no image.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint QueryFullProcessImageNameW(nint process, uint flags, char[] name, ref uint size);

    /// <summary>
    /// Every process other than this one whose image path is under <paramref name="folder"/> or whose command line contains
    /// it. Processes that cannot be opened (protected, elevated, or gone meanwhile) are left out.
    /// </summary>
    public static IReadOnlyList<WorktreeProcess> In(string folder)
    {
        var needle = Normalise(folder).TrimEnd('\\');
        var self = Environment.ProcessId;
        return Process.GetProcesses()
            .Where(process => process.Id != self)
            .Select(process => Describe(process, needle))
            .OfType<WorktreeProcess>()
            .ToList();
    }

    /// <summary>
    /// Ends each process with its tree (children first would be gentler, but a helper's children are helpers too) and returns
    /// how many ended. A process that already went, or that access is refused for, is skipped without an error.
    /// </summary>
    public static int End(IEnumerable<WorktreeProcess> processes) =>
        processes.Count(process => Kill(process.Pid));

    static bool Kill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
            return true;
        }
        // AggregateException: Kill(entireProcessTree: true) collects the failures of the children it could not end into
        // one (review finding 3), and without it one stubborn child would abort the whole sweep.
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException or AggregateException)
        {
            return false;
        }
    }

    // The process if it is from the folder, else null. Disposes the Process either way.
    static WorktreeProcess? Describe(Process process, string needle)
    {
        using (process)
        {
            var image = ImagePathOf(process.Id);
            if (image.Length == 0) return null;
            var line = ProcessCommandLine.TryRead((uint)process.Id) ?? "";
            var underFolder = Normalise(image).StartsWith(needle + "\\", StringComparison.OrdinalIgnoreCase);
            // With a boundary after the folder (WorktreeOwnership.NamesFolder): `...\worktrees\foo` must not claim a process
            // that runs from the neighbour `...\worktrees\foo-bar` (review finding 2).
            var namesFolder = WorktreeOwnership.NamesFolder(line, needle);
            return underFolder || namesFolder
                ? new WorktreeProcess(process.Id, Path.GetFileName(image), line)
                : null;
        }
    }

    static string Normalise(string path) => path.Replace('/', '\\');

    // The full image path, or "" when the process cannot be opened or its path read.
    static string ImagePathOf(int pid)
    {
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (handle == 0) return "";
        try
        {
            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) != 0 ? new string(buffer, 0, (int)size) : "";
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
