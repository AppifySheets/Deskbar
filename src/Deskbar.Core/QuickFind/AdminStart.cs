using Deskbar.Core.Control;
using Deskbar.Core.Rehydration;

namespace Deskbar.Core.QuickFind;

// WHAT CTRL+SHIFT+ENTER STARTS IN QUICK FIND: the highlighted row's program, run as administrator (Deskbar task
// 293be41a, Petre with a screenshot of "power" typed and his PowerShell window on top: "option to run as admin").
// Ctrl+Shift+Enter is the chord Windows' own Start menu and Run box use for the same thing.
//
// The answer is the thing to hand to the shell with its "runas" verb (DetachedLauncher.StartAsAdministrator), or null
// when the row has nothing that can sensibly be started elevated. Decided here, without Windows, so it is tested.
//
// A START MENU ENTRY IS PREFERRED wherever there is one, as `shell:AppsFolder\<parsing name>`: every entry carries
// the shell's "Run as administrator" verb, desktop shortcuts and packaged apps alike (measured 2026-12-05 by listing
// the verbs of PowerShell 7, Windows PowerShell, Command Prompt, Visual Studio Code, Terminal and Notepad: each has it).
// Going through the entry starts the program exactly as the Start menu's own "Run as administrator" does: with the
// shortcut's arguments and working folder (PowerShell 7's shortcut sets the console title), and for a packaged app,
// whose versioned exe path cannot be started at all, it is the only way in.
//
// Per kind of row:
//   StartMenu, Remembered from the Start menu, NewWindow
//                 the entry the row would start anyway. Its normal start goes through explorer.exe with the
//                 shell:AppsFolder path as the argument; elevated, the path itself is handed to the shell.
//   Remembered without an entry (a bare exe, or an exe with a file or folder)
//                 the same exe and arguments the row starts.
//   Window        the window's program: its Start menu entry, found by the exe the entry points at, or for a
//                 packaged program by its family name, which every AppUserModelID of it starts with. With no single
//                 entry, the exe itself, unless it is packaged (that path cannot be started). ForProgram, ForName
//                 and Refused have the cases in between: several entries, an elevated window, and the windows never
//                 started again.
//   Tab           none: a browser or VS Code run as administrator to show one tab is never what was meant.
//   Bookmark      none for now: a bookmark opens on its workspace through BookmarkOpener, which owns its start.
public static class AdminStart
{
    // What the count beside the box says when the highlighted row has nothing to run as administrator.
    public const string NotPossible = "can't run this as admin";

    const string AppsFolder = @"shell:AppsFolder\";

    // For a Window row, `processPath` is the window's exe and `processName` its process name, both from the app's window
    // list; null for every other row. The path is null for an ELEVATED window (a medium-integrity Deskbar cannot open
    // the process to read it, WindowInfo), and the name then finds the program by its entries' exe names instead.
    public static ProgramLaunch? Of(FindResult result, string? processPath, IReadOnlyList<StartMenuApp> startMenu, string? processName = null) =>
        result.Kind switch
        {
            FindKind.StartMenu or FindKind.Remembered or FindKind.NewWindow => result.Launch is { } target ? FromLaunch(target.Launch) : null,
            FindKind.Window when processPath is not null => ForProgram(processPath, startMenu),
            FindKind.Window when processName is not null => ForName(processName, startMenu),
            _ => null,
        };

    // A row's own start, with the explorer.exe hop taken out: `explorer.exe shell:AppsFolder\X` becomes
    // `shell:AppsFolder\X`, handed to the shell directly, since only the shell can apply a verb to it. Anything else
    // (a bare exe, an exe with a file) is started as the row starts it.
    static ProgramLaunch FromLaunch(ProgramLaunch launch) =>
        IsExplorer(launch.Program) && launch.Arguments is [var item] && item.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase)
            ? new ProgramLaunch(item, [], null)
            : launch;

    // The window's program by its exe path. ONE matching entry is used; with several, the shortcut cannot be told apart
    // from the window (cmd.exe is the target of Command Prompt AND of every Developer Command Prompt, which carry their
    // own arguments), so the bare exe runs instead, which is what the window itself is. A packaged family with several
    // apps takes its `!App` entry, the package's main one, or nothing.
    static ProgramLaunch? ForProgram(string processPath, IReadOnlyList<StartMenuApp> startMenu)
    {
        if (Refused(Path.GetFileName(processPath))) return null;
        var packaged = PackagedPaths.IsPackaged(processPath);
        var family = packaged ? PackagedPaths.FamilyOf(processPath) : null;
        var entries = Programs(startMenu)
            .Where(app => app.TargetPath is { } target
                ? string.Equals(target, processPath, StringComparison.OrdinalIgnoreCase)
                : family is not null && app.ParsingName.StartsWith(family + "!", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var entry = entries switch
        {
            [var only] => only,
            _ when family is not null => entries.FirstOrDefault(app => app.ParsingName.Equals(family + "!App", StringComparison.OrdinalIgnoreCase)),
            _ => null,
        };
        return entry is not null ? Shell(entry)
            : packaged ? null
            : new ProgramLaunch(processPath, [], null);
    }

    // An elevated window's program by its process name: the one entry whose exe has that name. Without exactly one
    // there is no path to fall back on, so nothing.
    static ProgramLaunch? ForName(string processName, IReadOnlyList<StartMenuApp> startMenu) =>
        Refused(processName + ".exe") ? null
        : Programs(startMenu)
            .Where(app => app.TargetPath is { } target
                && Path.GetFileNameWithoutExtension(target).Equals(processName, StringComparison.OrdinalIgnoreCase))
            .ToList() is [var only] ? Shell(only) : null;

    // Never started again from a window row:
    //   Deskbar         a second copy is refused by the single-instance check, and an elevated one could not be reached
    //                   by Petre's ordinary programs;
    //   the frame host  it holds every framed app's window and is no program of its own;
    //   File Explorer   an elevated explorer.exe hands itself back to the running, unelevated shell, so the UAC prompt
    //                   would be asked for and an ordinary window would open.
    static bool Refused(string exe) =>
        exe.StartsWith("Deskbar", StringComparison.OrdinalIgnoreCase)
        || exe.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)
        || IsExplorer(exe);

    // An uninstaller shortcut can point at the program's own exe with different arguments; skip those, as the launch
    // catalogue does, so "Run as administrator" never offers to uninstall.
    static IEnumerable<StartMenuApp> Programs(IReadOnlyList<StartMenuApp> startMenu) =>
        startMenu.Where(app => !app.Name.Contains("uninstall", StringComparison.OrdinalIgnoreCase));

    static ProgramLaunch Shell(StartMenuApp entry) => new(AppsFolder + entry.ParsingName, [], null);

    static bool IsExplorer(string program) =>
        Path.GetFileName(program).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);
}
