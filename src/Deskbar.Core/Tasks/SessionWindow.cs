using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tasks;

// THE WINDOW AN INTERACTIVE CLAUDE SESSION RUNS IN, found from its process (Deskbar task 0045ddbf, Deskbar-reports #18:
// "terminal isn't even opening from the task", on Windows Server 2022, which has no Windows Terminal).
//
// Open Claude on a task whose session is an interactive one (a terminal or VS Code tab somebody sits in, not a
// `claude --bg` job) only ever looked for a VS Code window showing the session's folder. A session in a console window
// (the one Deskbar opens when a start needs the trust prompt answered, say) has no such window, so the click did
// nothing at all, not even a line saying why.
//
// `claude agents --json` gives an interactive row the pid of its process, and the window holding the session is owned
// by that process or one above it:
//
//   * A classic console window (conhost) reports the console's FIRST client as its owner, not conhost.exe (measured
//     2026-12-03 on Windows 11: a console started on cmd.exe running ping reported cmd.exe's pid for its
//     ConsoleWindowClass window). That first client is the program the console was opened on, so claude.exe itself
//     when Deskbar opened the console on it, or the shell claude was typed into: either way an ancestor of the
//     session's process, or the process itself.
//   * Windows Terminal starts each tab's program as a child of WindowsTerminal.exe, which owns the window.
//
// So the walk goes up from the session's process, nearest first, and the first process that owns a window Deskbar
// knows is the answer. It stops before it can reach a process whose windows are never the session's:
//
//   * VS Code's windows all belong to one Code.exe whatever folder they show (EditorFolder's header), so they are left
//     to the folder rule the caller falls back to, which can tell them apart. The walk ends at the first Code process
//     too (review finding 1): above VS Code is whatever started it (GitExtensions, a terminal, a file manager), whose
//     window is never the session's, and bringing it forward would beat the editor window the folder rule finds.
//   * explorer.exe sits at the top of anything started from the Start menu or a shortcut; its windows are folders and
//     the taskbar, never a terminal.
//   * Deskbar itself (passed in as `self`, since the release exe carries its version in its name): it may have started
//     the console, and its own bar is not the session's window.
//
// A process with several windows (Windows Terminal runs every window in one process) answers with the first Deskbar
// knows; the walk cannot tell its tabs apart, and one of its windows is better than none.
public static class SessionWindow
{
    // How far up the walk goes. The measured chains reach the window's owner in one to three steps (claude.exe <- its
    // launcher <- the shell or WindowsTerminal.exe); eight leaves room for wrappers without climbing much further.
    const int MostSteps = 8;

    // Processes whose windows are never a session's, and at which the walk ends (see the header): explorer, and VS Code
    // by the names EditorFolder.IsEditor knows it by.
    static readonly IReadOnlyList<string> NeverHolds = ["explorer", "Code", "Code - Insiders"];

    // What a session's own process is called: claude.exe, or node.exe for a Claude Code installed with npm (as
    // ClaudeProcess counts them).
    static readonly IReadOnlyList<string> SessionProcess = ["claude", "node"];

    // How much later than the row's startedAt the process may have started and still be the session's. The row's moment is
    // the session's, set a little after its process started, and later still after a /resume inside the same process, so
    // only a process started well AFTER it is a stranger.
    static readonly TimeSpan StartSlack = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The window holding the session whose process is <paramref name="pid"/>, among <paramref name="windows"/>: one owned
    /// by that process or the nearest ancestor that owns any, VS Code's excepted. None when the process is gone, cannot be
    /// read, is not a Claude process started by <paramref name="startedAt"/> (Windows reused the pid after the list was
    /// read: review finding 4), or nothing up the chain owns a window; the caller then falls back to the editor window of
    /// the session's folder.
    /// </summary>
    public static Maybe<WindowHandle> Of(IProcessTree tree, int pid, Maybe<DateTimeOffset> startedAt, IEnumerable<WindowInfo> windows, int self)
    {
        // VS Code's windows are left to the folder rule (see the header).
        var candidates = windows.Where(w => !EditorFolder.IsEditor(w)).ToList();
        var session = tree.Of(pid).Where(process =>
            SessionProcess.Contains(process.Name, StringComparer.OrdinalIgnoreCase)
            && (startedAt.HasNoValue || process.Started is null || process.Started <= startedAt.Value + StartSlack));
        return Chain(tree, session, MostSteps)
            .TakeWhile(process => process.ProcessId != self
                && !NeverHolds.Contains(process.Name, StringComparer.OrdinalIgnoreCase))
            .Select(process => candidates.TryFirst(w => w.ProcessId == process.ProcessId).Map(w => w.Handle))
            .FirstOrDefault(window => window.HasValue, Maybe<WindowHandle>.None);
    }

    // The process and the processes above it, nearest first, at most `steps` of them. IProcessTree.Of already reports a
    // parent that is gone or younger than its child (a reused pid) as 0, which ends the walk, so every step is a real
    // ancestor.
    static IEnumerable<ProcessFacts> Chain(IProcessTree tree, Maybe<ProcessFacts> from, int steps) =>
        steps > 0 && from is { HasValue: true } process
            ? Chain(tree, process.Value.ParentProcessId > 0 ? tree.Of(process.Value.ParentProcessId) : Maybe<ProcessFacts>.None, steps - 1)
                .Prepend(process.Value)
            : [];
}
