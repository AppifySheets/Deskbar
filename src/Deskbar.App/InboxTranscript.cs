using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE POLL OF A PAGE'S TRANSCRIPT (the Inbox page's chat: Claude's messages and steps). It keeps one question answered: what
// does the session of the task whose page is open say now? Nothing else in the app reads a transcript for display.
//
// THE RULES (the PM's rulings, 2026-11-26, and the plan, section 3):
//   * Deskbar only READS the transcript. Nothing here starts, stops, resumes or writes to a session.
//   * ONLY WHILE A PAGE IS OPEN, ONLY FOR THAT TASK'S ONE SESSION (ClaudeChatSource): no page, no reader object, no timer.
//     Follow starts it, Stop (the page closed, the view left the Inbox, the window closed) ends it and forgets the items,
//     Pause and Resume cover the panel being hidden and shown again with its page still open.
//   * THE READ IS OFF THE UI THREAD, one at a time (the reader keeps state and is not thread safe), about every two
//     seconds: after a read has finished the next is scheduled, so a slow disk can never stack reads. The result comes back
//     to the UI thread, where it is dropped if its reader was let go meanwhile (the page left, another session). A read that
//     ends after a Pause is kept, not dropped: the reader has moved its position past those lines, so a dropped result would
//     never be read again. No second read starts on a reader until its first has ended (readerBusy).
//   * AN IDLE POLL IS CHEAP: ClaudeChatReader answers at once when the file's length has not changed, and a session that
//     has ended is read once and then only looked at again for the state to change (a resume makes it live).
//     "ONCE" MEANS A READ THAT GOT SOMEWHERE (Deskbar task f5010c42, "i see this every time i restart deskbar in the
//     manager session"): a read that threw (null) or came back still at the file's start (ClaudeChatReader's answer to
//     an IOException) is not that once, and the next tick reads again. Right after a start the session list is not in
//     yet, so even a running manager reads as Ended, and one failed first read left its page with the owner's messages
//     and none of the replies (CLAUDE.md, "never cache a lookup failure that can succeed later").
//   * A TRACE, ONLY FOR A PAGE THAT ASKS FOR ONE (the manager's docked page, TasksWindow.FollowTranscript): each source it
//     is given and each read whose outcome differs from the last (its item count, or nothing), one line each, so the next
//     "the page shows no replies" names which it was. Written only while tracing is on (ClickTrace).
//   * NOTHING FROM A TRANSCRIPT IS WRITTEN ANYWHERE: no cache file, no trace line of its words (the trace below names only
//     the file, the session and how many items a read held). The items live in this object's memory
//     until Stop, and what the page draws from them is theirs.
//
// WHICH SESSION is asked on every tick, on the UI thread, from the board (the thread's own session states and the
// remembered transcript path), so a session that has just started (no file yet), one that ended and one that was resumed
// are all noticed at the next tick without a redraw of the page.
//
// The clock, the reader, the runner and the source are handed in, so every rule here is a test without a disk or a thread.
internal sealed class InboxTranscript
{
    /// <summary>The time between a read's end and the next read.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    readonly Func<Guid, ChatSource> sourceOf;
    readonly Func<Func<string, ChatUpdate>> newReader;
    readonly Action<Func<ChatUpdate?>, Action<ChatUpdate?>> run;
    readonly Func<TimeSpan, Action, IDisposable> timer;
    readonly Action changed;
    readonly Action<string>? trace;
    // The last read outcome traced (its item count, -1 for a read that got nothing): a line only when it changes.
    int? tracedOutcome;
    IDisposable? waiting;
    Func<string, ChatUpdate>? reader;
    // Whether a read is running on `reader` right now. It is cleared only by that read's own end, never by Stop, Pause or Resume:
    // the reader keeps state and is not thread safe, so no second read may start on it while one is out, however the page
    // came and went meanwhile (tester finding L4).
    bool readerBusy;
    bool paused, readOnce;

    /// <param name="sourceOf">Which transcript a task's page reads (TasksWindowActions.TranscriptOf); UI thread.</param>
    /// <param name="newReader">A new reader, whose Read is called off the UI thread, one call at a time.</param>
    /// <param name="run">Runs the first off the UI thread and hands its result to the second on the UI thread.</param>
    /// <param name="timer">A one-shot timer on the UI thread.</param>
    /// <param name="changed">Something the page draws has changed: new items, or another source.</param>
    /// <param name="trace">Where this page's source and read lines go (see the header); none for a page not traced.</param>
    public InboxTranscript(Func<Guid, ChatSource> sourceOf, Func<Func<string, ChatUpdate>> newReader,
        Action<Func<ChatUpdate?>, Action<ChatUpdate?>> run, Func<TimeSpan, Action, IDisposable> timer, Action changed,
        Action<string>? trace = null)
    {
        this.trace = trace;
        this.sourceOf = sourceOf;
        this.newReader = newReader;
        this.run = run;
        this.timer = timer;
        this.changed = changed;
    }

    /// <summary>The task whose page is followed, none while nothing is.</summary>
    public Guid? Task { get; private set; }

    /// <summary>The transcript chosen at the last tick.</summary>
    public ChatSource Source { get; private set; } = ChatSource.Nothing;

    /// <summary>The chat as the last read left it; none before the first read.</summary>
    public ChatUpdate? Latest { get; private set; }

    // The last read as the reader gave it, before Shaped: kept so a source that changes only in what Shaped reads (a stop
    // recorded after the read, ChatSource.StoppedTurn, task 1d876eae) is applied without reading the file again, which a
    // live session's reader would not do until the file grows.
    ChatUpdate? lastRead;

    // What the page shows of a read: up to a move (ClaudeChatSource.Cut, task 7aeaa377), with a turn the Stop button ended
    // ended (ClaudeChatSource.Stopped, task 1d876eae).
    ChatUpdate Shaped(ChatUpdate update) => ClaudeChatSource.Stopped(ClaudeChatSource.Cut(update, Source.Until), Source.StoppedTurn);

    /// <summary>For the tests: how many readers were made, and how many reads were started.</summary>
    internal int ReadersMade { get; private set; }

    internal int Reads { get; private set; }

    /// <summary>Whether a timer is waiting or a read is running: something of this object is alive.</summary>
    internal bool Alive => waiting is not null || readerBusy;

    /// <summary>
    /// The page of <paramref name="task"/> is drawn. The same task again (the page was rebuilt) changes nothing; another
    /// task ends the first one's follow and starts a new one, with its first read at once.
    /// </summary>
    public void Follow(Guid task)
    {
        if (Task == task) return;
        Stop();
        Task = task;
        paused = false;
        Tick();
    }

    /// <summary>The page is gone: no timer, no read, and the items forgotten.</summary>
    public void Stop()
    {
        waiting?.Dispose();
        waiting = null;
        Task = null;
        Source = ChatSource.Nothing;
        Latest = null;
        lastRead = null;
        // The reader is let go: a read still out on it ends into nothing (its result is dropped, Tick), and the next page
        // gets a reader of its own.
        reader = null;
        readerBusy = false;
        readOnce = false;
        tracedOutcome = null;
    }

    /// <summary>The panel is hidden with its page open: no timer, no new read; the items stay for when it shows again.</summary>
    public void Pause()
    {
        if (Task is null) return;
        waiting?.Dispose();
        waiting = null;
        paused = true;
    }

    /// <summary>The panel is shown again: a read at once.</summary>
    public void Resume()
    {
        if (Task is null || !paused) return;
        paused = false;
        Tick();
    }

    /// <summary>One look: which transcript now, and a read of it unless there is nothing new to read. Public for the tests.</summary>
    public void Tick()
    {
        waiting?.Dispose();
        waiting = null;
        if (Task is not { } task || paused) return;
        var source = sourceOf(task);
        if (source != Source)
        {
            // Another session or file: what was read belongs to the old one. The same session going from running to ended
            // keeps its items (its file is the same), so only the file or the session counts.
            // A session that has just moved to another task (ChatSource.Until) is read again too, so what was read before the
            // move is cut at it (ClaudeChatSource.Cut), since an ended session is otherwise read only once.
            if (source.Path != Source.Path || source.SessionId != Source.SessionId || !source.Until.Equals(Source.Until))
            {
                reader = null;
                Latest = null;
                lastRead = null;
                readOnce = false;
                readerBusy = false;
                // The new file's first read gets its own trace line even when its outcome matches the old file's last.
                tracedOutcome = null;
            }
            Source = source;
            // Same file, same session, a stop recorded since the last read (task 1d876eae): shown at once.
            if (lastRead is not null) Latest = Shaped(lastRead);
            trace?.Invoke($"page transcript of {task}: follows {source.Kind} session {source.SessionId ?? "none"} at {source.Path ?? "no file"}");
            changed();
        }
        if (source.Path is null || source.Kind == ChatSourceKind.None || source.Kind == ChatSourceKind.Expired || readerBusy
            || source is { Kind: ChatSourceKind.Ended } && readOnce)
        {
            Schedule();
            return;
        }
        reader ??= MakeReader();
        var (read, path) = (reader, source.Path);
        readerBusy = true;
        Reads++;
        run(() =>
        {
            try { return read(path); }
            catch (Exception) { return null; }
        }, update =>
        {
            // A read on a reader that was let go (the page left, another session): nothing to do with what is shown now.
            if (!ReferenceEquals(read, reader)) return;
            readerBusy = false;
            // Only a read that got somewhere counts as an ended session's one read (see the header): a throw (null) or an
            // answer still at the file's start is tried again at the next tick.
            readOnce = update is { Position: > 0 };
            TraceRead(task, update);
            if (update is not null)
            {
                var first = Latest is null;
                // Only up to the move for a session that went on to another task (Deskbar task 7aeaa377), and a turn the
                // Stop button ended is over (task 1d876eae).
                lastRead = update;
                Latest = Shaped(update);
                if (update.Changed || first) changed();
            }
            Schedule();
        });
    }

    // One line when a read's outcome differs from the last one traced: the items it holds, or that it got nothing.
    void TraceRead(Guid task, ChatUpdate? update)
    {
        if (trace is null) return;
        var outcome = update is { Position: > 0 } ? update.Items.Count : -1;
        if (outcome == tracedOutcome) return;
        tracedOutcome = outcome;
        trace(outcome < 0
            ? $"page transcript of {task}: a read of {Source.Path} got nothing ({(update is null ? "it failed" : "still at the file's start")}), tried again in {Every.TotalSeconds:0} s"
            : $"page transcript of {task}: read {outcome} items from {Source.Path} ({Source.Kind})");
    }

    Func<string, ChatUpdate> MakeReader()
    {
        ReadersMade++;
        return newReader();
    }

    void Schedule()
    {
        if (Task is null || paused) return;
        // One timer at most: a read that ends after a Resume must not leave the Resume's own timer running beside its.
        waiting?.Dispose();
        waiting = timer(Every, Tick);
    }
}
