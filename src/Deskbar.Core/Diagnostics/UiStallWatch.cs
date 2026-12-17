namespace Deskbar.Core.Diagnostics;

// HOW LONG THE UI THREAD WENT WITHOUT ANSWERING, AND WHO HELD IT (Deskbar task e40b0f5f, "is there room in deskbar to make
// things more asynchronous?").
//
// Why it exists. Every speed-up in this app started from a measurement (FloatingBar.RebuildPhases, DeferredWrites,
// PlacementCache), but each of those measures ONE path someone already suspected. A code survey for the task above found
// a dozen more candidates (transcript tails on the 15 s Claude tick, pin icons retried every 3 s, PATH walks, ...), all
// estimates. And the worst stall on record, a paired server's UI thread gone for minutes after a hosted start
// (Deskbar-reports #110), never got a cause: the pipe was made to stop waiting for it (PipeHold), but nothing said what the
// thread was doing. This is the measurement for all of them at once.
//
// How. A watcher thread (App's UiStallMeter) posts a probe to the dispatcher at Send priority, the highest, so the probe
// runs the moment the current operation returns (or the moment a nested frame pumps). The time from post to run is then
// how long the thread was held by whatever was running. This class is the bookkeeping, free of WPF so it can be tested
// with a made-up clock:
//
//   - Tick (watcher thread, every ~50 ms): says whether to post a new probe. Once the probe is late by Threshold, it asks
//     `running` WHO holds the thread and keeps that name, because by the time the probe runs the culprit has returned and
//     is gone. A stall that keeps going is written while it lasts, at 1 s, 5 s, 30 s and then every minute, so a thread
//     that never comes back (the #110 shape) still leaves its name in the log.
//   - Answered (UI thread, inside the probe): a probe that waited Threshold or more writes one line with the wait and the
//     name taken at the threshold. Abandon drops a probe the dispatcher will never run (shut down); a long gap between
//     ticks (the machine slept) starts the watch over instead of blaming the sleep on the UI thread.
//
// Cost when tracing is off: none, App does not start the meter. When on: one Send-priority no-op every ~50 ms and a lock.
public sealed class UiStallWatch
{
    /// <summary>A probe this late is a stall worth a line; below it the thread was merely busy.</summary>
    public static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(100);

    // While a stall lasts, a line at each of these, then one a minute: enough to see a long hang grow without filling the
    // log with one line per tick.
    static readonly TimeSpan[] StillMarks = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];
    static readonly TimeSpan StillEvery = TimeSpan.FromMinutes(1);

    // A gap this long between two of the watcher's ticks (it ticks every ~50 ms) means the WATCHER was not running: the
    // machine slept or hibernated with a probe out. The probe's age then measures the sleep, not the UI thread, so the
    // watch starts over instead of blaming whatever happens to be running.
    static readonly TimeSpan SuspendedGap = TimeSpan.FromSeconds(2);

    readonly Func<string> running;
    readonly Action<string> write;
    // Tick runs on the watcher thread, Answered on the UI thread; every field below is read and written under this.
    // `running` is never called under it: naming walks objects by reflection, and Answered (the UI thread) must not wait
    // for that walk, or the meter would lengthen the very stall it measures.
    readonly Lock gate = new();
    DateTime? postedAt;
    DateTime? lastTick;
    string? blamed;
    int marksWritten;

    /// <param name="running">Names what the UI thread is running right now. Called on the watcher thread, only once a probe
    /// is late, so it may be slow-ish (reflection) but must not touch the UI thread.</param>
    /// <param name="write">Where a line goes (the trace).</param>
    public UiStallWatch(Func<string> running, Action<string> write)
    {
        this.running = running;
        this.write = write;
    }

    /// <summary>
    /// The watcher's step. True means "post a probe now" (none is out): the caller posts it and the next Tick counts from
    /// `now`. False means one is out; a late one gets its culprit named, and a long one its progress written.
    /// `now` must come from a clock that does not jump (the meter uses a Stopwatch), or a clock change reads as a stall.
    /// </summary>
    public bool Tick(DateTime now)
    {
        DateTime posted;
        bool name, mark;
        lock (gate)
        {
            var suspended = lastTick is { } last && now - last >= SuspendedGap;
            lastTick = now;
            if (suspended) Reset();
            if (postedAt is null)
            {
                postedAt = now;
                return true;
            }
            posted = postedAt.Value;
            var waited = now - posted;
            name = waited >= Threshold && blamed is null;
            mark = waited >= NextMark(marksWritten);
        }
        if (!name && !mark) return false;
        // Outside the lock, see `gate`. Taken again at each mark of a long stall, because the thread may have moved on
        // to something else that is just as stuck; the first name stays the one an answer is written with.
        var runningNow = running();
        string? line = null;
        lock (gate)
        {
            // The probe may have been answered (or abandoned) while we were naming: then this name belongs to nothing.
            if (postedAt != posted) return false;
            blamed ??= runningNow;
            if (mark)
            {
                marksWritten++;
                line = $"ui stall: no answer for {Ms(now - posted)} ms so far, running {runningNow}" +
                       (runningNow == blamed ? "" : $" (at {Ms(Threshold)} ms: {blamed})");
            }
        }
        // Written outside the lock too: the trace takes its own lock and a file append.
        if (line is not null) write(line);
        return false;
    }

    /// <summary>The probe ran. A late one writes how long the thread was held, and by what.</summary>
    public void Answered(DateTime now)
    {
        string? line = null;
        lock (gate)
        {
            if (postedAt is { } posted && now - posted >= Threshold)
                // No name when the culprit returned between the threshold and the watcher's next look (a tick is ~50 ms):
                // asking `running` now, on the UI thread, would only name this probe.
                line = $"ui stall: held {Ms(now - posted)} ms by {blamed ?? "something that returned before it was named"}";
            Reset();
        }
        if (line is not null) write(line);
    }

    /// <summary>
    /// The probe will never run: the dispatcher refused it or dropped it (shut down). Without this the watch would wait
    /// for it forever and write "no answer" lines with a stale name until the process ends.
    /// </summary>
    public void Abandon()
    {
        lock (gate) Reset();
    }

    void Reset()
    {
        postedAt = null;
        blamed = null;
        marksWritten = 0;
    }

    static TimeSpan NextMark(int written) =>
        written < StillMarks.Length ? StillMarks[written] : StillMarks[^1] + StillEvery * (written - StillMarks.Length + 1);

    static long Ms(TimeSpan span) => (long)span.TotalMilliseconds;
}
