using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// WHAT A WAKE COSTS, AND WHO GOES FIRST (step 4 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md, section 6;
// the estimate, the spread and the count against `left` are in Core's ReloadSpread). This half keeps the admitted reloads
// and hands the estimate to the keeper's resume queue:
//
//   * THE ORDER. Every poll the queue is sorted by SessionKeeper.QueueOrder with each resume's ReloadOf, so within a
//     status and importance a warm session goes before a cold one and a small conversation before a big one.
//   * THE SPREAD. Issue asks NextAdmitted for the next resume: a cold one goes only while the cold reloads admitted in the
//     last ReloadSpread.Span leave room for it in ReloadSpread.Share. One that does not fit stays at the head of the queue
//     and the next poll's Drain asks again; a WARM resume behind it may pass it, since it reloads nothing and would only
//     go cold waiting. A cold one behind it may not, or a big session at the head could wait forever behind small ones.
//     The task's "Waits to resume: " line says why (NoteQueuedResumes), and the trace says so once per change (Hold).
//   * THE COUNT. Wake admits the resume it issues (Admit): its estimated points count in the spread for Span, and come off
//     the pace's `left` (PaceInputNow, ReloadsUnread) until the reckoning has seen a call of that session after it. A wake
//     that turns out not to reload after all (its last turn had finished, or its restart's stop failed) is taken back
//     (Unadmit).
//
// The estimate reads only the latest dead reckoning (Estimate, UsageEstimate.Sessions), which the poll keeps current every
// ReckonEvery while a session runs: no transcript is read for it, so sorting a long queue every poll costs nothing.
//
// Left out on purpose: CommentWaker's deliveries and `task go` through the pipe. They wake sessions too, but the cap and
// the pace already hold them, a message from Petre must not wait a quarter hour behind the spread, and the burst this
// guards against (21 limit resumes within six minutes of a reset, 2026-11-29) was the keeper's.
public sealed partial class ClaudeSessions
{
    // The cold reloads Deskbar let go, pruned to ReloadSpread.Span whenever one is added. In memory only: after a restart
    // the meter's next reading covers what was spent before it.
    ImmutableList<AdmittedReload> reloads = ImmutableList<AdmittedReload>.Empty;

    static readonly IReadOnlyDictionary<string, SessionLastCall> NoCalls = ImmutableDictionary<string, SessionLastCall>.Empty;

    // What waking the session would cost now, from its last call as the latest reckoning saw it (ReloadSpread.Of).
    ReloadCost ReloadOf(string sessionId) =>
        ReloadSpread.Of(
            Estimate is { } estimate && estimate.Sessions.TryGetValue(sessionId, out var last) ? Maybe.From(last) : Maybe<SessionLastCall>.None,
            scheduler.Now,
            Estimate?.Rate ?? UsageReckoning.Default);

    // Points of the admitted reloads the reckoning has not seen yet: they come off the pace's `left` (PaceInputNow).
    double ReloadsUnread() => ReloadSpread.Unread(reloads, Estimate?.Sessions ?? NoCalls, scheduler.Now);

    // When the resume may go, none when it may go now (ReloadSpread.WaitsUntil).
    Maybe<DateTimeOffset> SpreadHolds(KeeperStep.Resume resume) =>
        ReloadSpread.WaitsUntil(reloads, ReloadOf(resume.Session.Id), scheduler.Now);

    // The words after "Waits to resume: " while the spread holds the head of the queue; none while it does not.
    Maybe<string> SpreadReason() =>
        queue.IsEmpty
            ? Maybe<string>.None
            : SpreadHolds(queue.Peek()).Map(until => ReloadSpread.Reason(reloads, until, scheduler.Now, TimeZoneInfo.Local));

    // The next resume that is still wanted and that the spread lets go (see the header); none when the queue is empty or
    // its head waits for the spread and no warm resume behind it can pass. A held head goes back to the front.
    Maybe<KeeperStep.Resume> NextAdmitted()
    {
        var next = NextWanted();
        if (next.HasNoValue) return next;
        var held = SpreadHolds(next.Value);
        if (held.HasNoValue) return next;

        var behind = queue.ToList();
        // Not one in a keep-warm round (task c7626c04), for the reason Issue gives for the head: those are the warm ones.
        var warm = behind.FindIndex(resume => !ReloadOf(resume.Session.Id).Cold && !InKeepWarm(resume.Session.Id) && StillWanted(resume));
        queue = ImmutableQueue.CreateRange(behind.Where((_, at) => at != warm).Prepend(next.Value));
        Hold("reload:spread", $"claude sessions: the queued resume of {next.Value.Session.Id} ({ReloadOf(next.Value.Session.Id).Words}) waits, "
            + ReloadSpread.Reason(reloads, held.Value, scheduler.Now, TimeZoneInfo.Local)
            + (warm >= 0 ? "; a warm one behind it goes meanwhile" : ""));
        return warm >= 0 ? Maybe.From(behind[warm]) : Maybe<KeeperStep.Resume>.None;
    }

    // Wake has issued the resume: a cold one counts in the spread and against `left` from now (see the header).
    void Admit(string sessionId, DateTimeOffset at)
    {
        var cost = ReloadOf(sessionId);
        if (!cost.Cold) return;
        reloads = ReloadSpread.Recent(reloads, at).Add(new AdmittedReload(sessionId, at, cost.Points));
        trace?.Invoke($"claude sessions: resume of {sessionId} admitted as a cold reload ({cost.Words}), "
            + $"{ReloadSpread.InSpan(reloads, at):0.#}% of the window in the last {ReloadSpread.Span.TotalMinutes:0} minutes");
    }

    // A wake that did not reload after all is taken back out of the spread and the count.
    void Unadmit(string sessionId, DateTimeOffset at) =>
        reloads = reloads.RemoveAll(reload => reload.SessionId == sessionId && reload.At == at);
}
