using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A TASK'S OWN WORKSPACE, the close's half (Deskbar task 683b662c; Core's Tasks/OwnWorkspace.cs has the design, and
// TasksBoard.OwnWorkspace.cs makes it). Petre picked B from the mockup, whose rules for the end of it were:
//   - When the task closes, its windows go back to the task's workspace and the workspace is deleted. A window is never
//     closed.
//   - If he closes the workspace himself (moves or closes its windows, so the throwaway empties and goes), the task goes
//     back to sharing its workspace's row, and the offer stays hidden for that task.
// So after every change to the tasks, each task that names an own workspace is looked at:
//   - closed, and its workspace still a throwaway: every window in it is moved to the task's workspace (AssignWindow,
//     without following, which also teaches the folder tier that a VS Code window lives there again), then the emptied
//     workspace is deleted at once (DeleteWorkspaceIfEmpty; a window that would not move keeps it until the 5s sweep's
//     RemoveEmptiedBreakOuts finds it empty). The record is cleared. A workspace Petre renamed is a proper workspace now
//     (RenameWorkspace clears BrokenOut): it and its windows stay, and only the record goes.
//   - open, and its workspace gone: the record is cleared and the offer hidden.
// Posted to the dispatcher (ObserveOn), never run inside the change that caused it: clearing the record is itself a
// change, and running inline would re-enter the commit.
//
// NOT DURING THE CLOSE'S UNDO WINDOW (review of this change). A close from the bar or the panel is applied at once and
// undone with Undo for FloatingBar.UndoWindow after it, and Undo is exact (Ruling 31). Tearing the workspace down at once
// would leave a mis-clicked tick with its windows scattered and no workspace to reopen into. So a task closed less than
// SettleAfterClose ago is left alone, and the pass runs again once that much time has passed.
//
// NOT TWICE AT ONCE (review of this change). Moving windows makes COM calls that pump messages, so another posted pass
// can run in the middle of this one; `settling` turns it away, and the record is cleared before the windows move.
public partial class App
{
    IDisposable? ownWorkspaceWatch;

    // The undo window and a margin, so the pass after it finds the close final (see the header).
    static readonly TimeSpan SettleAfterClose = FloatingBar.UndoWindow + TimeSpan.FromSeconds(2);

    bool settlingOwnWorkspaces;

    // Called once at start-up with the tasks, on the UI thread; disposed with the app. A pass on every change to the
    // tasks, and one more SettleAfterClose after each (the undo window above), both on the UI scheduler.
    void StartOwnWorkspaces(WorkspaceManager workspaces, TaskService taskService, System.Reactive.Concurrency.IScheduler uiScheduler) =>
        ownWorkspaceWatch = taskService.Changed
            .SelectMany(_ => Observable.Return(System.Reactive.Unit.Default)
                .Concat(Observable.Timer(SettleAfterClose, uiScheduler).Select(_ => System.Reactive.Unit.Default)))
            .ObserveOn(uiScheduler)
            .Subscribe(_ => SettleOwnWorkspaces(workspaces, taskService));

    // One pass over the tasks that name an own workspace (see the header). Cheap: few tasks ever have one.
    void SettleOwnWorkspaces(WorkspaceManager workspaces, TaskService taskService)
    {
        if (settlingOwnWorkspaces) return;
        settlingOwnWorkspaces = true;
        try
        {
            var now = DateTimeOffset.Now;
            taskService.Board.Tasks
                .Where(t => t.OwnWorkspace.HasValue)
                .Where(t => t.IsOpen || now - t.UpdatedAt >= SettleAfterClose)
                .ToList()
                .ForEach(task =>
                {
                    var own = task.OwnWorkspace.Value;
                    var workspace = workspaces.State.Workspaces.TryFirst(w => w.Id == own);
                    if (task.IsOpen)
                    {
                        if (workspace.HasValue) return;
                        ClickTrace.Write($"own workspace: task {task.Id.ToString()[..8]}'s went away, offer hidden");
                        taskService.SetOwnWorkspace(task.Id, Maybe<Guid>.None);
                        taskService.HideOwnWorkspaceOffer(task.Id);
                        return;
                    }
                    // The record first, so a pass that runs while the windows move finds nothing left to do.
                    taskService.SetOwnWorkspace(task.Id, Maybe<Guid>.None);
                    if (workspace is { HasValue: true, Value.BrokenOut: true })
                        SendWindowsBack(workspaces, task, own);
                });
        }
        finally
        {
            settlingOwnWorkspaces = false;
        }
    }

    // A closed task's own workspace emptied into the task's workspace and deleted (see the header). With no task
    // workspace to go back to (a task on none, or one deleted since), the throwaway's own home is used, the workspace it
    // was made from (TaskHomeOf); with none at all, the windows stay in it, and it is an ordinary throwaway from then on,
    // which goes once they leave.
    static void SendWindowsBack(WorkspaceManager workspaces, TaskItem task, Guid own)
    {
        var back = task.WorkspaceId.Where(id => workspaces.State.Workspaces.Any(w => w.Id == id))
            .Or(() => workspaces.TaskHomeOf(own).Where(id => id != own));
        var windows = workspaces.WindowsIn(own);
        ClickTrace.Write($"own workspace: task {task.Id.ToString()[..8]} closed, {windows.Count} window(s) back");
        back.Tap(home => windows.ToList().ForEach(window =>
            workspaces.AssignWindow(window, home, allowFollow: false)
                .TapError(error => ClickTrace.Write($"own workspace: window {window.Value:X} not moved back: {error}"))));
        workspaces.DeleteWorkspaceIfEmpty(own)
            .TapError(error => ClickTrace.Write($"own workspace: left for the sweep: {error}"));
    }
}
