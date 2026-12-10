using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// PRIORITY TASKS SKIP THE START QUEUE (Deskbar task 861bbb5a). Petre: "ability to prioritize tasks, even if they're waiting
// on free resources or ai limits". A task he marks Priority (TaskItem.Priority: the checkbox at the top of its page, the
// line menu, `task priority id on|off`) has its session started, resumed and woken past the holds that make every other
// task wait its turn:
//
//   * the start cap and the usage pace (FreeSlots, AtCap): StartHere, ReleaseStarts, the keeper's Issue, CommentWaker;
//   * the machine-busy hold (BusyHold), which only ever feeds the pace, and its pause of running sessions (BusyPause);
//   * the usage watch's hold (PaceHold, the reload storm and the early limit alarms), which also only feeds the pace;
//   * the 85% and week reserve, and the reserve stop of a session already working (ReserveStop.Step's `priority`).
//
// What still stops it, because each must win over a mark that only says "do not make this wait":
//
//   * his own hold by hand (HeldByYou, `task hold`): he said stop for this very task;
//   * a dead Claude login (LoginHoldsStarts): every start would only fail;
//   * the last 5% of either window (UsagePace.PriorityHeld). He picked "run past the reserve too" and then added "leave 5%
//     and never go past that for ai reserve", so that 5% stays his. Claude's own limit reads as 100% there, so it stops a
//     priority task as well, and a session already stopped on it waits for the reset like any other (HeldByLimit).
//
// Read fresh at every gate from the board and the pace input, never cached: unticking the box puts the task back in the
// queue on the next poll, and the 5% line is crossed the moment the meter says so.
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// Whether the task is a priority task that Deskbar may start, resume or wake now past the queue's holds (see the
    /// header). False for an ordinary task, a closed one, one he holds by hand, while the login is dead, and while either
    /// usage window is inside the 5% a priority task leaves. Called on the UI thread.
    /// </summary>
    public bool PriorityRuns(Guid taskId) => Current(taskId) is { HasValue: true } task && PriorityRuns(task.Value);

    bool PriorityRuns(TaskItem task) =>
        task is { Priority: true, IsOpen: true }
        && !HeldByYou(task.Id)
        && !LoginHoldsStarts()
        && PriorityHeld().HasNoValue;

    /// <summary>
    /// The decision while either usage window is inside the room a priority task leaves (UsagePace.PriorityHeld), none
    /// otherwise: the one usage line a priority task stops at. Read from the same input as the pace itself.
    /// </summary>
    public Maybe<PaceDecision> PriorityHeld() => UsagePace.PriorityHeld(PaceInputNow());
}
