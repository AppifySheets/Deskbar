using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// DEAD RECKONING BETWEEN READINGS (step 2 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md; the arithmetic and
// the measurement behind its unit are in UsageReckoning's header). This half does the reading:
//
//   * Every ReckonEvery while a Claude session runs (the manager and Petre's own included, the usage probe left out), and
//     once right after Deskbar starts, every transcript in Claude Code's project folders written since the look-back
//     (UsageReckoning.LookBack: the five-hour window's start, or an hour back for the burn) is read incrementally by a
//     UsageReader of its own, off the UI thread. Its own reader, not the cost scan's: that one lets go of every file no
//     due task needs, and the reckoning needs the manager's and untasked sessions' files too. Calls older than the
//     look-back are dropped after each sum, so a long transcript's history is not held. Nothing is saved: no
//     tasks.json write, no redraw. The 5-minute task cost scan is unchanged.
//   * A session's subagents' calls count toward the sum (CallsOf) but not toward its last call (OwnCallsOf): a resume
//     reloads the session's own context.
//   * Each poll takes one busy sample (ClaudeRunning.Count over the list, the manager included), kept for an hour, for
//     the burn and perBusy.
//   * Each five-hour reading the meter takes (NoteUsage) joins the window's readings; a reading of a new window (another
//     reset moment) starts the list again, and the rate the old one taught is kept as "the window before". The reading
//     is also queued for its trace line, which is written once the next sum has read the transcripts past it, so the
//     line's "reckoned" figure (what the reckoning said just before the reading) counts every call made before it.
//
// The readings and rates are kept in state.json (RestoreReckoning), and each account's last rate over a switch
// (AppState.UsageAccountRates); the sums are in memory only. A subagent's file
// counts only while its parent transcript was written within the look-back, which a session running a subagent is.
public sealed partial class ClaudeSessions
{
    /// <summary>How often the transcripts are summed while sessions run (the design's 30 seconds).</summary>
    public static readonly TimeSpan ReckonEvery = TimeSpan.FromSeconds(30);

    readonly UsageReader reckoner = new();
    bool reckoning;
    Maybe<DateTimeOffset> lastReckoned = Maybe<DateTimeOffset>.None;

    // The five-hour readings of the latest reading's window, oldest first; the rate the window before taught; the
    // readings not traced yet; and an hour of busy samples.
    ImmutableList<UsageWindow> windowReadings = ImmutableList<UsageWindow>.Empty;
    Maybe<ReckoningRate> rateBefore = Maybe<ReckoningRate>.None;
    // The rate this window has taught so far, learned on each sum while the window has not reset, so while the sum's
    // ledger still covers the whole window (UsageReckoning.LookBack). After the reset the ledger lets the window's early
    // calls go, and a rate learned then would count the points of the whole window against an hour's dollars.
    Maybe<ReckoningRate> rateOfWindow = Maybe<ReckoningRate>.None;
    // The window before's readings, kept until a later window change, so a reading of it still waiting for its trace line
    // finds the readings before it.
    ImmutableList<UsageWindow> previousReadings = ImmutableList<UsageWindow>.Empty;
    ImmutableList<UsageWindow> untraced = ImmutableList<UsageWindow>.Empty;
    ImmutableList<BusySample> busySamples = ImmutableList<BusySample>.Empty;

    /// <summary>
    /// The latest dead reckoning (UsageEstimate): the five-hour window's estimated share now, the rate, the burn, perBusy
    /// and each session's last call. Null until the first sum after Deskbar started. Read on the UI thread.
    /// </summary>
    public UsageEstimate? Estimate { get; private set; }

    // A fresh five-hour reading from the meter (NoteUsage), the reading's own window, not the merged one.
    void NoteReckoningReading(UsageWindow? fiveHour)
    {
        if (fiveHour is null) return;
        if (windowReadings.LastOrDefault() is { } last && !UsageReckoning.SameWindowAs(last, fiveHour))
        {
            // A new window: what the old one taught carries over, and its readings step back a place.
            rateBefore = rateOfWindow.Or(rateBefore);
            rateOfWindow = Maybe<ReckoningRate>.None;
            previousReadings = windowReadings;
            windowReadings = ImmutableList<UsageWindow>.Empty;
        }
        windowReadings = windowReadings.Add(fiveHour);
        untraced = untraced.Add(fiveHour);
    }

    // At start: the readings of the window still running and the rate of the window before, as the last run left them
    // (AppState.ReckoningMemory, UsageReckoning.Restore). The first sum then learns the window's rate from them, since its
    // ledger reaches back to the window's start. Without this a restart priced points at the default rate until the window
    // had 30 minutes and 5 points of new readings, and fast burn tripped on it twice on 2026-12-12 (Deskbar task 4ac85cbd).
    void RestoreReckoning()
    {
        var (readings, before) = UsageReckoning.Restore(manager.State.ReckoningMemory, scheduler.Now);
        windowReadings = readings.ToImmutableList();
        rateBefore = before;
    }

    // What to keep of the reckoning in state.json with each reading (UsageReckoning.Remember).
    ReckoningMemory ReckoningMemory() => UsageReckoning.Remember(windowReadings, rateOfWindow, rateBefore);

    // One busy sample a poll, an hour of them kept.
    void SampleBusy(DateTimeOffset now, int busy) =>
        busySamples = UsageReckoning.Recent(busySamples.Add(new BusySample(now, busy)), now).ToImmutableList();

    // Sums the transcripts when due (see the header): the first time after a start, then every ReckonEvery while a
    // session runs, and sooner when a reading waits for its trace line and the last sum is older than it.
    void ReckonIfDue(DateTimeOffset now, bool runs)
    {
        if (reckoning) return;
        var due = lastReckoned.Match(
            at => (runs && now - at >= ReckonEvery) || untraced.Any(reading => reading.ReadAt >= at),
            () => true);
        if (!due) return;
        reckoning = true;
        lastReckoned = now;
        var fiveHour = manager.State.Usage?.FiveHour;
        var lookBack = UsageReckoning.LookBack(fiveHour, now);
        OffThread(() => Task.FromResult(SumTranscripts(lookBack)))
            .Subscribe(
                summed =>
                {
                    reckoning = false;
                    // Kept for `task costs --window` and `--since` (SpentSince): every session's calls since the look-back,
                    // read through the moment this sum began.
                    held = (lookBack, now, summed.Held);
                    Reckoned(summed.Ledger, summed.Sessions, summed.Turns);
                },
                error =>
                {
                    reckoning = false;
                    trace?.Invoke($"claude sessions: usage reckoning not summed: {error.Message}");
                });
    }

    // Back on the UI thread with a fresh sum: the estimate, then the trace line of every reading the sum has read past, then
    // the usage alarm (ClaudeSessions.Alarm.cs) at the rate the estimate used.
    void Reckoned(UsageLedger ledger, IReadOnlyDictionary<string, IReadOnlyList<UsageCall>> sessions,
        IReadOnlyDictionary<string, SessionTurns> turns)
    {
        var now = scheduler.Now;
        if (windowReadings.LastOrDefault() is { } latest && !latest.ResetBy(now))
            rateOfWindow = UsageReckoning.Learn(windowReadings, ledger).Or(rateOfWindow);
        // Past the reset and before the new window's first reading, rateOfWindow is still the old window's: the same rate, but
        // named as the window before's, so the alarm and the digest do not call it this window's (report #188).
        var ended = windowReadings.LastOrDefault() is { } final && final.ResetBy(now);
        var estimate = UsageReckoning.Reckon(now, manager.State.Usage?.FiveHour,
            ended ? UsageReckoning.RateFor(Maybe<ReckoningRate>.None, rateOfWindow.Or(rateBefore)) : UsageReckoning.RateFor(rateOfWindow, rateBefore), ledger, busySamples, sessions);
        Estimate = estimate;
        // A reading taken while this sum ran waits for the next one, whose files are read after it.
        var ready = untraced.Where(reading => reading.ReadAt <= lastReckoned.GetValueOrDefault(now)).ToArray();
        ready.ToList().ForEach(reading => trace?.Invoke(UsageReckoning.TraceLine(reading,
            previousReadings.Concat(windowReadings)
                .Where(earlier => earlier.ReadAt < reading.ReadAt && UsageReckoning.SameWindowAs(earlier, reading)).ToArray(),
            rateBefore, ledger, estimate, TimeZoneInfo.Local)));
        untraced = untraced.RemoveRange(ready);
        CheckAlarm(now, ledger, turns, estimate.Rate);
    }

    // Off the UI thread: every call in the transcripts written since the look-back, each session's own calls, for the
    // alarm each session's calls (its subagents' included) with its turn starts and expected rewrites, and for `task costs --window` the same
    // calls with the project folder each session's transcript is in.
    (UsageLedger Ledger, IReadOnlyDictionary<string, IReadOnlyList<UsageCall>> Sessions, IReadOnlyDictionary<string, SessionTurns> Turns,
        IReadOnlyDictionary<string, SessionCalls> Held)
        SumTranscripts(DateTimeOffset lookBack)
    {
        var after = lookBack.UtcDateTime - TimeSpan.FromMinutes(1);
        var transcripts = ProjectFolders()
            .SelectMany(folder =>
            {
                try
                {
                    // A session that only waits on its helpers counts too: its own file may be older than the window
                    // while its agents spend from it (SubagentFiles.WrittenSince).
                    return new DirectoryInfo(folder).EnumerateFiles("*.jsonl")
                        .Where(file => SubagentFiles.WrittenSince(file, after)).Select(file => file.FullName).ToList();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return [];
                }
            })
            .ToArray();
        // Each transcript's calls, its subagents' included, read once; the ledger is all of them.
        var perTranscript = transcripts
            .Select(path => (Path: path, Calls: reckoner.CallsOf(path).Where(call => call.At >= lookBack).ToArray()))
            .ToArray();
        var calls = perTranscript.SelectMany(transcript => transcript.Calls).ToArray();
        // The alarm's view: each session's calls and when its turns began. Two files of one id (the same session in two
        // project folders) merge, as the sessions below do.
        var turns = perTranscript
            .Where(transcript => transcript.Calls.Length > 0)
            .GroupBy(transcript => Path.GetFileNameWithoutExtension(transcript.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key,
                group => new SessionTurns(
                    group.SelectMany(transcript => transcript.Calls).OrderBy(call => call.At).ToArray(),
                    group.SelectMany(transcript => reckoner.PromptsOf(transcript.Path)).ToArray(),
                    group.SelectMany(transcript => reckoner.RewritesOf(transcript.Path)).ToHashSet(StringComparer.Ordinal),
                    // Which turns started the session's helpers, whose calls are charged to those turns' wakes (report #213).
                    group.SelectMany(transcript => reckoner.LaunchesOf(transcript.Path)).ToArray(),
                    group.Select(transcript => CreatedAt(transcript.Path)).Min()),
                StringComparer.OrdinalIgnoreCase);
        var sessions = transcripts
            .Select(path => (Id: Path.GetFileNameWithoutExtension(path), Calls: reckoner.OwnCallsOf(path)))
            .Where(session => session.Calls.Count > 0)
            .GroupBy(session => session.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<UsageCall>)group.SelectMany(session => session.Calls).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        // Only what the next sum needs stays in memory: the files still written within the look-back, and their calls
        // since it.
        // What `task costs --window` reads: the alarm's grouping again, each call once (the session in two project folders
        // lists a call in both), with the folder of the session's first transcript to say where it ran, and when its
        // oldest transcript was made, which tells a fork's copied calls from its parent's (SpentSinceCosts.Parts).
        var held = perTranscript
            .Where(transcript => transcript.Calls.Length > 0)
            .GroupBy(transcript => Path.GetFileNameWithoutExtension(transcript.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key,
                group => new SessionCalls(Path.GetFileName(Path.GetDirectoryName(group.First().Path)) ?? "",
                    group.Select(transcript => CreatedAt(transcript.Path)).Min(),
                    group.SelectMany(transcript => transcript.Calls).DistinctBy(call => call.Key).ToArray()),
                StringComparer.OrdinalIgnoreCase);
        reckoner.Retain(transcripts.ToHashSet(StringComparer.OrdinalIgnoreCase));
        reckoner.ForgetBefore(lookBack);
        return (new UsageLedger(calls), sessions, turns, held);
    }

    // When the file was made. File.GetCreationTimeUtc does not throw for a file deleted since it was listed (it answers
    // 1601), which only sorts that session first among copies; a refused read is the same.
    static DateTimeOffset CreatedAt(string path)
    {
        try
        {
            return new DateTimeOffset(File.GetCreationTimeUtc(path), TimeSpan.Zero);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    // The latest sum's calls per session, the look-back they start at and when the sum began (ReckonIfDue), for
    // SpentSince below. None until the first sum after a start.
    Maybe<(DateTimeOffset Since, DateTimeOffset Through, IReadOnlyDictionary<string, SessionCalls> Sessions)> held =
        Maybe<(DateTimeOffset, DateTimeOffset, IReadOnlyDictionary<string, SessionCalls>)>.None;

    /// <summary>
    /// `task costs --window` and `task costs --since &lt;time&gt;` (task 57d6d241, SpentSinceCosts): what each session spent
    /// since the moment given, or since the current five-hour window began, split by task. Answered from the latest sum's
    /// calls, so no transcript is read on the UI thread the pipe answers on; they are at most ReckonEvery old while a
    /// session runs. Read on the UI thread.
    /// </summary>
    public Result<SpentSince> SpentSince(Maybe<DateTimeOffset> since) =>
        held.ToResult("Deskbar has not read the transcripts since it started yet: ask again in half a minute")
            .Bind(h => SpentSinceCosts.Of(tasks.Board.Tasks, h.Sessions, h.Since, h.Through, manager.State.Usage?.FiveHour,
                scheduler.Now, since));
}
