using System.Collections.Immutable;
using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE WHOLE PC'S MEMORY, AND WINDOWS' LOW-MEMORY SIGNAL (Deskbar-reports #206). A snapshot for a command Claude Code stopped
// read "73% in use of 127.8 GB" and nothing else, so nobody could tell why the command was stopped.
//
// WHAT CLAUDE CODE GOES BY on Windows is neither that percentage nor the commit charge: it is Windows' own low-memory signal
// (CreateMemoryResourceNotification, which claude.exe imports). On anthropics/claude-code #96246 a listener saw the signal
// 4 ms before a background command was stopped, with 1.7 GB available. The same measurements say that:
//   * the signal follows the FREE PAGE LIST (free and zeroed pages), not available memory. Available memory also counts the
//     file cache Windows can drop, so with a warm cache the signal can come while many gigabytes are available;
//   * it is mostly a pulse of a few milliseconds. A look afterwards finds nothing, and Deskbar's look comes late anyway: a
//     stop is noticed once the session's turn is over (MemoryReap), often minutes later.
// So Deskbar listens for the signal (Deskbar.Windows LowMemoryListener) and keeps what memory was at each one, and the
// snapshot gives the reading at the stop beside the reading now.

/// <summary>The PC's memory at one moment, in bytes. FreeList is the free and zeroed pages, none when Windows did not say.</summary>
public sealed record MemoryReading(long PhysicalTotal, long PhysicalAvailable, long CommitTotal, long CommitLimit, Maybe<long> FreeList)
{
    /// <summary>Physical memory in use, 0..100, as Task Manager and the bar have it.</summary>
    public double PercentInUse => PhysicalTotal <= 0 ? 0 : 100.0 * (PhysicalTotal - PhysicalAvailable) / PhysicalTotal;

    double CommitPercent => CommitLimit <= 0 ? 0 : 100.0 * CommitTotal / CommitLimit;

    /// <summary>"34.5 GB available, free page list 12 MB, commit charge 96.1 GB of 140.0 GB (69%)".</summary>
    public string Text() => string.Create(CultureInfo.InvariantCulture,
        $"{MemorySnapshot.Mb(PhysicalAvailable)} available, free page list {FreeList.Map(MemorySnapshot.Mb).GetValueOrDefault("unknown")}, commit charge {MemorySnapshot.Mb(CommitTotal)} of {MemorySnapshot.Mb(CommitLimit)} ({CommitPercent:0}%)");
}

/// <summary>One low-memory signal of Windows: when, and what memory was right after it (none when it could not be read).</summary>
public sealed record LowMemorySignal(DateTimeOffset At, Maybe<MemoryReading> Reading);

/// <summary>The signals Deskbar heard, oldest first, since it began listening at <paramref name="Since"/>; those older than LowMemorySignals.Kept are gone.</summary>
public sealed record LowMemoryLog(DateTimeOffset Since, IReadOnlyCollection<LowMemorySignal> Signals);

public static class LowMemorySignals
{
    /// <summary>How long a signal is kept: long enough for the turn after a stop to end and the snapshot to be taken.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromHours(1);

    /// <summary>How far before a stop's moment its signal may be. That moment is when the session was TOLD, a little after the command was ended.</summary>
    public static readonly TimeSpan Before = TimeSpan.FromMinutes(1);

    // And after it: the listener's thread may wake a moment later than Claude Code's.
    static readonly TimeSpan After = TimeSpan.FromSeconds(2);

    /// <summary>The signals with one more, those older than Kept dropped.</summary>
    public static ImmutableQueue<LowMemorySignal> With(this ImmutableQueue<LowMemorySignal> signals, LowMemorySignal signal) =>
        ImmutableQueue.CreateRange(signals.Append(signal).Where(s => signal.At - s.At <= Kept));

    /// <summary>
    /// The signal a stop at <paramref name="stoppedAt"/> goes with, if any: the latest one just before it. One just after it
    /// counts only without that, since in a shortage that lasts it was read once the stopped command's memory was free.
    /// </summary>
    public static Maybe<LowMemorySignal> For(IReadOnlyCollection<LowMemorySignal> signals, DateTimeOffset stoppedAt) =>
        LastBefore(signals, stoppedAt).Where(s => s.At >= stoppedAt - Before)
            .Or(() => signals.Where(s => s.At > stoppedAt && s.At <= stoppedAt + After).OrderBy(s => s.At).TryFirst());

    /// <summary>The latest signal at or before <paramref name="moment"/>.</summary>
    public static Maybe<LowMemorySignal> LastBefore(IReadOnlyCollection<LowMemorySignal> signals, DateTimeOffset moment) =>
        signals.Where(s => s.At <= moment).OrderByDescending(s => s.At).TryFirst();
}

/// <summary>
/// What a snapshot is told of the PC's memory: the reading now, the low-memory signals Deskbar heard (none when it is not
/// listening), and for a stopped command the moment of the stop.
/// </summary>
public sealed record MemoryState(Maybe<MemoryReading> Now, Maybe<LowMemoryLog> Heard, DateTimeOffset? StoppedAt = null)
{
    /// <summary>Nothing known.</summary>
    public static MemoryState Unknown { get; } = new(Maybe<MemoryReading>.None, Maybe<LowMemoryLog>.None);

    /// <summary>The snapshot's lines on it: memory now, the signals, and the stop with what memory was then.</summary>
    public IReadOnlyList<string> Lines(DateTimeOffset at, TimeZoneInfo zone) =>
        new[] { Now.Map(now => $"Now: {now.Text()}."), Heard.Map(log => SignalsLine(log, at, zone)), StopLine(at, zone) }
            .Where(line => line.HasValue).Select(line => line.Value).ToArray();

    /// <summary>What memory was when the command was stopped; none when the snapshot is not about a stop.</summary>
    public Maybe<string> StopLine(DateTimeOffset at, TimeZoneInfo zone) =>
        StoppedAt is { } stopped
            ? $"The session was told of the stop at {Clock(stopped, zone)}. "
                + Heard.Map(log => AtTheStop(log, stopped, at, zone)).GetValueOrDefault("Deskbar was not listening for Windows' low-memory signal, so what memory was then is not known.")
            : Maybe<string>.None;

    static string AtTheStop(LowMemoryLog log, DateTimeOffset stopped, DateTimeOffset at, TimeZoneInfo zone) =>
        LowMemorySignals.For(log.Signals, stopped).Match(
            signal => $"Windows gave its low-memory signal at {Clock(signal.At, zone)}; right after it: {Then(signal)}. Claude Code goes by that signal, "
                + "which follows the free page list, not the percentage in use or the commit charge.",
            () => !Covers(log, stopped, at)
                // A restart of Deskbar raises the trip of a session still waiting again, hours after its stop.
                ? "Deskbar has no record of Windows' low-memory signals from then (it had just started, or the stop is over an hour old), so what memory was is not known."
                : "Deskbar heard no low-memory signal from Windows in the minute before that. " + LowMemorySignals.LastBefore(log.Signals, stopped).Match(
                    // The session can be told late, when it was busy as the command was ended.
                    last => $"The last one before it was at {Clock(last.At, zone)}; right after it: {Then(last)}.",
                    () => "What memory was then is not known."));

    // Whether the log reaches back over the whole minute a stop's signal may be in.
    static bool Covers(LowMemoryLog log, DateTimeOffset stopped, DateTimeOffset at) =>
        stopped - LowMemorySignals.Before >= log.Since && stopped - LowMemorySignals.Before >= at - LowMemorySignals.Kept;

    static string SignalsLine(LowMemoryLog log, DateTimeOffset at, TimeZoneInfo zone)
    {
        var heard = log.Signals.Where(s => at - s.At <= LowMemorySignals.Kept).OrderByDescending(s => s.At).ToArray();
        // Listening for less than the hour: the count is of a shorter time, so the time is said.
        var period = log.Since > at - LowMemorySignals.Kept ? $"since Deskbar began listening at {Clock(log.Since, zone)}" : "in the last hour";
        return $"Windows' low-memory signals {period}: " + (heard.Length == 0 ? "none." : $"{heard.Length}, the latest at {Clock(heard[0].At, zone)}; right after it: {Then(heard[0])}.");
    }

    static string Then(LowMemorySignal signal) => signal.Reading.Map(r => r.Text()).GetValueOrDefault("memory not readable");

    static string Clock(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}
