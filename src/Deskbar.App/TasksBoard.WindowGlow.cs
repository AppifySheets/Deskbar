using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A TASK WINDOW GLOWS WHILE ITS TASK WAITS ON YOU (Deskbar task 65ddc874). Petre, of three task windows on the bar (each
// wearing Deskbar's icon): "blink these windows as did vscode for a question or waiting on me". A session that ran in VS
// Code made its editor window glow orange on the bar when it asked (WorkspaceManager.RequestAttention, the row's Asks).
// A session that runs in the background has no editor window, and the window Petre keeps for its task is a task window
// (TaskDetailWindow), so that window glows instead, with the same orange pulse (FloatingBar.Glows).
//
// WHEN. While the task's own Inbox mark is one of the marks that wait on him (ClaudeRuns.WaitsOnYou): a question, a
// permission, a merge or a deploy to do, a session that went quiet, a finished task to try.
// Since Deskbar task d696b5fd (pick A, "i want to be alerted to things i need to attend to, but not all questions") only
// those of them that alert (ClaudeRuns.Alerts): a session stuck on a permission or a dialog, or a task with other people
// in it that waits on him. The rest of the paragraph still holds for those. The mark is the one the panel
// draws (InboxMarkOf), so a question he has already replied to, which the panel moves to the Claude tab, does not glow.
//
// UNTIL. As VS Code's did: until he looks at the window (it is activated), or the task stops waiting on him. Looking marks
// that ASK seen, keyed by the mark and the moment the question began to stand (AskKeyOf), so a new question, or the same
// task moving on from a question to "finished", glows again. A window he is already in when the ask arrives never starts
// glowing: a blink in front of him would only say what he can see (the rule RequestAttention and OnFlashed keep). Not the
// manager's rule (glow until answered, FloatingBar.Glows): a task's question stays on the bar's Waiting on you lines and in
// the window itself, so the glow only has to bring him to the window once, and a window he chose to leave for later does
// not blink at him all day.
//
// HOW THE BAR HEARS. The bar asks WindowAsks for each row as it draws it, and a change of the glowing set asks it to draw
// again (GlowingWindowsChanged): a task change by itself only repaints the bar's task lines, not its window rows. Live
// only, like every other glow: a restart forgets what was seen, and an open question glows once more.
public sealed partial class TasksBoard
{
    // The ask each task's window was looked at with (AskKeyOf), by task id. Dropped when the window closes.
    readonly Dictionary<Guid, string> seenAsks = [];

    // The task windows glowing as of the last sync, by window handle. Read by the bar on every rebuild, so a snapshot that
    // is replaced whole rather than a set changed in place.
    IImmutableSet<nint> glowingWindows = ImmutableHashSet<nint>.Empty;

    /// <summary>
    /// Called when the set of glowing task windows changes, so the bar redraws its window rows (App wires it to
    /// FloatingBar.RequestRebuild). Never called while the set stays as it was.
    /// </summary>
    internal Action? GlowingWindowsChanged { get; init; }

    /// <summary>Whether this window is a task window whose task waits on the user and which has not been looked at since.</summary>
    internal bool WindowAsks(nint hwnd) => glowingWindows.Contains(hwnd);

    // What the task asks of Petre now, or none while it waits on nothing from him: its mark and when its question began to
    // stand (RepliedTasks.AskedAt: a restored question counts from its restore), so a fresh ask is a new key.
    Maybe<string> AskKeyOf(TaskItem task) =>
        // Only what alerts (Deskbar task d696b5fd, ClaudeRuns.Alerts): a stuck session, or others waiting on him. A plain
        // question, merge, deploy or finished task waits in the Inbox without blinking.
        InboxMarkOf(task) is var mark && ClaudeRuns.Alerts(task, mark)
            ? $"{mark}|{RepliedTasks.AskedAt(task):O}"
            : Maybe<string>.None;

    // Works the glowing set out again from the board and the open windows, and tells the bar when it changed. A window that
    // is active right now has its ask seen on the spot (see the header), and one whose handle does not exist yet (it is
    // still opening) is skipped until the next sync.
    void SyncWindowGlow()
    {
        var asks = taskWindows
            .Select(pair => (Id: pair.Key, Window: pair.Value,
                Ask: tasks.Board.Tasks.TryFirst(t => t.Id == pair.Key).Bind(AskKeyOf)))
            .ToList();
        // A task that waits on nothing from him now forgets what was seen. Its next ask can carry the same key, because
        // AskedAt moves only on an ask, a create or Done: a second permission card, a question back after his reply (the
        // turn ended without `task ask`), a second hand-back. Without this, those would never glow.
        asks.Where(a => a.Ask.HasNoValue).ToList().ForEach(a => seenAsks.Remove(a.Id));
        // Seen on the spot: the window he is in. Recorded before the set is taken, so it never glows at all.
        asks.Where(a => a.Ask.HasValue && a.Window.IsActive).ToList()
            .ForEach(a => seenAsks[a.Id] = a.Ask.Value);
        var glowing = asks
            .Where(a => a.Ask.HasValue && seenAsks.GetValueOrDefault(a.Id) != a.Ask.Value && a.Window.ListedHandle != 0)
            .Select(a => a.Window.ListedHandle)
            .ToImmutableHashSet();
        if (glowing.SetEquals(glowingWindows)) return;
        glowingWindows = glowing;
        // Not while the app is going: Shutdown closes every task window, and a rebuild of the bar then would run after
        // the window monitor and the rings are gone.
        if (!shutDown) GlowingWindowsChanged?.Invoke();
    }

    /// <summary>
    /// The task's window was activated (its Activated event, wired in OpenWindow): whatever it asks now is seen, and the
    /// glow goes. Internal for the tests, whose hidden desktop never activates a window.
    /// </summary>
    internal void SeeWindow(Guid id)
    {
        tasks.Board.Tasks.TryFirst(t => t.Id == id).Bind(AskKeyOf).Tap(ask => seenAsks[id] = ask);
        SyncWindowGlow();
    }

    // The task's window closed: nothing of it is left to glow, and a window opened on it later starts afresh.
    void ForgetWindowGlow(Guid id)
    {
        seenAsks.Remove(id);
        SyncWindowGlow();
    }
}
