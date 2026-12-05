using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Windows.Packaging;

namespace Deskbar.Windows.Processes;

// THE ONE WAY Deskbar starts a program on someone's behalf: `deskbar.cmd start` and `restart-app`
// (ProgramStarter), the dock's pins and their "Open file location" (TaskbarPins), the report window's Notepad
// and Explorer windows (DebugDump.Open, ReportService) and the stats line's Task Manager (FloatingBar.Stats).
// Design: docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md
//
// WHY IT EXISTS: a process started by a packaged process inherits its package identity unless the parent
// breaks it away. Under the Store copy, VS Code started by `restart-app` would otherwise run as Deskbar's
// package and be ended along with it whenever the Store updates or removes Deskbar. Breaking away is a
// CreateProcess attribute, and the shell's Process.Start (UseShellExecute) has no way to pass one.
//
//   Unpackaged (the loose exe): exactly what every call site did before, Process.Start through the shell with
//   the arguments one by one in ArgumentList. The answer is the new process's id, or null when the shell
//   handed the request to a copy already running.
//
//   Packaged (the Store copy): CreateProcess of %SystemRoot%\System32\cmd.exe with no window, carrying
//   PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY = PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_ENABLE_PROCESS_TREE.
//   Microsoft documents that flag as acting on the CHILDREN of the process it is given to: cmd itself still
//   runs inside Deskbar's package, and the processes cmd creates are created outside it. That is one reason
//   for the cmd hop: the program the user wanted is cmd's child, so it is the one that breaks away. The other
//   is `start`, which finds a bare program name through the PATH and App Paths the way the shell does (plain
//   CreateProcess cannot, and a `code` from `deskbar.cmd start` must still work) and honours a program's
//   request to run elevated (Task Manager). cmd itself exits as soon as `start` has handed the program off. The
//   line is CommandLineQuoting.ForCmdStart's. The answer is always null: `start` hands the program off and
//   cmd exits, so the only pid in hand is cmd's, which is useless, and every caller already treats null as
//   "expect it by name only".
//
// What the packaged path cannot report: cmd started but `start` failed (no such program). CreateProcess has
// succeeded by then, so that is a success here, and `start` itself tells the user. Waiting for cmd's exit
// code instead would block the UI thread on whatever `start` waits for, a UAC prompt included.
public static class DetachedLauncher
{
    // The switch on the package: breakaway under the Store copy, the shell as always outside it.
    // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md
    public static Result<int?> Start(string program, IReadOnlyList<string> arguments, string? workingDirectory) =>
        Start(program, arguments, workingDirectory, PackageIdentity.IsPackaged);

    // The same with the package question answered by the caller, so the tests can run both paths on an
    // unpackaged test host. The error is the bare reason; each call site words its own message around it.
    internal static Result<int?> Start(string program, IReadOnlyList<string> arguments, string? workingDirectory, bool packaged) =>
        packaged
            ? StartBrokenAway(CommandLineQuoting.ForCmdStart(program, arguments, workingDirectory))
            : StartThroughShell(program, workingDirectory, info => arguments.ToList().ForEach(info.ArgumentList.Add));

    // The same, with the arguments as ONE string handed to the program exactly as written, never split and
    // never quoted again. For Explorer's `/select,"<path>"`, which is Explorer's own syntax rather than C
    // runtime arguments (CommandLineQuoting.ForCmdStartVerbatim has the reason). Unpackaged it is
    // ProcessStartInfo.Arguments, which the shell passes on verbatim, exactly what the direct build always did.
    // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md
    public static Result<int?> StartVerbatim(string program, string arguments, string? workingDirectory) =>
        StartVerbatim(program, arguments, workingDirectory, PackageIdentity.IsPackaged);

    internal static Result<int?> StartVerbatim(string program, string arguments, string? workingDirectory, bool packaged) =>
        packaged
            ? StartBrokenAway(CommandLineQuoting.ForCmdStartVerbatim(program, arguments, workingDirectory))
            : StartThroughShell(program, workingDirectory, info => info.Arguments = arguments);

    // STARTS A PROGRAM AS ADMINISTRATOR, for quick find's Ctrl+Shift+Enter (Deskbar task 293be41a, AdminStart decides
    // what). The shell's "runas" verb, which brings up the UAC prompt: `program` is an exe or a shell item such as
    // `shell:AppsFolder\<parsing name>`, whose own "Run as administrator" verb the shell then invokes.
    //
    // OFF THE UI THREAD, and not waited for: ShellExecuteEx with "runas" returns only once the UAC prompt is answered,
    // and the caller is the app's one UI thread, which the bar and every hook call share. So this answers success at
    // once (with no process id, which every caller already reads as "expect it by name only") and the start runs on
    // the pool. .NET runs the shell call itself on an STA thread of its own when the calling thread is not one.
    // `failed` hears why it failed, for the trace; a "No" on the UAC prompt (ERROR_CANCELLED) is Petre's answer, not
    // a failure, and is not reported.
    //
    // No package switch: the elevated process is created by Windows' AppInfo service after consent, not as a child
    // that inherits the caller's package, so the cmd breakaway hop has nothing to break away from, and cmd's `start`
    // has no way to ask for elevation anyway. Not yet measured under the Store copy.
    // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md
    public static Result<int?> StartAsAdministrator(string program, IReadOnlyList<string> arguments, string? workingDirectory, Action<string> failed)
    {
        Task.Run(() =>
        {
            try
            {
                var info = new ProcessStartInfo(program) { UseShellExecute = true, Verb = "runas", WorkingDirectory = workingDirectory ?? "" };
                arguments.ToList().ForEach(info.ArgumentList.Add);
                using var started = Process.Start(info);
            }
            catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
            {
                // Petre said No on the UAC prompt: nothing to report.
            }
            catch (Exception e)
            {
                failed($"Could not run {program} as administrator: {e.Message}");
            }
        });
        return Result.Success<int?>(null);
    }

    // The UAC prompt's "No", as ShellExecuteEx reports it.
    const int ErrorCancelled = 1223;

    // The shell's start, as every call site did it before the package. `withArguments` puts the arguments in,
    // one by one (ArgumentList, quoted by .NET for the C runtime) or as one verbatim string (Arguments).
    static Result<int?> StartThroughShell(string program, string? workingDirectory, Action<ProcessStartInfo> withArguments) =>
        Result.Try(() =>
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = true, WorkingDirectory = workingDirectory ?? "" };
            withArguments(info);
            using var started = Process.Start(info);
            return started?.Id;
        }, e => e.Message);

    // RUNS a program outside Deskbar's package and waits for it, for the few writes the Store copy must make to
    // the REAL profile rather than to the package's private copy of it. Microsoft refused the manifest's
    // unvirtualizedResources capability (certification, 2026-11-02), and without it Windows virtualises two
    // things a packaged process does (measured on 2026-11-02 with a throwaway probe package, details in
    // docs/superpowers/notes/2026-10-24-store-package-spike.md, "Without unvirtualizedResources"):
    //
    //   - every HKCU write: deleting a Run value only hides it from the package, the real value stays;
    //   - a NEW top-level folder under AppData: it goes to the package's LocalCache, invisible outside.
    //
    // Files written into a folder that already exists outside, File.Replace over an existing file and file
    // deletes all land in the real profile, so only those two need this. A process outside the package
    // writes the real profile, so the program runs as the breakaway cmd's own CHILD (CommandLineQuoting.
    // ForCmdRun: no `start`, cmd runs it and waits), which is outside the package by the flag's documented
    // meaning. Unpackaged this works the same, the attribute is accepted there too, so the tests run it.
    //
    // The failure says which program and why: it did not start, it did not end within the timeout (it is
    // left running, not killed), or its exit code was not 0.
    public static Result RunOutsidePackage(string program, IReadOnlyList<string> arguments, TimeSpan timeout) =>
        Result.Try(() => CreateBrokenAway(CommandLineQuoting.ForCmdRun(program, arguments), process =>
                WaitForSingleObject(process, (uint)timeout.TotalMilliseconds) != WaitObject0
                    ? Result.Failure($"{Path.GetFileName(program)} did not finish within {timeout.TotalSeconds:0} s")
                    : GetExitCodeProcess(process, out var code) && code == 0
                        ? Result.Success()
                        : Result.Failure($"{Path.GetFileName(program)} exited with code {code}")),
            e => e.Message).Bind(result => result);

    // STARTS A CONSOLE PROGRAM IN A CONSOLE WINDOW OF ITS OWN, titled, with a few variables added to its environment:
    // the window on a Claude session on a machine without Windows Terminal (task abfe1db8, ClaudeStart.AttachConsole).
    // Neither the shell nor Process.Start can give a console its title (STARTUPINFO.lpTitle) or one child a variable,
    // so this is CreateProcess directly, with CREATE_NEW_CONSOLE (Deskbar has no console to share, but the flag says
    // so rather than relying on it) and the same breakaway attribute as the packaged path, which an unpackaged parent
    // may pass too, so one path serves both copies and the session's window is never ended along with Deskbar's
    // package. No cmd hop: the program is claude.exe by its full path, or a bare name CreateProcess finds on the PATH
    // (it appends .exe), so nothing re-parses the arguments.
    //
    // The environment is this process's own (LaunchEnvironment has already cleaned it of its hosts' variables, as
    // for every other start) with `variables` laid over it. The answer is the new process's id: the window belongs
    // to it (a classic console window reports its client as its owner), so WorkspaceManager.StartIn can expect the
    // window by process.
    public static Result<int?> StartConsole(string commandLine, string workingDirectory, string? title, IReadOnlyDictionary<string, string> variables) =>
        Result.Try(() =>
        {
            var block = EnvironmentBlock(variables);
            var titleText = title is null ? 0 : Marshal.StringToHGlobalUni(title);
            var environment = Marshal.StringToHGlobalUni(block);
            try
            {
                var process = default(ProcessInformation);
                WithBreakawayAttribute(attributes =>
                {
                    var startup = new StartupInfoEx
                    {
                        StartupInfo = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>(), Title = titleText },
                        AttributeList = attributes,
                    };
                    // CreateProcessW may write into the command line, so it goes as a StringBuilder (see the extern).
                    if (!CreateProcessW(null, new StringBuilder(commandLine), 0, 0, false,
                            ExtendedStartupInfoPresent | CreateNewConsole | CreateUnicodeEnvironment, environment,
                            workingDirectory, ref startup, out process))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                });
                CloseHandle(process.Thread);
                CloseHandle(process.Process);
                return (int?)process.ProcessId;
            }
            finally
            {
                Marshal.FreeHGlobal(environment);
                if (titleText != 0) Marshal.FreeHGlobal(titleText);
            }
        }, e => e.Message);

    // A Unicode environment block: NAME=value entries, each ended by a NUL, the whole ended by one more, sorted by name
    // without regard to case as Windows keeps its own blocks. The added variables replace any of the same name.
    static string EnvironmentBlock(IReadOnlyDictionary<string, string> variables) =>
        string.Concat(Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .Select(entry => (Name: (string)entry.Key, Value: entry.Value as string ?? ""))
            .Where(entry => !variables.Keys.Any(k => k.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)))
            .Concat(variables.Select(pair => (Name: pair.Key, Value: pair.Value)))
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => $"{entry.Name}={entry.Value}\0")) + "\0";

    // cmdArguments is everything after cmd's own name: CommandLineQuoting's `/d /v:off /c start "" ...` line.
    static Result<int?> StartBrokenAway(string cmdArguments) =>
        Result.Try(() => CreateBrokenAway(cmdArguments, _ => (int?)null), e => e.Message);

    // Creates cmd with the breakaway attribute and hands its process handle to `withProcess` before closing
    // it, so a caller can wait on cmd or ignore it.
    static T CreateBrokenAway<T>(string cmdArguments, Func<nint, T> withProcess)
    {
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        // cmd skips its own name (the first token) before it reads /d /c, so the line starts with it.
        var commandLine = new StringBuilder($"\"{cmd}\" {cmdArguments}");
        var process = default(ProcessInformation);
        WithBreakawayAttribute(attributes =>
        {
            var startup = new StartupInfoEx { StartupInfo = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>() }, AttributeList = attributes };
            if (!CreateProcessW(cmd, commandLine, 0, 0, false, ExtendedStartupInfoPresent | CreateNoWindow, 0, null, ref startup, out process))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        });
        try { return withProcess(process.Process); }
        finally
        {
            CloseHandle(process.Thread);
            CloseHandle(process.Process);
        }
    }

    // A one-entry attribute list holding the breakaway policy, alive for the duration of `use` and freed after.
    // The value is a DWORD in unmanaged memory because the list only points at it: it must stay put until
    // CreateProcess has read it.
    static void WithBreakawayAttribute(Action<nint> use)
    {
        var size = (nint)0;
        // The size probe: fails by design (ERROR_INSUFFICIENT_BUFFER) and writes the size needed.
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        var policy = Marshal.AllocHGlobal(sizeof(uint));
        var initialised = false;
        try
        {
            Marshal.WriteInt32(policy, (int)DesktopAppBreakawayEnableProcessTree);
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            initialised = true;
            if (!UpdateProcThreadAttribute(list, 0, ProcThreadAttributeDesktopAppPolicy, policy, sizeof(uint), 0, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            use(list);
        }
        finally
        {
            if (initialised) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(policy);
            Marshal.FreeHGlobal(list);
        }
    }

    // ProcThreadAttributeValue(18, thread: false, input: true, additive: false): attribute number 18 with the
    // input bit (0x20000). Not in the .NET headers, so spelled out from winbase.h.
    const nint ProcThreadAttributeDesktopAppPolicy = 0x00020012;
    const uint DesktopAppBreakawayEnableProcessTree = 0x01;
    const uint ExtendedStartupInfoPresent = 0x00080000;
    const uint CreateNoWindow = 0x08000000;
    const uint CreateNewConsole = 0x00000010;
    const uint CreateUnicodeEnvironment = 0x00000400;

    // STARTUPINFOW. The string fields are pointers, left at zero or set to unmanaged memory the caller frees (StartConsole's
    // title), which keeps the struct blittable.
    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public nint Reserved2, StdInput, StdOutput, StdError;
    }

    // STARTUPINFOEXW: the plain one followed by the attribute list. Its size goes in StartupInfo.Size, which
    // together with EXTENDED_STARTUPINFO_PRESENT is how CreateProcess knows to look for the list.
    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    // lpCommandLine is a StringBuilder because CreateProcessW may write into it, so it must not be a string.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string? applicationName, StringBuilder commandLine, nint processAttributes, nint threadAttributes,
        bool inheritHandles, uint creationFlags, nint environment, string? currentDirectory, ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool InitializeProcThreadAttributeList(nint attributeList, int attributeCount, int flags, ref nint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool UpdateProcThreadAttribute(nint attributeList, uint flags, nint attribute, nint value, nint size, nint previousValue, nint returnSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern void DeleteProcThreadAttributeList(nint attributeList);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CloseHandle(nint handle);

    const uint WaitObject0 = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeProcess(nint process, out uint exitCode);
}
