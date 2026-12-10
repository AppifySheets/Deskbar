using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// WHAT A WAKE COSTS, AND WHO GOES FIRST (step 4 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md, section 6;
// the estimate, the spread and the count against the pace are in Core's ReloadSpread). This half keeps the admitted reloads
// and hands the estimate to the keeper's resume queue:
//
//   * THE ORDER. Every poll the queue is sorted by SessionKeeper.QueueOrder with each resume's ReloadOf, so within a
//     status and importance a warm session goes before a cold one and a small conversation before a big one.
//   * THE SPREAD. Issue asks NextAdmitted for the next resume: a cold one goes only while the cold reloads admitted in the
//     last ReloadSpread.Span leave room for it in ReloadSpread.Share. One that does not fit stays at the head of the queue
//     and the next poll's Drain asks again; a WARM resume behind it may pass it, since it reloads nothing and would only
//     go cold waiting. A cold one behind it is not taken out of turn here, though the next poll's sort can put a SMALLER
//     cold one of the same status and importance ahead of it, and that one may fit: small before big is the order's
//     rule. A big one can so wait behind a run of small ones, never for long, since the keeper queues each session
//     once and the queue drains.
//     The cold tasks' "Waits to resume: " lines say why (NoteQueuedResumes, SpreadReason), and the trace says so once per
//     held session (Hold).
//   * THE COUNT. Wake admits the resume it issues (Admit): its estimated points count in the spread for Span, and come off
//     the pace's even sum (PaceInputNow, ReloadsUnread) until the reckoning has seen a call of that task's sessions after it
//     (a copy the resume started included, ReloadSpread's header). A wake that turns out not to reload after all (its last
//     turn had finished, or its restart's stop failed) is taken back (Unadmit). One whose resume threw keeps counting
//     until Span has passed, as one that failed without calling does.
//
// WHAT THE ESTIMATE READS (KnownCalls): each session's last call from the dead reckoning (Estimate, UsageEstimate.Sessions),
// kept here across reckonings for KnownFor. The reckoning itself looks back only to the window's start, or an hour once
// a new window has begun (UsageReckoning.LookBack), so right after a reset, the very moment a burst of limit resumes
// goes, it no longer lists the sessions that stopped on the limit hours before; this run of Deskbar remembers them. No
// transcript is read for it, so sorting a long queue every poll costs nothing. A session never seen by this run is
// priced as unknown (ReloadSpread.Of).
//
// Left out on purpose: CommentWaker's deliveries and `task go` through the pipe. They wake sessions too, but the cap and
// the pace already hold them, a message from Petre must not wait a quarter hour behind the spread, and the burst this
// guards against (21 limit resumes within six minutes of a reset, 2026-11-29) was the keeper's.
public sealed partial class ClaudeSessions
{
    // The cold reloads Deskbar let go, pruned to ReloadSpread.Span whenever one is added. In memory only: after a restart
    // the meter's next reading covers what was spent before it.
    ImmutableList<AdmittedReload> reloads = ImmutableList<AdmittedReload>.Empty;

    // How long a session's last call is remembered after the reckoning stops listing it (see the header): longer than a
    // weekly limit's usual wait is not needed, a five-hour one's is.
    static readonly TimeSpan KnownFor = TimeSpan.FromDays(2);

    // Every session's last call this run has seen, and the estimate it was last merged from.
    ImmutableDictionary<string, SessionLastCall> knownCalls = ImmutableDictionary<string, SessionLastCall>.Empty;
    UsageEstimate? knownFrom;

    // The latest reckoning's last calls over the ones remembered (see the header), merged once per new estimate.
    IReadOnlyDictionary<string, SessionLastCall> KnownCalls()
    {
        if (Estimate is not { } estimate || ReferenceEquals(estimate, knownFrom)) return knownCalls;
        knownFrom = estimate;
        knownCalls = knownCalls.SetItems(estimate.Sessions)
            .Where(pair => estimate.At - pair.Value.At < KnownFor)
            .ToImmutableDictionary();
        return knownCalls;
    }

    // What waking the session would cost now, from its last call as the reckonings saw it (ReloadSpread.Of).
    ReloadCost ReloadOf(string sessionId) =>
        ReloadSpread.Of(
            KnownCalls().TryGetValue(sessionId, out var last) ? Maybe.From(last) : Maybe<SessionLastCall>.None,
            scheduler.Now,
            Estimate?.Rate ?? UsageReckoning.Default);

    // Points of the admitted reloads the reckoning has not seen yet: they come out of the pace's even sum (PaceInputNow). Seen
    // means a call from any of the task's sessions after the admission, the copy a resume may start included.
    double ReloadsUnread() =>
        ReloadSpread.Unread(reloads, KnownCalls(),
            taskId => Current(taskId).Map(task => task.Sessions.Select(session => session.Id)).GetValueOrDefault([]),
            scheduler.Now);

    // WHEN THE SPREAD APPLIES: while pacing is on and a usage reading is in, the pace's own rule (UsagePace: "pacing is
    // off, so the cap is the setting", "no usage reading has arrived yet, so the cap is the setting"). The spread is part
    // of usage pacing, so turning pacing off turns it off too, and without a reading Deskbar does not throttle beyond the
    // setting at all. Admissions are still recorded meanwhile, so the count is right once a reading arrives.
    bool SpreadsReloads() => manager.State.PaceSettings.On && manager.State.Usage?.FiveHour is not null;

    // When the resume may go, none when it may go now (ReloadSpread.WaitsUntil), or always none while the spread does not
    // apply (SpreadsReloads).
    Maybe<DateTimeOffset> SpreadHolds(KeeperStep.Resume resume) =>
        SpreadsReloads()
            ? ReloadSpread.WaitsUntil(reloads, ReloadOf(resume.Session.Id), scheduler.Now)
            : Maybe<DateTimeOffset>.None;

    // The words after "Waits to resume: " while the spread holds the head of the queue, and the tasks they belong on: the
    // queued cold ones, which wait for the spread; a warm one is never held by it. None while it does not hold.
    Maybe<(string Reason, IReadOnlySet<Guid> Tasks)> SpreadReason() =>
        queue.IsEmpty
            ? Maybe<(string, IReadOnlySet<Guid>)>.None
            : SpreadHolds(queue.Peek()).Map(until => (
                ReloadSpread.Reason(reloads, until, scheduler.Now, TimeZoneInfo.Local),
                (IReadOnlySet<Guid>)queue.Where(resume => ReloadOf(resume.Session.Id).Cold).Select(resume => resume.TaskId).ToHashSet()));

    // The next resume that is still wanted and that the spread lets go (see the header); none when the queue is empty or
    // its head waits for the spread and no warm resume behind it can pass. A held head goes back to the front.
    Maybe<KeeperStep.Resume> NextAdmitted()
    {
        var next = NextWanted();
        if (next.HasNoValue) return next;
        // A priority task's resume (Deskbar task 861bbb5a) is not held by the spread either: the spread paces usage, and the
        // mark says its session does not wait for usage short of the last 5% (PriorityRuns).
        var held = PriorityRuns(next.Value.TaskId) ? Maybe<DateTimeOffset>.None : SpreadHolds(next.Value);
        if (held.HasNoValue) return next;

        var behind = queue.ToList();
        // Not one in a keep-warm round (task c7626c04), for the reason Issue gives for the head: those are the warm ones.
        var warm = behind.FindIndex(resume => !ReloadOf(resume.Session.Id).Cold && !InKeepWarm(resume.Session.Id) && StillWanted(resume));
        queue = ImmutableQueue.CreateRange(behind.Where((_, at) => at != warm).Prepend(next.Value));
        Hold($"reload:spread:{next.Value.Session.Id}", $"claude sessions: the queued resume of {next.Value.Session.Id} ({ReloadOf(next.Value.Session.Id).Words}) waits, "
            + ReloadSpread.Reason(reloads, held.Value, scheduler.Now, TimeZoneInfo.Local)
            + (warm >= 0 ? "; a warm one behind it goes meanwhile" : ""));
        return warm >= 0 ? Maybe.From(behind[warm]) : Maybe<KeeperStep.Resume>.None;
    }

    // Wake has issued the resume: a cold one counts in the spread and against the pace from now (see the header).
    void Admit(string sessionId, Guid taskId, DateTimeOffset at)
    {
        var cost = ReloadOf(sessionId);
        if (!cost.Cold) return;
        reloads = ReloadSpread.Recent(reloads, at).Add(new AdmittedReload(sessionId, taskId, at, cost.Points));
        trace?.Invoke($"claude sessions: resume of {sessionId} admitted as a cold reload ({cost.Words}), "
            + $"{ReloadSpread.InSpan(reloads, at):0.#}% of the window in the last {ReloadSpread.Span.TotalMinutes:0} minutes");
    }

    // A wake that did not reload after all is taken back out of the spread and the count.
    void Unadmit(string sessionId, DateTimeOffset at) =>
        reloads = reloads.RemoveAll(reload => reload.SessionId == sessionId && reload.At == at);
}
