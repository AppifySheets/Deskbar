using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE RESERVE STOP, the App's half (Deskbar task 543e147b; the rules and the reasons are in Core's ReserveStop). Once a
// poll, after the pace has been worked out:
//
//   * The candidates are the latest session of every open Claude task, as the list shows it now: background or not, busy
//     in a turn or not, the task's status line, and when Petre's own action last woke it (the wake ledger). A session
//     inside a keep-warm round is left out: its turn is the round's ping (task c7626c04), and ending the round is the
//     keep-warm code's business.
//   * Stop: the Stop button's road (StopTurn: `claude stop`, then a bare resume that leaves the session idle). On success
//     the task carries ReserveStop.Line with the reset time and its thread says why. On failure the trace says so and the
//     next poll tries again, since the session is still working.
//   * CarryOn: a watch nudge with WakeReason.ReserveResume. It is Deskbar's own delivery, so the pace holds it in
//     CommentWaker until a slot is free (usage pacing step 3). The line becomes ReserveStop.CarryOnLine.
//   * ClearLine: the line is taken back, so the session's own status line shows again.
//
// `stopping` keeps a session out of the plan while its stop is in flight, and `reserveStopped` for StoppedGrace after it;
// `carriedOn` remembers when this run of Deskbar
// handed out each carry-on, so it is neither sent twice nor left waiting once the ledger shows it delivered.
public sealed partial class ClaudeSessions
{
    ImmutableHashSet<string> stopping = ImmutableHashSet<string>.Empty;
    ImmutableDictionary<string, DateTimeOffset> reserveStopped = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>How long a session the reserve stopped is left out of the plan, while the list catches up with the stop.</summary>
    static readonly TimeSpan StoppedGrace = TimeSpan.FromMinutes(2);
    ImmutableDictionary<string, DateTimeOffset> carriedOn = ImmutableDictionary<string, DateTimeOffset>.Empty;

    void ReserveStopTick(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset now)
    {
        var decision = CurrentPace();
        var inReserve = decision.Mode is PaceMode.Reserve or PaceMode.WeekReserve;
        var usage = manager.State.Usage;
        // The current five-hour window began five hours before its reset; past the reset the next window's reset is not
        // known yet, so it began at most five hours ago.
        var windowStart = usage?.FiveHour is { } five && !five.ResetBy(now) ? five.ResetsAt - UsageReckoning.Window : now - UsageReckoning.Window;
        var entries = WakeEntries();
        var candidates = tasks.Board.Tasks
            .Where(task => task.IsClaudes && task.IsOpen)
            .Select(task => (Task: task, Session: LatestSession(task)))
            .Where(pair => pair.Session.HasValue && !InKeepWarm(pair.Session.Value.Id))
            .Select(pair => (pair.Task, Session: pair.Session.Value, Agent: listed.TryFirst(agent => agent.SessionId == pair.Session.Value.Id)))
            .Select(item => new ReserveCandidate(item.Task.Id, item.Session.Id,
                item.Agent.Map(agent => agent.Background).GetValueOrDefault(false),
                item.Agent.Map(agent => agent.HasProcess && !agent.TurnOver).GetValueOrDefault(false),
                item.Task.StatusLine,
                LatestWake(entries, item.Session.Id, entry => ReserveStop.OwnReasons.Contains(entry.Reason)),
                carriedOn.ContainsKey(item.Session.Id),
                carriedOn.TryGetValue(item.Session.Id, out var sentAt)
                    && LatestWake(entries, item.Session.Id, entry => entry.Reason == WakeReason.ReserveResume && entry.At >= sentAt).HasValue))
            .ToList();
        // Only a running session can need a stop and only a marked task needs anything else, so most polls end here.
        reserveStopped = reserveStopped.Where(pair => now - pair.Value < StoppedGrace).ToImmutableDictionary();
        ReserveStop.Plan(inReserve, !decision.Stops, windowStart, candidates, stopping.Union(reserveStopped.Keys))
            .ToList()
            .ForEach(step => TakeReserveStep(step, listed, decision, usage, now));
        // A session whose task no longer carries the carry-on line is forgotten.
        carriedOn = carriedOn
            .Where(pair => tasks.Board.Tasks.Any(task => task.IsOpen && task.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal)
                && LatestSession(task).Map(session => session.Id == pair.Key).GetValueOrDefault(false)))
            .ToImmutableDictionary();
    }

    static Maybe<DateTimeOffset> LatestWake(IReadOnlyList<WakeEntry> entries, string sessionId, Func<WakeEntry, bool> which) =>
        entries.Where(entry => entry.SessionId == sessionId && which(entry))
            .Select(entry => entry.At)
            .OrderByDescending(at => at)
            .TryFirst();

    void TakeReserveStep(ReserveStep step, IReadOnlyCollection<ClaudeAgent> listed, PaceDecision decision, UsageReading? usage,
        DateTimeOffset now)
    {
        switch (step)
        {
            case ReserveStep.Stop stop:
                StopAtReserve(stop, listed, decision, usage);
                break;
            case ReserveStep.CarryOn carryOn:
                carriedOn = carriedOn.SetItem(carryOn.SessionId, now);
                trace?.Invoke($"claude sessions: {carryOn.SessionId} (task {carryOn.TaskId}) was stopped at the usage reserve, which is over; told to carry on (paced)");
                Say(carryOn.TaskId, "The usage reserve is over, so it is told to carry on as soon as the pace has a slot for it.");
                tasks.SetStatusLine(carryOn.TaskId, ReserveStop.CarryOnLine)
                    .TapError(e => trace?.Invoke($"claude sessions: no status line on {carryOn.TaskId}: {e}"));
                tasks.SendWatchNudge(new WatchNudge(carryOn.TaskId, ReserveStop.CarryOnMessage) { Reason = WakeReason.ReserveResume });
                break;
            case ReserveStep.ClearLine clear:
                carriedOn = carriedOn.Remove(clear.SessionId);
                tasks.Board.Tasks.TryFirst(task => task.Id == clear.TaskId)
                    .Where(task => task.StatusLine.StartsWith(ReserveStop.Line, StringComparison.Ordinal)
                        || task.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal))
                    .Execute(task => tasks.SetStatusLine(task.Id, "")
                        .TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {task.Id}: {e}")));
                break;
        }
    }

    // The Stop button's road, then the line and the note. The reset named is the window the reserve is in: the week's for
    // the weekly reserve, else the five-hour one's.
    void StopAtReserve(ReserveStep.Stop stop, IReadOnlyCollection<ClaudeAgent> listed, PaceDecision decision, UsageReading? usage)
    {
        var agent = listed.TryFirst(a => a.SessionId == stop.SessionId);
        var session = tasks.Board.Tasks.TryFirst(task => task.Id == stop.TaskId).Bind(task => task.Sessions.TryFirst(s => s.Id == stop.SessionId));
        if (agent.Bind(a => a.ShortId).HasNoValue || session.HasNoValue)
        {
            Hold($"reserve:{stop.SessionId}", $"claude sessions: {stop.SessionId} works inside the usage reserve but has no short id to stop it by");
            return;
        }
        var week = decision.Mode == PaceMode.WeekReserve;
        var resetsAt = week ? usage?.SevenDay?.ResetsAt : usage?.FiveHour?.ResetsAt;
        var when = resetsAt is { } at ? Clock(at) : "the reset";
        var line = 100 - (week ? manager.State.PaceSettings.WeekReserve : manager.State.PaceSettings.Reserve);
        stopping = stopping.Add(stop.SessionId);
        trace?.Invoke($"claude sessions: {stop.SessionId} (task {stop.TaskId}) works inside the usage reserve ({decision.Why}), stopping its turn");
        _ = StopAndMark(stop, session.Value, agent.Value.ShortId.Value, ReserveStop.StoppedNote(line, week, when), ReserveStop.Line + when);
    }

    // StopTurn's task completes on the UI thread (its contract), so the line and the note are written there too. The
    // session stays out of the plan for StoppedGrace after the stop, so a list read before the stop landed cannot stop it
    // a second time.
    async Task StopAndMark(ReserveStep.Stop stop, TaskSession session, string shortId, string note, string line)
    {
        var result = await StopTurn(stop.TaskId, session, shortId);
        stopping = stopping.Remove(stop.SessionId);
        if (result.IsFailure)
        {
            trace?.Invoke($"claude sessions: the reserve stop of {stop.SessionId} failed, tried again next poll: {result.Error}");
            return;
        }
        reserveStopped = reserveStopped.SetItem(stop.SessionId, scheduler.Now);
        tasks.SetStatusLine(stop.TaskId, line)
            .TapError(e => trace?.Invoke($"claude sessions: no status line on {stop.TaskId}: {e}"));
        Say(stop.TaskId, note);
    }
}
