namespace Deskbar.App;

// ONE REDRAW FOR A BURST OF PULSES (Deskbar task 2241c4ac, "Coalesce the tasks board redraws").
//
// WHY. A 60 s dotnet-trace of 2.6.278 on the UI thread put TasksBoard.View at 1.6 s of the thread's 6.4 busy seconds.
// The board used to redraw synchronously on every pulse it hears: each commit of the task list (TaskService.Changed),
// each new read of Claude's sessions (ClaudeTaskActions.Changed), each new view of what this PC hosts, each goal change
// and each workspace state change the window shows. A session read alone often pulses twice (the list, then the
// reconcile's commit), so the whole view was made twice back to back, and the first one was thrown away at once.
//
// WHAT. Those background pulses now ask for a redraw (RefreshSoon) instead of drawing. The first one of a burst queues
// one Refresh through the App's seam (redrawLater); every pulse after it, until that Refresh runs, only finds it
// already queued. Any Refresh that runs in between, a click's own redraw above all, draws the board as it is now and
// takes the queued one with it (Refresh clears `redrawPending`), so a click followed by its own commit's pulse draws
// once, not twice.
//
// WHEN. The App queues the Refresh on the dispatcher at DataBind priority, one step below Normal and above Render. Below
// Normal, so every pulse already queued at Normal (the ObserveOn hops from the session reader and RemoteHosting) runs
// first and joins the same redraw. Above Render, so the redraw still lands in the frame the change happened in: a click
// whose result only comes back through TaskService.Changed (a rename, a comment) never shows its old state for a frame.
// A Background priority would have coalesced more but would have painted that stale frame first.
//
// WHAT STAYS SYNCHRONOUS. Every redraw the board starts itself (the 50-odd Refresh calls after a click, a filter, a
// view switch) draws at once, as before, since the code after them reads the window (ScrollToSelected, Glow,
// ShowInboxSection). And a commit that pulses while one of Petre's own moves runs (Moving, TasksBoard.LineHold.cs) is
// drawn inline too: the held list takes that draw's arrangement as the one it keeps, so it must happen while the
// `moving` flag is up.
//
// THE TESTS pass no seam, so RefreshSoon draws at once there and every test keeps reading the window straight after the
// pulse, as it always did.
public sealed partial class TasksBoard
{
    // How a coalesced redraw is queued (the App: Dispatcher.BeginInvoke at DataBind priority). Null (the tests): none is
    // queued and RefreshSoon draws at once.
    readonly Action<Action>? redrawLater;

    // A coalesced Refresh is queued and has not run yet. Read and written on the UI thread only: every pulse that calls
    // RefreshSoon arrives there (TaskService pulses on the thread that commits, which is the UI thread; the others are
    // moved there by ObserveOn or OnUiThread before they reach the board).
    bool redrawPending;

    // How many pulses asked for a redraw and how many redraws they cost, since the last trace line (TraceCoalesced). The
    // difference is what coalescing saved; read with the trace on (docs/claude/instrumentation.md).
    int askedSinceTrace;
    int drawnSinceTrace;

    /// <summary>
    /// A background pulse's redraw: queued once for the whole burst it belongs to, and dropped when a Refresh runs first
    /// (see the header). Without a seam (the tests) the board draws at once.
    /// </summary>
    internal void RefreshSoon()
    {
        if (redrawLater is null)
        {
            Refresh();
            return;
        }
        askedSinceTrace++;
        if (redrawPending) return;
        redrawPending = true;
        redrawLater(RunPendingRedraw);
    }

    // The queued redraw. Skipped when a Refresh ran since it was queued (it already drew the newer board), or when the
    // board was disposed while it waited.
    void RunPendingRedraw()
    {
        if (!redrawPending || disposed) return;
        drawnSinceTrace++;
        Refresh();
    }

    // Draws a queued redraw now, before something that reads the window from outside the board's own redraws (Reveal,
    // asked by the App right after it changed the selection): the line it scrolls to may only arrive with that redraw.
    void FlushPendingRedraw()
    {
        if (redrawPending && !disposed) Refresh();
    }

    // One trace line a minute, while the trace is on and a pulse asked for a redraw: how many pulses asked and how many
    // redraws they cost, then both counts start again. Run by the board's minute tick (the constructor), never on a hot
    // path.
    void TraceCoalesced()
    {
        if (askedSinceTrace == 0) return;
        if (ClickTrace.On)
            ClickTrace.Write($"tasks board: {askedSinceTrace} background pulses asked for a redraw, {drawnSinceTrace} queued redraws drawn");
        askedSinceTrace = 0;
        drawnSinceTrace = 0;
    }
}
