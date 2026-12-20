using System.Collections.Immutable;
using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT A WAKE COSTS, AND HOW MANY COLD ONES GO AT ONCE (step 4 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md,
// section 6, "What a wake costs, and who goes first").
//
// WHY. The expensive moment of a resume is a COLD RELOAD: the first call after a session's prompt cache expired writes the
// whole conversation again at the cache-write price. On 2026-11-29 21 limit resumes went out within six minutes of the
// reset and used 40% of the five-hour window before the meter could say so. The pace (UsagePace, step 3) counts running
// sessions; it cannot see that one resume costs a hundred times another. This class prices each wake and spreads the
// expensive ones out.
//
// THE ESTIMATE (Of). From the session's last call as the dead reckoning last saw it (UsageEstimate.Sessions, step 2):
//
//     cold     = now - lastCall.At > cache lifetime (5 min or 1 h; an hour when no call wrote to the cache)
//     reload$  = cold ? prompt * write price : (reads only)
//     points   = reload$ / k
//
// with the write price the session's model's input price times 1.25 (5-minute cache) or 2 (1-hour cache), as ClaudePrices
// prices them, and k the reckoning's dollars a point (ReckoningRate). A warm wake reads its cache, and the reckoning
// counts no cache reads (the meter barely moves on them, UsageReckoning's header), so a warm wake costs 0 points here.
// A session with no known last call (ClaudeSessions remembers each one the reckonings listed for two days) is certainly
// cold, but its size is unknown: it is priced as ResumeCompaction.BigPrompt on Opus 5.5 at the hour's write price, about
// one point, and it sorts after every session whose size is known.
//
// What it leaves out, on purpose. A big cold session is compacted before its resume (ResumeCompaction, task c14566d4),
// so its real cost is a Sonnet read of the conversation plus a small reload, often under half the estimate; the
// estimate stays the spec's plain one, which errs on the side of waiting, and the reckoning replaces it within a minute
// of the calls (Unread). Haiku 5.5's long-prompt price and fast mode are not modelled either; neither runs task sessions.
//
// THE SPREAD (WaitsUntil). Cold reloads Deskbar admits may add up to at most Share points (10% of the window) per Span (15
// minutes), about seven big Opus reloads; the 21 resumes of that morning would have spread over about 50 minutes instead
// of six. A sliding window: each admitted reload counts for Span from its admission. When the next one does not fit, it
// waits until enough of the oldest have aged out. One reload bigger than the whole Share still goes, alone, once nothing
// else is in the window, or it would wait forever. Warm wakes and starts of new tasks reload nothing and are never held.
//
// THE COUNT AGAINST THE PACE (Unread). An admitted reload is spent before any reading or reckoning can show it, so a
// burst could outrun the meter: the pace would keep admitting on a `used` that is minutes behind. So each admitted
// reload's points come out of what the pace's even sum spreads (PaceInput.Reloading, as keep-warm's set-aside does) at
// once, until the reckoning has seen a call of that TASK'S
// sessions after its admission (then the reckoning's `used` holds the real cost and counting the estimate as well would
// count it twice), or until Span has passed (a resume that failed and never called). The task's, not only the resumed
// session's: about half of `claude --bg --resume` calls bring the conversation back under a NEW session id (81 of 158
// measured on 2026-11-28, ClaudeSessions.NoteCopy), and the reload's calls land in that copy's transcript, which the
// poll claims for the same task. Keyed on the one id, such a reload would count twice for the whole Span (review of the
// branch). The reserve LINE does not move for this count (UsagePace's header, RELOADING): an estimate, high by design,
// must not make the reserve stop end running turns; it only slows the next admissions, and the stop sees the reload
// once the reckoning has it in `used`.
//
// THE QUEUE ORDER uses the same estimate (SessionKeeper.QueueOrder): a start before a resume, a warm session before a cold
// one, a small context before a big one, all after the status and importance and before the most-recently-updated
// tiebreak.
//
// A PURE CLASS: calls, admissions and "now" in, numbers and words out. ClaudeSessions (ClaudeSessions.Reloads.cs) keeps
// the admissions and asks it before each of the keeper's resumes.

/// <summary>What waking one session would cost the five-hour window, and what the queue order sorts it by.</summary>
/// <param name="IsStart">A new task's start: no conversation to reload.</param>
/// <param name="Cold">The session's prompt cache has expired, so the wake writes the whole conversation again.</param>
/// <param name="Prompt">The conversation's size in tokens; null when the reckoning has not seen the session.</param>
/// <param name="Points">The estimated share of the five-hour window, in points; 0 for a start or a warm wake.</param>
public sealed record ReloadCost(bool IsStart, bool Cold, long? Prompt, double Points)
{
    /// <summary>A start of a new task: nothing to reload, so it goes first and is never held by the spread.</summary>
    public static readonly ReloadCost Start = new(true, false, 0, 0);

    /// <summary>For the trace and the reasons: "cold, 312K tokens, 2.1 points", "warm, 80K tokens", "a start".</summary>
    public string Words =>
        IsStart ? "a start"
        : Cold ? string.Create(CultureInfo.InvariantCulture, $"cold, {Size}, {Points:0.0} points")
        : $"warm, {Size}";

    string Size => Prompt is { } tokens ? string.Create(CultureInfo.InvariantCulture, $"{tokens / 1000:0}K tokens") : "size unknown";
}

/// <summary>A cold reload Deskbar let go: whose session, for which task, when, and its estimated cost in points.</summary>
public sealed record AdmittedReload(string SessionId, Guid TaskId, DateTimeOffset At, double Points);

public static class ReloadSpread
{
    /// <summary>Points of the five-hour window that admitted cold reloads may add up to within <see cref="Span"/>.</summary>
    public const double Share = 10;

    /// <summary>The sliding window the <see cref="Share"/> applies to.</summary>
    public static readonly TimeSpan Span = TimeSpan.FromMinutes(15);

    /// <summary>The size a session the reckoning has not seen is priced at (see the header).</summary>
    public const long UnknownPrompt = ResumeCompaction.BigPrompt;

    /// <summary>The model a session the reckoning has not seen is priced as: the usual one of task sessions.</summary>
    public const string UnknownModel = "claude-opus-5-5";

    // A sum that lands exactly on the Share must fit, whatever the doubles' last bits say.
    const double Tolerance = 1e-9;

    /// <summary>What waking the session would cost now (see the header), from its last call as the reckoning saw it.</summary>
    /// <param name="cacheSince">When the signed-in Claude account last changed: a last call before it is cold, whatever its
    /// age (task f6fc30fc, ResumeCompaction.Warm).</param>
    public static ReloadCost Of(Maybe<SessionLastCall> last, DateTimeOffset now, ReckoningRate rate, DateTimeOffset? cacheSince = null) =>
        last.HasValue
            ? Of(last.Value, now, rate, cacheSince)
            : new ReloadCost(false, true, null, Points(UnknownPrompt, UnknownModel, ResumeCompaction.HourCache, rate));

    static ReloadCost Of(SessionLastCall last, DateTimeOffset now, ReckoningRate rate, DateTimeOffset? cacheSince)
    {
        var lifetime = last.CacheLifetime ?? ResumeCompaction.CacheLifeUnknown;
        var cold = !ResumeCompaction.Warm(last.At, lifetime, now, cacheSince);
        return new ReloadCost(false, cold, last.Prompt, cold ? Points(last.Prompt, last.Model, lifetime, rate) : 0);
    }

    /// <summary>
    /// Points of the window one cold reload of <paramref name="prompt"/> tokens costs: the prompt at the model's cache-write
    /// price for the lifetime (1.25x input for 5 minutes, 2x for an hour), over k.
    /// </summary>
    public static double Points(long prompt, string model, TimeSpan lifetime, ReckoningRate rate) =>
        rate.DollarsPerPoint <= 0m
            ? 0
            : (double)(prompt * ClaudePrices.RateOf(model).Input * WriteMultiplier(lifetime) / 1_000_000m / rate.DollarsPerPoint);

    static decimal WriteMultiplier(TimeSpan lifetime) => lifetime >= ResumeCompaction.HourCache ? 2m : 1.25m;

    /// <summary>The admitted reloads still inside <see cref="Span"/> at <paramref name="now"/>, oldest first.</summary>
    public static ImmutableList<AdmittedReload> Recent(IEnumerable<AdmittedReload> admitted, DateTimeOffset now) =>
        admitted.Where(reload => now - reload.At < Span).OrderBy(reload => reload.At).ToImmutableList();

    /// <summary>Points the admitted reloads inside <see cref="Span"/> add up to at <paramref name="now"/>.</summary>
    public static double InSpan(IEnumerable<AdmittedReload> admitted, DateTimeOffset now) =>
        Recent(admitted, now).Sum(reload => reload.Points);

    /// <summary>
    /// None when <paramref name="next"/> may go now; otherwise the moment enough of the admitted reloads have aged out of
    /// <see cref="Span"/> for it to fit (see the header). Starts and warm wakes always go.
    /// </summary>
    public static Maybe<DateTimeOffset> WaitsUntil(IEnumerable<AdmittedReload> admitted, ReloadCost next, DateTimeOffset now)
    {
        if (next.IsStart || !next.Cold) return Maybe<DateTimeOffset>.None;
        var recent = Recent(admitted, now);
        // The fewest of the oldest that must age out first: none when it fits now. With all of them gone it always fits,
        // since a reload alone in the window goes whatever its size.
        var mustLeave = Enumerable.Range(0, recent.Count + 1).First(gone => Fits(recent.Skip(gone).ToList(), next.Points));
        return mustLeave == 0 ? Maybe<DateTimeOffset>.None : Maybe.From(recent[mustLeave - 1].At + Span);
    }

    static bool Fits(IReadOnlyCollection<AdmittedReload> inWindow, double points) =>
        inWindow.Count == 0 || inWindow.Sum(reload => reload.Points) + points <= Share + Tolerance;

    /// <summary>
    /// Points of the admitted reloads that no reckoning has seen yet (see the header): each counts until the reckoning
    /// shows a call after its admission from its session or any other of its task's (<paramref name="sessionsOf"/>, a
    /// copy the resume started included), or until <see cref="Span"/> has passed.
    /// </summary>
    public static double Unread(IEnumerable<AdmittedReload> admitted, IReadOnlyDictionary<string, SessionLastCall> seen,
        Func<Guid, IEnumerable<string>> sessionsOf, DateTimeOffset now) =>
        Recent(admitted, now)
            .Where(reload => !sessionsOf(reload.TaskId).Append(reload.SessionId)
                .Any(id => seen.TryGetValue(id, out var last) && last.At > reload.At))
            .Sum(reload => reload.Points);

    /// <summary>
    /// Why a cold reload waits, for the task's "Waits to resume: " line and the trace: "cold reloads took 9.6% of the
    /// window in the last 15 minutes, 10% at most, so the next goes at 16:42".
    /// </summary>
    public static string Reason(IEnumerable<AdmittedReload> admitted, DateTimeOffset until, DateTimeOffset now, TimeZoneInfo zone) =>
        string.Create(CultureInfo.InvariantCulture,
            $"cold reloads took {InSpan(admitted, now):0.#}% of the window in the last {Span.TotalMinutes:0} minutes, {Share:0}% at most, so the next goes at {TimeZoneInfo.ConvertTime(until, zone):HH:mm}");
}
