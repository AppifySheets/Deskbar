using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;

namespace Deskbar.Core.Tasks;

// KEEPS THE PERMISSION DESK HONEST while Deskbar runs (Allow / Deny from a task's page). A question must leave the page
// the moment nobody can answer it there any more, because the terminal's own dialog is drawn the whole time (probe Q1,
// 2026-11-26) and the user may well answer there. Every way out deletes the question's slot, and a hook script whose
// slot is gone exits printing nothing, so a late or orphaned answer is harmless:
//
//   * `shown` goes false (the setting off, the task hooks off, the Inbox look off): every question is released;
//   * a read of `claude agents --json` no longer shows the question's session as "blocked" (its state while a
//     permission prompt waits, measured in the spike: "status":"waiting","waitingFor":"permission prompt",
//     "state":"blocked", with a process: a row with no pid is a session that ended, task 9c9dcdb0): the user answered in
//     the terminal, or the session went. Only questions older than the read
//     count (ListLag), because a list read before a question arrived cannot show it. That list holds background sessions only, so it judges only their questions (PermissionDesk.Pending.Listed);
//   * every `expireEvery` the questions held past their hold go (PermissionDesk.HeldFor, or UnwatchedHeldFor for a dialog
//     nothing can watch), and so do those of terminal and VS Code
//     sessions (and of background ones the list cannot judge) whose transcript went on past the question (PermissionDesk.Settle, TranscriptMark): the user answered in
//     the session's own dialog. That look costs a file-size check per question while nothing has been written;
//   * on the same tick, the questions whose hook script stopped touching its heartbeat file (PermissionDesk.Quiet): the
//     script was killed or its session's console went, so nothing would read a click;
//   * Dispose (Deskbar exits): every question is released.
//
// The session's own hook events take questions off too: SessionEnd, and SessionStart for a resumed session, all of them;
// Stop, Interrupt and UserPromptSubmit the main thread's (PermissionDesk.TurnWentOn). That is in
// RemoteControl.Permission (QuestionsSettledBy), called from RemoteControl.ClaudeHook, where those events arrive. Everything here runs on `scheduler`, the UI thread in the app,
// which is where the pipe's handler and the page's clicks use the desk too.
public sealed class PermissionKeeper : IDisposable
{
    /// <summary>The state a listed session has while a permission prompt waits (spike, runs B2 and B5).</summary>
    public const string Blocked = "blocked";

    /// <summary>How much older than a list's arrival a question must be for the list to speak for it.</summary>
    public static readonly TimeSpan ListLag = TimeSpan.FromSeconds(10);

    /// <summary>How often questions held too long are taken off.</summary>
    public static readonly TimeSpan ExpireEvery = TimeSpan.FromSeconds(5);

    readonly PermissionDesk desk;
    readonly CompositeDisposable subscriptions = [];

    public PermissionKeeper(PermissionDesk desk, IObservable<bool> shown, IObservable<IReadOnlyCollection<ClaudeAgent>> lists,
        IScheduler scheduler, Func<DateTimeOffset> now)
    {
        this.desk = desk;
        // Not the questions this PC relays to the paired client: the client draws them, by its own setting and look (hosted
        // cards plan, R3). The server's relay releases those when this PC's permission setting goes off.
        subscriptions.Add(shown.DistinctUntilChanged().ObserveOn(scheduler).Where(on => !on).Subscribe(_ => desk.ReleaseAllButRelayed()));
        // Blocked AND running (task 9c9dcdb0): Claude Code goes on listing a background session whose process ended, with no
        // pid and its last state, "blocked" included (ClaudeAgent.HasProcess). Such a row asks nobody anything. The hook
        // script it started can outlive it (nothing ends a child process when its parent dies on Windows) and keep
        // beating, so Quiet would not take the card off either, and with a day's hold the card would sit on the page that
        // long, its click writing an answer nothing acts on.
        subscriptions.Add(lists.ObserveOn(scheduler).Subscribe(list =>
            desk.Keep(session => list.Any(a => a.SessionId == session && a.HasProcess && a.State.GetValueOrDefault("") == Blocked),
                now() - ListLag)));
        subscriptions.Add(Observable.Interval(ExpireEvery, scheduler).Subscribe(_ =>
        {
            desk.Expire();
            desk.Settle();
            // A question whose hook script stopped beating: the script is gone, so a click would answer nothing (task
            // ca73633d, PermissionDesk.Quiet).
            desk.Quiet();
        }));
    }

    public void Dispose()
    {
        subscriptions.Dispose();
        desk.ReleaseAll();
    }
}
