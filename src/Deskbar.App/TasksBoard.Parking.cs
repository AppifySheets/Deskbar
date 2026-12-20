using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// PARK TASK WINDOWS THAT DON'T NEED YOU (Deskbar task 878ffef8). The rule is TaskWindowParking (in Core, with the why), the
// workspace is WorkspaceManager.ParkingFor (one Parked workspace per group); this is the board doing the moving.
//
// WHEN IT LOOKS. Returns on every redraw of the board (a task changed: the moment a task asks, its window should come
// back) and on a minute's tick; parks on the tick only, since the ten untouched minutes need a clock anyway and a redraw
// comes many times a minute, each pass asking Windows where every task window is (review of task 878ffef8).
//
// WHAT IT NEVER DOES (review of task 878ffef8):
//   - move a window on the desktop in front, either way. A window he is reading beside another app, or scrolling with
//     the wheel, is never activated, so "untouched" cannot tell; and a return that empties the Parked workspace while he
//     stands on it would remove that desktop from under him. Both are settled at a later tick, once he has gone;
//   - park from a throwaway (ParkingFor refuses), an unnamed desktop, or a window the shell has not placed yet;
//   - fall back to the desktop in front when a park fails: the move goes through the manager to the Parked workspace's
//     own desktop or not at all (PutTaskWindowBack would put it in front of him);
//   - run inside itself: ParkingFor makes desktops and persists, and those COM calls and the bar's pulse pump messages,
//     so a redraw arriving mid-pass would see no Parked workspace yet and make a second one. A pass asked for while one
//     runs makes the running one go round again, the way RememberOpenWindows does.
//
// WHERE IT GOES BACK. To the workspace it left (parkedFrom, saved with the open windows so a restart keeps it), else its
// task's workspace, else the workspace the Parked one was first made from, else the desktop in front (the task asks him,
// so in front is a fine answer). Through PutTaskWindowBack: moved, not raised, not activated, no switch; the bar's glow
// and the task's line say it asks.
//
// THE SWITCH. Manage's "Park task windows that don't need you" (AppState.ParkTaskWindows). Off, every parked window comes
// back at the next tick and nothing parks.
public sealed partial class TasksBoard
{
    // The workspace each parked window left, by task (see WHERE IT GOES BACK). Saved with the open windows
    // (OpenTaskWindow.ParkedFrom) and read back by RestoreWindows.
    readonly Dictionary<Guid, Guid> parkedFrom = [];

    // The re-entrancy guard (see WHAT IT NEVER DOES), and whether a pass asked for meanwhile may park.
    bool parking;
    bool parkAgain;
    bool parkAgainMayPark;

    // One pass over the open task windows: each one parks, comes back or stays (TaskWindowParking.Decide). `mayPark`
    // false: returns only (a redraw). Without WorkspaceOfWindow (the tests) nothing is known of where a window is, so
    // nothing moves.
    void ParkWindows(bool mayPark)
    {
        if (shutDown || restoring || WorkspaceOfWindow is null || taskWindows.Count == 0) return;
        if (parking)
        {
            parkAgain = true;
            parkAgainMayPark |= mayPark;
            return;
        }
        parking = true;
        try
        {
            var again = mayPark;
            do
            {
                parkAgain = false;
                parkAgainMayPark = false;
                var moved = taskWindows.ToList().Aggregate(false, (any, pair) => ParkOne(pair.Key, pair.Value, again) || any);
                // The list a start reopens follows the move (where each window is, and where a parked one goes back to).
                if (moved) RememberOpenWindows();
                again = parkAgainMayPark;
            }
            while (parkAgain && !shutDown);
        }
        catch (Exception ex)
        {
            // Never let a pass end the subscription it runs in (the minute tick, the board's redraw).
            ClickTrace.Write($"task window parking: pass failed: {ex.Message}");
        }
        finally
        {
            parking = false;
        }
    }

    // One window's step (see the header). True when it moved.
    bool ParkOne(Guid id, TaskDetailWindow window, bool mayPark)
    {
        // Closed while an earlier window's COM call pumped messages.
        if (!taskWindows.ContainsKey(id) || window.ListedHandle == 0) return false;
        var task = tasks.Board.Tasks.TryFirst(t => t.Id == id);
        if (task.HasNoValue) return false;
        // A redraw only calls windows back, so a window whose task asks nothing and is not closed is skipped before the
        // question to Windows below, a COM call that pumps messages (review of task 878ffef8).
        if (!mayPark && manager.State.ParkTaskWindows && task.Value.Status != TaskStatus.Closed
            && !TaskWindowParking.NeedsYou(task.Value, AsksYou(task.Value))) return false;
        // A window opened a moment ago (a start reopening it, a click) may not be on its desktop yet: the App moves it
        // there over a couple of seconds. Read now, a parked one would look taken out of Parked and forget where it came
        // from (review of task 878ffef8), so it is left to a later pass.
        if (now() - window.LastTouched < SettleAfterOpen) return false;
        var hwnd = window.ListedHandle;
        var on = WorkspaceOfWindow!(hwnd);
        if (on.HasNoValue) return false;
        // Nothing moves on the desktop in front (see WHAT IT NEVER DOES), and nothing is concluded from it either.
        var front = manager.CurrentWorkspaceId;
        if (front.HasValue && front.Value == on.Value) return false;
        var onParked = manager.IsParking(on.Value);
        // A window found off a Parked workspace that was parked (a click brought it back, Petre moved it, a return
        // landed) has nowhere to go back to, and it counts as touched, so it is not parked again at the next tick from
        // where he put it (review of task 878ffef8).
        if (!onParked && parkedFrom.Remove(id)) window.LastTouched = now();
        var move = manager.State.ParkTaskWindows
            ? TaskWindowParking.Decide(task.Value, AsksYou(task.Value), onParked, window.IsActive, window.HasUnsent,
                window.LastTouched, now())
            : onParked ? ParkMove.Return : ParkMove.Stay;
        return move switch
        {
            ParkMove.Park when mayPark => Park(id, task.Value, hwnd, on.Value, front),
            ParkMove.Return => Return(id, task.Value, window, hwnd, on.Value),
            _ => false,
        };
    }

    // How long after a window opens it is left alone (see ParkOne): the App's placement retries for about two seconds.
    static readonly TimeSpan SettleAfterOpen = TimeSpan.FromSeconds(5);

    // Whether the window waits on a Parked workspace now (its place is then not saved as the shared one, see OpenWindow).
    bool OnParkedWorkspace(nint hwnd) =>
        WorkspaceOfWindow?.Invoke(hwnd) is { HasValue: true } on && manager.IsParking(on.Value);

    // Whether the task's line asks Petre for a click although the task counts as working: its session waits on a
    // permission card, or asked in the session itself (the marks the bar's Waiting-on-you lines carry for a question).
    bool AsksYou(TaskItem task) => InboxMarkOf(task) is InboxMark.Asks or InboxMark.AsksPermission;

    // To the group's Parked workspace, on its own desktop or not at all (see WHAT IT NEVER DOES).
    bool Park(Guid id, TaskItem task, nint hwnd, Guid from, Maybe<Guid> front)
    {
        var parked = manager.ParkingFor(from)
            // Not onto the desktop in front either: Petre standing on the Parked workspace would see windows arrive.
            .Ensure(p => !front.HasValue || front.Value != p.Id, "its Parked workspace is the one in front")
            .Bind(p => p.DesktopId is { } desktop
                ? manager.MoveWithoutMemory(new WindowHandle(hwnd), desktop).Map(() => p)
                : Result.Failure<Workspace>($"'{p.Name}' has no desktop"));
        ClickTrace.Write($"task window parking: task {id.ToString()[..8]} ({task.Status}) " +
                         (parked.IsSuccess ? $"parked in '{parked.Value.Name}'" : $"stays: {parked.Error}"));
        if (parked.IsSuccess) parkedFrom[id] = from;
        return parked.IsSuccess;
    }

    // Back to where it left (see WHERE IT GOES BACK), quietly.
    bool Return(Guid id, TaskItem task, TaskDetailWindow window, nint hwnd, Guid parkedOn)
    {
        var live = (Func<Guid, bool>)(w => manager.State.Workspaces.Any(x => x.Id == w && !x.Parking && x.DesktopId is not null));
        var target = parkedFrom.TryGetValue(id, out var left) && live(left) ? Maybe.From(left)
            : task.WorkspaceId.Where(live) is { HasValue: true } own ? own
            : manager.State.Workspaces.TryFirst(w => w.Id == parkedOn).Bind(w => Maybe.From(w.BrokenOutFrom ?? Guid.Empty)).Where(live);
        ClickTrace.Write($"task window parking: task {id.ToString()[..8]} asks, back to " +
                         target.Bind(t => manager.State.Workspaces.TryFirst(w => w.Id == t)).Map(w => $"'{w.Name}'").GetValueOrDefault("the desktop in front"));
        if (PutTaskWindowBack is not { } putBack) return false;
        // The App's move takes a moment and may fail (it says so only in the trace). So parkedFrom stays until a later
        // pass finds the window off the Parked workspace (ParkOne), and a failed move is tried again, to the same place.
        putBack(hwnd, target);
        return true;
    }
}
