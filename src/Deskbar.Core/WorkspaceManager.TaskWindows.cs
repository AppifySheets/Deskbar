using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// WINDOWS A TASK'S SESSION MOVED (Deskbar task 683b662c, a task's own workspace; Tasks/OwnWorkspace.cs has the design).
// A task's own windows are its page, its sessions' VS Code windows and the windows its sessions moved with
// `deskbar move` (a browser opened for Petre, most of all). Nothing else ties a browser window to a task, so the move
// itself is the moment to note it: RemoteControl.Move notes every window a session moves, against the session's task.
// The note feeds the bar line's offer (it counts toward OwnWorkspace.OfferAt) and "Own workspace" (it moves along).
//
// Live-only, like heldAWindow: after a restart the windows are not known to be the task's until its session moves them
// again. A window keeps its note until it closes; the process id is kept beside the task, so a handle Windows hands to a
// new window after the old one closed is not taken for the old one.
public sealed partial class WorkspaceManager
{
    // A noted window's task and the process the window belonged to when it was noted.
    readonly Dictionary<WindowHandle, (Guid Task, int ProcessId)> taskWindowNotes = [];

    /// <summary>
    /// Notes <paramref name="window"/> as one of <paramref name="task"/>'s own windows (see the header). A window
    /// Deskbar does not know is not noted. A later note from another task's session takes the window over.
    /// </summary>
    public void NoteTaskWindow(WindowHandle window, Guid task)
    {
        if (knownWindows.TryGetValue(window, out var info))
            taskWindowNotes[window] = (task, info.ProcessId);
    }

    /// <summary>
    /// The windows noted for <paramref name="task"/> (<see cref="NoteTaskWindow"/>) that are still open, in no
    /// particular order. Notes of windows that closed are dropped on the way.
    /// </summary>
    public IReadOnlyList<WindowHandle> TaskWindowsOf(Guid task)
    {
        var gone = taskWindowNotes
            .Where(n => !knownWindows.TryGetValue(n.Key, out var info) || info.ProcessId != n.Value.ProcessId)
            .Select(n => n.Key)
            .ToList();
        gone.ForEach(w => taskWindowNotes.Remove(w));
        return taskWindowNotes.Where(n => n.Value.Task == task).Select(n => n.Key).ToList();
    }

    /// <summary>
    /// Every window Deskbar knows that lives in <paramref name="workspaceId"/> (<see cref="WorkspaceOf"/>), for a task's
    /// own workspace's close (App.OwnWorkspaces), which sends them back to the task's workspace.
    /// </summary>
    public IReadOnlyList<WindowHandle> WindowsIn(Guid workspaceId) =>
        knownWindows.Keys.Where(w => WorkspaceOf(w).Map(ws => ws.Id == workspaceId).GetValueOrDefault(false)).ToList();
}
