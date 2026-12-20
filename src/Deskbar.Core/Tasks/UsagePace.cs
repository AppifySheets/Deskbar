using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE PACE: A CAP THAT FOLLOWS THE USAGE WINDOW (step 3 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md,
// sections 3 and 5; Deskbar task eb97b1f5). Petre: "be mindful of the usage limits with each session ... throttle sessions
// based on it".
//
// AppState.ClaudeMaxSessions stays the ceiling Petre sets. Under it this class works out the EFFECTIVE cap: how many
// sessions the five-hour window can afford to keep busy until it resets. ClaudeSessions.Cap reads it, so every gate the
// plain cap had (the keeper's resumes, queued starts, wrap_up and held wakes, Deskbar's own deliveries, the stalled ask)
// follows the window instead of a fixed number.
//
// THE SUM, worked out on every poll of ClaudeSessions:
//     reserve  = ReserveAt(setting, time until the reset): the setting, shrinking to ReserveFloor near the reset
//     left     = 100 - reserve - used                     (0 or less: the reserve, pace 0)
//     hours    = max(0.5, time until the five-hour window resets)
//     perBusy  = max(PerBusyFloor, points an hour one busy session spends)
//     afford   = (left - set-aside - reloading) / (perBusy * hours)
//     pace     = left <= 0 ? 0 : clamp(round(afford), 1, max)
// so the window is spent evenly to its reset: early in a window a few sessions at a time, near its end more. `hours`
// never goes under half an hour, because a turn admitted in the last minutes spends into the next window. The pace stays
// at 1 or more while any budget is left; the reserve is the hard stop.
//
//   * `used` is the dead reckoning (UsageReckoning, step 2) when it was summed after the latest reading, else the reading
//     itself. A refused window counts as 100%. Past the window's reset it is what was spent since (the reckoning's own
//     rule), and `hours` is a whole window, since the next window's reset is not known until a reading names it.
//   * The SET-ASIDE is room for keep-warm calls (task c7626c04,
//     docs/superpowers/specs/2026-11-29-keep-warm-while-held-design.md, "The budget"). Until 2026-11-30 it came out of
//     `left`, which moved the reserve line down by it: with 4.4 points set aside the stop fired at 81%, not 85%, with
//     50 minutes to the reset (task ec032b42). Now it only slows the even sum; the reserve line ignores it, and keep-warm's
//     pings past the line spend from the reserve, which they barely dent.
//   * RELOADING is the cold reloads Deskbar admitted that no reckoning has seen yet (pacing step 4, ReloadSpread): spent
//     already but not yet in `used`, so they come out of what the sum spreads at once and a burst of resumes cannot outrun
//     the meter. Like the set-aside, not out of the reserve line: they are an estimate, high by design (ReloadSpread's
//     header), and the reserve stop would end running turns on it, the just-resumed session's included, throwing away
//     the reload already paid for. Once the reckoning sees the calls they are in `used`, and the line counts them.
//   * `perBusy` comes from the reckoning (the five-hour burn over the last hour divided by the average busy sessions, the
//     manager and Petre's own included). Until there is enough data it is PerBusyDefault. STEP 0 OF THE PLAN DID NOT
//     FINISH before this was built: k was measured over three windows (UsageReckoning's header), but perBusy had one
//     trace line, 12.1 points an hour with 5.8 sessions busy at 15:14 on 2026-11-29. So the default is 10, rounded down
//     from that one line, and the floor is 3, so an hour where only claude.ai chat spent cannot make one session look
//     free. Both are constants here to change once more windows are traced.
//
// THE WEEK is paced by a line, not the even sum, because the machine does not run around the clock: spreading the week
// over 168 hours would be about twice too strict. While weekly use is no more than the elapsed share of the week plus
// WeekSlack points, it does not bind. Above the line the pace is halved (never under 1); inside the weekly reserve it is 0.
//
// THE RESERVE (section 5): 15% of the five-hour window and 10% of the week by default, never spent by Deskbar's own work.
// Once `used >= 100 - reserve` the pace is 0. THE FIVE-HOUR RESERVE SHRINKS TOWARD THE RESET (ReserveAt, task ec032b42):
// quota left at the reset is lost, so the room is worth holding while hours remain (Petre's own work, the manager,
// keep-warm) and worth little in the last hour. The setting holds until ShrinkFromHours before the reset, falls evenly to
// ReserveFloor at ShrinkToHours, and stays there. With the default 15: 85% until two hours before, 90% at an hour and a
// half, 95% in the last hour. The week's reserve does not shrink. Petre's own starts, comments, Reevaluate presses and messages to the manager
// are not capped at all, so he can always do his own work in that room.
//
// GUARDS against a nervous number (Next, given the pace before):
//   * The pace only decides who may start next. ClaudeSessions never stops a running turn for it.
//   * It moves down at once, but up by at most one per RiseEvery, so a reading that jumps back does not release a crowd.
//   * A stale reading (older than StaleAfter) does not raise the pace: the last pace holds until the meter reads again,
//     which it does at once while work waits (UsageMeter.Due). Right after a restart there is no pace before, and a stale
//     reading from the night before then gives 1 at most until a fresh one lands. The design's words "a probe that fails
//     for a while keeps the last pace, at most 1" are read the same way: no rise while the reading is stale, and 1 when
//     there is no pace to keep. Falls still apply, since the reckoning goes on moving `used` between readings.
//   * FALLBACK: only when no five-hour reading has ever arrived (not a subscriber, or an event without unifiedWindows)
//     is the pace the setting itself, today's behaviour, and the words say so.
//
// A HOLD FROM OUTSIDE (Hold): the usage watch's hold (task ec5efb52, docs/superpowers/specs/2026-11-29-usage-watch-design.md,
// section 3) sets the pace to 0 with its own reason through ClaudeSessions.PaceHold, whatever the sum says.
//
// THE MACHINE BUSY (Busy; MachineLoad, Deskbar task c454d19a): while the CPU or memory average stays over Petre's threshold
// the pace is 0 too, with PaceMode.Busy and the load in words, pacing off included, since it has its own switch. Coming out
// of it the pace climbs back one a minute from 0, pacing off included (RampAfterBusy): the sessions told to wait get their
// "carry on" one at a time, so they do not all start their builds again at once and load the machine straight back up.
// While the load of the last few seconds stays under the release thresholds (PaceInput.Calm, MachineLoad.Calm) it climbs
// one every CalmRiseEvery instead (Deskbar task b4030bec, "it should lift sooner - no machine load and tasks are
// stopped"): nine minutes from 0 to 10 with the CPU at 26% was the clock holding the sessions, not the machine. A carry-on
// that loads the machine again ends the calm within seconds, and the climb is back to one a minute.
//
// A PURE CLASS: readings, the estimate, the settings and "now" in, a decision and its words out.

/// <summary>Why the pace is what it is.</summary>
public enum PaceMode
{
    /// <summary>Pacing is turned off (Manage, `usage-pace off`): the setting is the cap, outside the reserves (Target).</summary>
    Off,
    /// <summary>No five-hour reading has ever arrived: the setting is the cap (the fallback).</summary>
    NoReading,
    /// <summary>The even sum decides.</summary>
    Even,
    /// <summary>The weekly window is above its pace line: the even sum, halved.</summary>
    WeekLine,
    /// <summary>The five-hour window is inside its reserve: 0.</summary>
    Reserve,
    /// <summary>The weekly window is inside its reserve: 0.</summary>
    WeekReserve,
    /// <summary>A hold from outside (the usage watch): 0.</summary>
    Held,
    /// <summary>The machine is busy (MachineLoad, task c454d19a): 0 until it calms down.</summary>
    Busy,
}

/// <summary>What the pace is computed from that Petre sets (AppState).</summary>
/// <param name="On">Pace sessions to the usage limit (on by default).</param>
/// <param name="Max">The ceiling, AppState.ClaudeMaxSessionsInEffect.</param>
/// <param name="Reserve">Points of the five-hour window kept for Petre.</param>
/// <param name="WeekReserve">Points of the week kept for Petre.</param>
public sealed record PaceSettings(bool On, int Max, int Reserve, int WeekReserve);

/// <summary>Everything one computation of the pace reads.</summary>
/// <param name="SetAside">Points kept out of `left` for keep-warm calls (0 until keep-warm is built).</param>
/// <param name="Hold">A hold from outside, with its reason in words; none, no hold.</param>
/// <param name="Reloading">Points of the cold reloads Deskbar admitted that no reckoning has seen yet (pacing step 4,
/// ReloadSpread.Unread); they come out of the even sum at once, as the set-aside does.</param>
/// <param name="Busy">The machine-busy hold's reason while the machine is busy (MachineLoad.Hold); none otherwise.</param>
/// <param name="Calm">Whether the load of the last few seconds is under the busy hold's release thresholds
/// (MachineLoad.Calm): the climb out of a busy spell then steps every CalmRiseEvery instead of every RiseEvery.</param>
public sealed record PaceInput(DateTimeOffset Now, UsageReading? Reading, UsageEstimate? Estimate, PaceSettings Settings,
    double SetAside, Maybe<string> Hold, double Reloading = 0, Maybe<string> Busy = default, bool Calm = false);

/// <summary>One decision of the pace, kept by ClaudeSessions until the next poll.</summary>
/// <param name="Pace">The effective cap: how many sessions Deskbar's own work may keep busy now.</param>
/// <param name="Max">The ceiling it is under (the setting).</param>
/// <param name="Why">In words, for `deskbar.cmd usage`, the bar's tooltip and the trace.</param>
/// <param name="Used">The five-hour window's share used, as the sum took it; null without a reading.</param>
/// <param name="Left">Points the sum could still spend; null without a reading.</param>
/// <param name="Hours">Hours the sum spread them over; null without a reading.</param>
/// <param name="PerBusy">Points an hour one busy session was taken to spend; null without a reading.</param>
/// <param name="Target">What the sum said before the guards held it.</param>
/// <param name="ChangedAt">When the pace last changed, for the rise guard.</param>
/// <param name="RunsOutAt">When the five-hour window would run out at the current burn, if before its reset.</param>
public sealed record PaceDecision(int Pace, int Max, PaceMode Mode, string Why, double? Used, double? Left, double? Hours,
    double? PerBusy, int Target, DateTimeOffset At, DateTimeOffset ChangedAt, DateTimeOffset? RunsOutAt)
{
    /// <summary>Whether the pace holds Deskbar's work under the setting.</summary>
    public bool Binds => Pace < Max;

    /// <summary>Whether Deskbar's automatic work stops altogether: the reserve or a hold.</summary>
    public bool Stops => Pace == 0;
}

public static class UsagePace
{
    // The words a queued start's or resume's status line opens with, before QueuedReason's words or the cap's
    // (ClaudeSessions.StartQueuedLine and ResumeQueuedLine are these). Here in Core since task 42c36ad7, so the manager's
    // machine-load lines (MachineLoadReport.Held) can tell a start the busy machine holds from one the usage holds.
    public const string StartQueuedLine = "Waits to start: ";
    public const string ResumeQueuedLine = "Waits to resume: ";

    /// <summary>
    /// What follows "Waits to start: " or "Waits to resume: " on a waiting task's status line: why its start or resume is
    /// queued (the cap's "6 task sessions are running...", the pace's, the reserve's, the busy machine's), or None on any
    /// other line. The panel's marks and `task list`'s waitsToStart (task 0a64f87a) both read it here.
    /// </summary>
    public static Maybe<string> WaitReason(string line) =>
        new[] { StartQueuedLine, ResumeQueuedLine }
            .TryFirst(start => line.StartsWith(start, StringComparison.Ordinal))
            .Map(start => line[start.Length..]);

    /// <summary>The five-hour reserve kept for Petre unless he sets another (section 5).</summary>
    public const int DefaultReserve = 15;

    /// <summary>The weekly reserve kept for Petre unless he sets another.</summary>
    public const int DefaultWeekReserve = 10;

    /// <summary>What the five-hour reserve shrinks to in the last hour before the reset (ReserveAt).</summary>
    public const double ReserveFloor = 5;

    /// <summary>Hours before the reset at which the five-hour reserve starts to shrink (ReserveAt).</summary>
    public const double ShrinkFromHours = 2;

    /// <summary>Hours before the reset at which the five-hour reserve has shrunk to ReserveFloor (ReserveAt).</summary>
    public const double ShrinkToHours = 1;

    /// <summary>
    /// The five-hour reserve in force with <paramref name="hoursToReset"/> to go (see the header): the setting until
    /// ShrinkFromHours, then evenly down to ReserveFloor at ShrinkToHours. A setting at or under the floor never shrinks.
    /// </summary>
    public static double ReserveAt(int setting, double hoursToReset) =>
        setting <= ReserveFloor || hoursToReset >= ShrinkFromHours ? setting
        : hoursToReset <= ShrinkToHours ? ReserveFloor
        : ReserveFloor + (setting - ReserveFloor) * (hoursToReset - ShrinkToHours) / (ShrinkFromHours - ShrinkToHours);

    /// <summary>The highest reserve Manage and the pipe accept: anything more would leave Deskbar no window at all.</summary>
    public const int MaxReserve = 90;

    /// <summary>perBusy until the reckoning has an hour of samples (see the header: one measured line, 12.1).</summary>
    public const double PerBusyDefault = 10;

    /// <summary>perBusy never goes under this (see the header).</summary>
    public const double PerBusyFloor = 3;

    /// <summary>`hours` never goes under this: a turn admitted in the last minutes spends into the next window.</summary>
    public const double MinHours = 0.5;

    /// <summary>The weekly pace line's slack above the elapsed share of the week, in points.</summary>
    public const double WeekSlack = 10;

    /// <summary>A reading older than this does not raise the pace.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);

    /// <summary>The pace rises by at most one this often.</summary>
    public static readonly TimeSpan RiseEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often the pace rises by one while it climbs out of a busy spell and the load stays calm (PaceInput.Calm, see the
    /// header). The poll runs every 15 seconds, so this is one step a poll.
    /// </summary>
    public static readonly TimeSpan CalmRiseEvery = TimeSpan.FromSeconds(15);

    // The words that say a climb comes out of a busy spell; carried on every step of it, so the next step knows.
    const string AfterBusy = " after the machine was busy";

    // Whether the decision before was the busy spell itself or a step of the climb out of it.
    static bool ClimbsAfterBusy(PaceDecision before) =>
        before.Mode == PaceMode.Busy || before.Why.EndsWith(AfterBusy, StringComparison.Ordinal);

    /// <summary>
    /// Whether the pace is still under what the usage allows only because it climbs back out of a busy spell (the rise
    /// guard or RampAfterBusy, whose words end with " after the machine was busy"). What holds the work then is the
    /// machine, not the usage: QueuedReason says so (Deskbar-reports #47).
    /// </summary>
    public static bool ClimbsBackAfterBusy(PaceDecision decision) =>
        decision.Pace < decision.Target && decision.Why.EndsWith(AfterBusy, StringComparison.Ordinal);

    // The rise guard's words and step for a climb: faster while out of a busy spell and calm (see the header).
    static (TimeSpan Every, string Words) Rise(bool afterBusy, bool calm) =>
        afterBusy && calm ? (CalmRiseEvery, "rising to it by one every 15 seconds while the load stays low")
        : (RiseEvery, "rising to it by one a minute");

    static readonly TimeSpan Week = TimeSpan.FromDays(7);

    /// <summary>
    /// The pace now, given the decision before (none after a start): the sum, then the guards (see the header).
    /// </summary>
    public static PaceDecision Next(Maybe<PaceDecision> before, PaceInput input)
    {
        var target = Target(input);
        // A hold and the machine busy give 0 at once. Off and the fallback are not paced, so they give the setting at once,
        // except while they climb back out of a busy spell (RampAfterBusy).
        if (target.Mode is PaceMode.Held or PaceMode.Busy)
            return Changed(before, target with { Target = target.Pace });
        if (target.Mode is PaceMode.Off or PaceMode.NoReading)
            return Changed(before, RampAfterBusy(before, target, input.Now, input.Calm));
        var stale = input.Reading?.FiveHour is { } five && input.Now - five.ReadAt > StaleAfter;
        var previous = before.Where(b => b.Mode is not (PaceMode.Off or PaceMode.NoReading)).Map(b => b.Pace);
        var pace = target.Pace;
        // A stale reading keeps the last SUMMED pace, never a hold's or a busy spell's 0 (review of task c454d19a): with
        // every session paused and nothing queued the meter reads nothing (UsageMeter.Due), so a 0 kept until it reads
        // again would wait for ever. It gives 1 then, as after a restart.
        var summed = before.Where(b => b.Mode is not (PaceMode.Off or PaceMode.NoReading or PaceMode.Held or PaceMode.Busy)).Map(b => b.Pace);
        // Out of a busy spell the climb is faster while the load stays calm (see the header); any other rise keeps RiseEvery.
        var afterBusy = before.HasValue && ClimbsAfterBusy(before.Value);
        var rise = Rise(afterBusy, input.Calm);
        if (stale) pace = Math.Min(pace, summed.GetValueOrDefault(1));
        else if (previous.HasValue && pace > previous.Value)
            pace = input.Now - before.Value.ChangedAt >= rise.Every ? previous.Value + 1 : previous.Value;
        var why = pace == target.Pace ? target.Why
            : stale ? $"{target.Why}; held at {pace} until the meter reads again (its last reading is {(int)(input.Now - input.Reading!.FiveHour!.ReadAt).TotalMinutes} min old)"
            : $"{target.Why}; {rise.Words}{(afterBusy ? AfterBusy : "")}";
        return Changed(before, target with { Pace = pace, Target = target.Pace, Why = why });
    }

    // Out of a busy spell, with pacing off or no reading, the setting is reached one a minute (see the header): the pace
    // before was Busy's 0, or this mode's own pace still under its setting. Anything else gives the setting at once.
    // OUT OF THE RESERVE TOO (Deskbar task dafcfa83, review of the branch): with pacing off the reserve is 0 now (Target),
    // and leaving it straight to the setting released every held wake and queued resume in one poll, right at the line,
    // where the reserve stop could cut them again as the reckoning crept back over it. With pacing on the rise guard climbs
    // one a minute there; pacing off climbs the same way, out of the reserve as out of a busy spell.
    // Out of a busy spell (not the reserve) the step is CalmRiseEvery while the load stays calm (Deskbar task b4030bec, the
    // header): the reserve is about the usage, which a quiet CPU says nothing about.
    static PaceDecision RampAfterBusy(Maybe<PaceDecision> before, PaceDecision target, DateTimeOffset now, bool calm)
    {
        var climbing = before.HasValue && before.Value.Pace < target.Pace
            && (before.Value.Mode is PaceMode.Busy or PaceMode.Reserve or PaceMode.WeekReserve
                || (before.Value.Mode == target.Mode && before.Value.Pace < before.Value.Target));
        if (!climbing) return target with { Target = target.Pace };
        // What it climbs out of, in words: named on the first step, then carried from the decision before.
        var after = before.Value.Mode switch
        {
            PaceMode.Busy => AfterBusy,
            PaceMode.Reserve or PaceMode.WeekReserve => " after the usage reserve",
            _ => before.Value.Why.EndsWith(" after the usage reserve", StringComparison.Ordinal) ? " after the usage reserve" : AfterBusy,
        };
        var rise = Rise(after == AfterBusy, calm);
        var pace = now - before.Value.ChangedAt >= rise.Every ? before.Value.Pace + 1 : before.Value.Pace;
        return target with
        {
            Pace = pace,
            Target = target.Pace,
            Why = pace == target.Pace ? target.Why : $"{target.Why}; {rise.Words}{after}",
        };
    }

    // The decision with ChangedAt carried over from the one before while the pace stays the same.
    static PaceDecision Changed(Maybe<PaceDecision> before, PaceDecision next) =>
        before.HasValue && before.Value.Pace == next.Pace ? next with { ChangedAt = before.Value.ChangedAt } : next;

    /// <summary>
    /// The decision when the window is inside a reserve (Reserve or WeekReserve), none otherwise, WHATEVER THE USAGE WATCH'S
    /// HOLD SAYS. Target checks the hold first, so while the hold is on the pace's own mode is Held even past 85%, and the
    /// reserve stop (ReserveStop, task 543e147b) would miss the very burst it exists for (found by the usage watch's
    /// session). The bar still says "held" with the alarm's reason; this only asks the reserve's question. Pacing turned
    /// off does not turn the reserve off either: Petre, "i want 85 to hold either way".
    /// </summary>
    public static Maybe<PaceDecision> Reserve(PaceInput input) =>
        Target(input with { Hold = Maybe<string>.None, Busy = Maybe<string>.None, Settings = input.Settings with { On = true } })
            is { Mode: PaceMode.Reserve or PaceMode.WeekReserve } inside
            ? Maybe.From(inside)
            : Maybe<PaceDecision>.None;

    /// <summary>
    /// Points of each usage window a PRIORITY task never spends (Deskbar task 861bbb5a, TaskItem.Priority). Petre: "leave 5%
    /// and never go past that for ai reserve". A priority task runs past the reserve his settings keep (85% of the five
    /// hours and the week's by default), but stops 5 points short of either window's end, where only his own work goes.
    /// </summary>
    public const int PriorityReserve = 5;

    /// <summary>
    /// The decision when either usage window is inside the room a PRIORITY task leaves (PriorityReserve, or the setting
    /// when he keeps less than that), none otherwise; the one usage gate a priority task does not get past. The usage
    /// watch's hold and the machine-busy hold are left out, as Reserve leaves them out: a priority task goes past both.
    /// A window Claude itself refuses reads as 100% used (Target), so Claude's own limit stops it here too.
    /// </summary>
    public static Maybe<PaceDecision> PriorityHeld(PaceInput input) =>
        PriorityTarget(input) is { Mode: PaceMode.Reserve or PaceMode.WeekReserve } inside
            ? Maybe.From(inside)
            : Maybe<PaceDecision>.None;

    /// <summary>
    /// The pace as a PRIORITY task sees it (PriorityHeld): pacing on, no usage watch hold, no machine-busy hold, and only
    /// PriorityReserve points of either window kept back. Its Pace and Left feed the reserve stop's carry-on margin for a
    /// priority session stopped before (ReserveStop.MayCarryOn), as the real pace's feed it for the others.
    /// </summary>
    public static PaceDecision PriorityTarget(PaceInput input) =>
        Target(input with
        {
            Hold = Maybe<string>.None,
            Busy = Maybe<string>.None,
            Settings = input.Settings with
            {
                On = true,
                Reserve = Math.Min(input.Settings.Reserve, PriorityReserve),
                WeekReserve = Math.Min(input.Settings.WeekReserve, PriorityReserve),
            },
        });

    /// <summary>
    /// The pace the usage alone gives while the machine is busy (Deskbar task c200edf4): <paramref name="current"/>'s
    /// pace when the machine is not what holds it, else what Target says with the busy input left out. The usage watch's
    /// hold and the reserves still give 0 here; only the PC's load is set aside.
    /// </summary>
    /// <remarks>
    /// WHY. The busy hold is about the PC, and some of Deskbar's own work does not load it: a finished task's wrap-up (its
    /// pull request merged; a release to follow, a deploy to check, a thread to answer) and a session's deploy check, which
    /// reads one version page. Petre, 2026-12-08: "for a finished task, it shouldn't be limited by resources. same for the
    /// version check". BusyPause and CommentWaker give that work the slots this pace leaves (ClaudeSessions.FreeSlotsBesideBusy).
    /// No rise guard: a spell's 0 says nothing about how fast the usage may climb, and the wrap-up is a handful of turns.
    /// </remarks>
    public static int BesideBusy(PaceDecision current, PaceInput input) =>
        current.Mode == PaceMode.Busy ? Target(input with { Busy = Maybe<string>.None }).Pace : current.Pace;

    /// <summary>
    /// Why a wake of Deskbar's own that reloads a cold session must wait, none when it may go: the five-hour window, with
    /// the wake's <paramref name="points"/> added, would reach the SETTING's line (100 less the reserve setting, 85% by
    /// default), whatever the shrinking reserve allows (ReserveAt) and whatever the pacing switch says.
    /// </summary>
    /// <remarks>
    /// WHY (task 7b445bda, Petre's pick "A: hold cold wakes past 85%" on 2026-12-11). The reserve shrinks to 5% in the last
    /// two hours before the reset (ReserveAt), so the line Deskbar's own work stops at climbs from 85% to 95%, and the pace
    /// gives at least one slot below it. Each of Deskbar's own wakes of a session whose cache had expired (a stall ask, a
    /// watch nudge, a reserve or machine-busy carry-on, a deploy check) then reloaded or compacted 150K to 230K tokens, about
    /// a point each. Measured on 2026-12-08: the window went from 87% to 100% between 15:24 and 16:53, and from 86% to 100%
    /// between 20:20 and 22:13, every task session idle, on those wakes. A warm session's wake costs a fraction of that and
    /// still goes under the shrinking line; a cold one waits until the window resets below the setting's line.
    ///
    /// The wake's own cost is added to `used` so that a wake at 84.5% that costs two points does not carry the window past
    /// 85%: the dead reckoning also ran about a point under the meter in those spells, and this margin covers that too.
    /// Like Reserve, the usage watch's hold and the busy machine are left out: this asks only about the window.
    /// </remarks>
    /// <param name="input">The pace's input now (ClaudeSessions.PaceInputNow).</param>
    /// <param name="points">What the wake is estimated to cost (ReloadSpread.Of), 0 when unknown.</param>
    public static Maybe<string> ColdWakeHeld(PaceInput input, double points)
    {
        var line = 100 - input.Settings.Reserve;
        var window = Target(input with { Hold = Maybe<string>.None, Busy = Maybe<string>.None, Settings = input.Settings with { On = true } });
        // The admitted reloads not yet on the meter (Reloading) count too: a burst let go in one poll is otherwise judged
        // against the same `used` wake by wake (review of the branch).
        return window.Used is { } used && used + Math.Max(0, input.Reloading) + Math.Max(0, points) >= line
            ? Maybe.From(Inv($"the five-hour window is at {used:0}% and a cold session's wake costs about {Math.Max(0, points):0.#} points, so it waits for the reset below {line}%"))
            : Maybe<string>.None;
    }

    /// <summary>What the sum says, before the guards (see the header). ChangedAt is <c>At</c>.</summary>
    public static PaceDecision Target(PaceInput input)
    {
        var (now, settings) = (input.Now, input.Settings);
        var max = Math.Max(1, settings.Max);
        PaceDecision Decide(int pace, PaceMode mode, string why, double? used = null, double? left = null, double? hours = null,
            double? perBusy = null, DateTimeOffset? runsOut = null) =>
            new(pace, max, mode, why, used, left, hours, perBusy, pace, now, now, runsOut);

        if (input.Hold is { HasValue: true } hold) return Decide(0, PaceMode.Held, hold.Value);
        if (input.Busy is { HasValue: true } busy) return Decide(0, PaceMode.Busy, busy.Value);
        // PACING OFF STILL KEEPS THE RESERVE (Deskbar task dafcfa83). Off used to give the setting even inside the reserve,
        // so every gate that reads the pace (the queued starts, the keeper's resumes, the manager's event wakes and every
        // message of Deskbar's in CommentWaker, the pull request watch's "merged" and "runs finished" nudges among them)
        // let work through at 99%, and the reserve stop, which already held at 85% either way (Reserve, below), stopped
        // that very turn a poll later. Measured 2026-12-05 at 15:03:27: three merge nudges woke three sessions at 99%, one
        // stopped 12 s later. Petre: "even this should wait for the limit". So with pacing off the reserve, the week's
        // included, is 0 as it is with pacing on, and only the even sum and the week's line are switched off. His own
        // starts, comments and Reevaluate presses are not capped by the pace at all (ReserveAsk asks him), so nothing of
        // his waits for this. The hold and the busy machine were checked above, so the inner Target sees neither.
        // Outside the reserves the Off decision still carries the window's numbers (Used, Left), so the reserve stop's and
        // the hold's carry-on margin (ReserveStop.MayCarryOn) applies with pacing off too: without Left it let carry-ons go
        // at 84.9%, and the stop, carry-on, stop again the margin is there for came back (review of the branch).
        if (!settings.On)
        {
            var paced = Target(input with { Settings = settings with { On = true } });
            return paced.Mode is PaceMode.Reserve or PaceMode.WeekReserve
                ? paced
                : Decide(max, PaceMode.Off, "pacing is off, so the cap is the setting",
                    paced.Used, paced.Left, paced.Hours, paced.PerBusy, paced.RunsOutAt);
        }
        if (input.Reading?.FiveHour is not { } five)
            return Decide(max, PaceMode.NoReading, "no usage reading has arrived yet, so the cap is the setting");

        var reset = five.ResetBy(now);
        // The reckoning counts only when it was summed after the reading, and past the reset only when summed after the
        // reset: one summed before it still holds the old window's share, which would read as the reserve (review of
        // step 3).
        var reckoned = input.Estimate is { Percent: { } percent } estimate && estimate.At >= (reset ? five.ResetsAt : five.ReadAt)
            ? percent : (double?)null;
        var used = !reset && !five.Allows ? 100
            : reset ? reckoned ?? 0
            : reckoned ?? five.Utilization * 100;
        var toReset = reset ? UsageReckoning.Window.TotalHours : Math.Max(0, (five.ResetsAt - now).TotalHours);
        var hours = Math.Max(MinHours, toReset);
        var perBusy = Math.Max(PerBusyFloor, input.Estimate?.PerBusy ?? PerBusyDefault);
        // THE RESERVE SHRINKS TOWARD THE RESET (ReserveAt) and keep-warm's set-aside is NOT added to it (task ec032b42): the
        // set-aside only slows the even sum below, it never moves the stop line. `left` is the room to the reserve line,
        // which the reserve stop's carry-on margin reads (ReserveStop.MayCarryOn).
        var reserve = ReserveAt(settings.Reserve, toReset);
        var left = 100 - reserve - used;
        var runsOut = input.Estimate?.BurnPerHour is { } burn && burn > 0 && !reset
            ? now + TimeSpan.FromHours(Math.Max(0, 100 - used) / burn) is var at && at < five.ResetsAt ? at : (DateTimeOffset?)null
            : null;
        if (left <= 0)
            return Decide(0, PaceMode.Reserve,
                Inv($"the five-hour window is at {used:0}%, inside the {reserve:0.#}% kept for you{(reserve < settings.Reserve ? Inv($" ({settings.Reserve}%, shrinking to {Math.Min(ReserveFloor, settings.Reserve):0}% in the last hour before the reset)") : "")}"),
                used, left, hours, perBusy, runsOut);

        // Keep-warm's set-aside comes out of what the sum spreads, so Deskbar's own work slows as the line nears; past it
        // the clamp below still gives one session until the reserve line itself. Keep-warm's pings, once the line is
        // crossed, spend from the room kept for Petre (task ec032b42, approved 2026-11-30): a fraction of a point an hour
        // when steady, against the 4-5 points the set-aside used to take off every window's stop line.
        // The admitted reloads not yet on the meter come out the same way (pacing step 4, the header's RELOADING).
        var afford = (left - input.SetAside - input.Reloading) / (perBusy * hours);
        var pace = Math.Clamp((int)Math.Round(afford, MidpointRounding.AwayFromZero), 1, max);
        // The words add up to the pace: the set-aside is named when there is one, and a sum under nothing reads as 0 (the
        // clamp still gives one session until the reserve line).
        var aside = (input.SetAside > 0 ? Inv($", less {input.SetAside:0.#} kept for keep-warm,") : "")
            + (input.Reloading > 0 ? Inv($", less {input.Reloading:0.#} of reloads not yet on the meter,") : "");
        var why = Inv($"{left:0} points left{aside} over {hours:0.0} h at {perBusy:0.0} points an hour a session affords {Math.Max(0, afford):0.0} sessions");

        // The week's pace line, only while its reading still holds.
        if (input.Reading.SevenDay is { } week && !week.ResetBy(now))
        {
            var weekUsed = week.Allows ? week.Utilization * 100 : 100;
            if (weekUsed >= 100 - settings.WeekReserve)
                return Decide(0, PaceMode.WeekReserve, Inv($"the week is at {weekUsed:0}%, inside the {settings.WeekReserve}% kept for you"),
                    used, left, hours, perBusy, runsOut);
            var elapsed = Math.Clamp((now - (week.ResetsAt - Week)) / Week, 0, 1) * 100;
            if (weekUsed > elapsed + WeekSlack)
                return Decide(Math.Max(1, pace / 2), PaceMode.WeekLine,
                    Inv($"{why}, halved because the week is at {weekUsed:0}% with {elapsed:0}% of it gone"), used, left, hours, perBusy, runsOut);
        }
        return Decide(pace, PaceMode.Even, why, used, left, hours, perBusy, runsOut);
    }

    // --- words ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// What a queued start's or resume's status line says after "Waits to start: " or "Waits to resume: " while the pace,
    /// not the setting, holds it (section 7). The plain cap keeps its own words.
    ///
    /// SAY BY WHAT AND UNTIL WHEN (task baf83d68, item 5). It used to be the bare words "usage pace", and on 2026-11-30 at
    /// 10% of a fresh window Petre read five tasks under "Waits to resume: usage pace" as a bug ("there's no usage pace
    /// right now"): the pace was 1 because the first 23 minutes burned 32 points an hour, and his own three sessions,
    /// which are never held, filled that one slot. Nothing on the task said so. Now the line names what holds it:
    ///
    ///   * Held (the usage alarm): "usage held until 23:41", the hold's end (UsageHold.EndsAt) when the caller knows it.
    ///   * Reserve: "usage reserve until the 14:50 reset", the five-hour window's reset; no percentage, since the reserve
    ///     moves toward the reset (ReserveAt), and "past 85%" at 92% in the last hour would read as a wrong sum.
    ///   * WeekReserve: "week reserve until Fri 03:00".
    ///   * Even and WeekLine: "usage pace allows 1 session now, 6 at most", the slots the window affords for Deskbar's
    ///     own work under the setting's most (task 80d999cf: "usage pace 1 of 6" read as one of six slots taken). Nothing gives a time
    ///     here: the task goes when a running session ends or the burn slows enough for the pace to rise. How many run
    ///     now (the user's own included: they are never held, but they fill the slots) is on the bar's footer, "3/1",
    ///     NOT in the line: the line is stored on every waiting task, and a count that moves with every turn anywhere
    ///     would rewrite them all (a save, a pulse and an UpdatedAt bump each) several times a minute for hours (review
    ///     of the branch). The pace itself moves seldom (UsagePace.Next lets it rise one a minute at most, one every 15 seconds while it climbs out of a busy spell on a calm machine).
    ///
    /// The status line is meant to stay short (about 60 characters), so the words are terse; the bar's tooltip and
    /// `deskbar.cmd usage` carry the full reason (Summary, WithPace).
    /// </summary>
    /// <param name="decision">The pace now.</param>
    /// <param name="until">When the hold, the reserve or the week reserve ends, when known; ignored by the pace's words.</param>
    /// <param name="zone">The zone the times are shown in (Petre's local).</param>
    /// <param name="heldFor">
    /// While the usage alarm holds: the signals it holds for ("reload-storm"), said before the time (task 3206e543). On
    /// 2026-11-30 "usage held until 20:36" left Petre asking "20:36? Why?": the time was the hold's end, moved forward on
    /// every check while fast burn stayed tripped, and nothing on the line named the alarm. Now it reads "usage held
    /// (fast-burn) until 20:36", and the usage log (`deskbar.cmd usage log`) has each move of the end and why.
    /// </param>
    public static string QueuedReason(PaceDecision decision, Maybe<DateTimeOffset> until, TimeZoneInfo zone, Maybe<string> heldFor = default)
    {
        string At(string format) => until.Map(at => " " + string.Format(CultureInfo.InvariantCulture, format,
            TimeZoneInfo.ConvertTime(at, zone).ToString(decision.Mode == PaceMode.WeekReserve ? "ddd HH:mm" : "HH:mm", CultureInfo.InvariantCulture)))
            .GetValueOrDefault("");
        // THE CLIMB AFTER A BUSY SPELL IS THE MACHINE'S (Deskbar-reports #47: "usage limit when i'm at 3%"). Coming out of
        // a busy spell the pace climbs back from 0 one step at a time, under what the usage allows (Target). The words used
        // to be the sum's, "usage pace allows 1 session now, 10 at most", which IsUsageReason reads as a usage reason, so a
        // carry-on the machine had just released sat under the Inbox's "Usage limit" with the window at 2%. They now start
        // with "machine busy" (CarryOnWait's and MachineLoadReport's machine words), so the task stays under "Machine busy"
        // until the climb reaches what the usage allows; from there on, the sum's words, and the usage, hold it.
        if (ClimbsBackAfterBusy(decision))
            return Inv($"machine busy until just now, the pace climbs back: {decision.Pace} {(decision.Pace == 1 ? "session" : "sessions")} now, {decision.Max} at most");
        return decision.Mode switch
        {
            PaceMode.Held => AlarmWords + heldFor.Map(signals => $" ({signals})").GetValueOrDefault("") + At("until {0}"),
            PaceMode.Reserve => "usage reserve" + At("until the {0} reset"),
            PaceMode.WeekReserve => "week reserve" + At("until {0}"),
            // The machine-busy hold (task c454d19a): no time, it ends when the load does.
            PaceMode.Busy => "machine busy",
            // "allows 1 session now, 6 at most" (task 80d999cf): the bare "usage pace 1 of 6" read as "one of six slots is
            // taken, so why wait?" to the manager on 2026-11-30, when the pace was 1 and one session already ran.
            _ => Inv($"usage pace allows {decision.Pace} {(decision.Pace == 1 ? "session" : "sessions")} now, {decision.Max} at most"),
        };
    }

    // How each of QueuedReason's usage reasons starts: the usage alarm's hold, the reserve, the week reserve and the pace's
    // own sum. Not "machine busy" (BusyPause's hold, about the PC, not the usage), nor the cap's words, which are
    // ClaudeSessions' own ("10 task sessions are running"), nor the reload spread's ("cold reloads took ..."), a pause of
    // minutes between cold resumes rather than a wait for the usage to come back.
    static readonly IReadOnlyList<string> UsageReasonStarts = [AlarmWords, LegacyAlarmWords, "usage reserve", "week reserve", "usage pace"];

    // THE ALARM'S HOLD SAYS "USAGE ALARM" (Deskbar task 45dfd9b3, Petre on 2026-12-12: "why the limit?"). Three tasks sat
    // under the red usage-limit count on the Claude card at 56% of the window: the alarm held them for a reload storm, not
    // the limit. The line read "usage held (reload-storm)", which said neither. It now reads "usage alarm (reload-storm)
    // until 17:40", and the card's tooltip counts these apart (HeldByAlarm). "usage held" is still read, since lines
    // written by older builds stay on tasks until the poll takes them back.
    const string AlarmWords = "usage alarm";
    const string LegacyAlarmWords = "usage held";

    /// <summary>
    /// Whether a task's status line says the usage alarm's hold keeps it back: a queued start or resume ("Waits to start:
    /// usage alarm (reload-storm) until 17:40") or a carry-on held by it (CarryOnWait's ", waits: usage alarm ..."), rather
    /// than the limit, the reserve or the pace's sum.
    /// </summary>
    public static bool HeldByAlarm(string? line) =>
        (line is null ? Maybe<string>.None : WaitReason(line))
            .Or(CarryOnWait.ReasonOf(line))
            .Map(reason => reason.StartsWith(AlarmWords, StringComparison.Ordinal) || reason.StartsWith(LegacyAlarmWords, StringComparison.Ordinal))
            .GetValueOrDefault(false);

    /// <summary>
    /// Whether a "Waits to start: " or "Waits to resume: " reason (what follows those words on a task's status line) is one
    /// of QueuedReason's usage reasons, so the task waits for the usage to allow it rather than for a free slot or a calm
    /// machine. The Inbox gives such a task the usage limit's mark and section (task ff885580, InboxMarks.WaitsForLimit).
    /// Read from the stored words because the line is all a task carries; UsagePaceTests check every mode's words against
    /// it, so a new wording that this list misses fails there.
    /// </summary>
    public static bool IsUsageReason(string reason) =>
        UsageReasonStarts.Any(start => reason.StartsWith(start, StringComparison.Ordinal));

    /// <summary>
    /// What holds Deskbar's messages in the usage's words, given the pace with the busy machine set aside (`alone`), once
    /// its slots are known to be full: the pace's reason while the usage really keeps it under the setting
    /// (<see cref="PaceDecision.Binds"/>), None while the pace is at its ceiling, since then only the cap fills the slots.
    /// ClaudeSessions.MessagesHeldByUsage asks it in a busy spell; CommentWaker files a held wake under Usage limit by it.
    /// </summary>
    // A FULL CAP IS NOT THE USAGE LIMIT (Deskbar task d5ffd8e0, Petre on 2026-12-20 at 51% of the window: "what's that 5 for?
    // i don't have that limit"). In a busy spell the machine's pace is set aside and the usage's asked alone, and its words
    // were taken whatever they said. With ten sessions running against a cap of eight, "usage pace allows 8 sessions now, 8
    // at most" filled the slots: the pace at its ceiling, the usage holding nothing back. Those words start with "usage
    // pace", so IsUsageReason took them, and six waiting wakes wore the red usage-limit mark on the Claude card. They wait
    // for a slot under the cap, and say so now: None here leaves them under "Waiting for a slot".
    public static Maybe<string> UsageHoldsBesideBusy(PaceDecision alone, Maybe<DateTimeOffset> until, TimeZoneInfo zone) =>
        alone.Binds ? Maybe.From(QueuedReason(alone, until, zone)).Where(IsUsageReason) : Maybe<string>.None;

    /// <summary>
    /// The bar's usage line with the pace in it (section 7): " · pace 3 of 5" after the reset time, and " · 4 wait" while
    /// the pace holds work back, the tooltip told why. Unchanged while pacing is off or has no reading.
    /// </summary>
    public static UsageLine WithPace(UsageLine line, PaceDecision decision, int waiting, TimeZoneInfo zone)
    {
        if (decision.Mode is PaceMode.Off or PaceMode.NoReading) return line;
        var wait = decision.Binds && waiting > 0 ? $" · {waiting} wait" : "";
        var waits = waiting > 0 ? $"\n{waiting} {(waiting == 1 ? "start or resume waits" : "starts and resumes wait")} for a slot." : "";
        // The usage watch's hold (section 3 of docs/superpowers/specs/2026-11-29-usage-watch-design.md): the line says
        // "held" rather than "pace 0 of 5", which would read as a sum that came out at nothing, and the tooltip carries the
        // hold's reason, every tripped signal with its summary and when it lets go (UsageHold.Reason).
        if (decision.Mode == PaceMode.Held)
            return line with { Rest = $"{line.Rest} · held{wait}", Tip = $"{line.Tip}\nHeld: {decision.Why}.{waits}" };
        // The machine-busy hold (task c454d19a): "machine busy" beside the usage, and the load in the tooltip.
        if (decision.Mode == PaceMode.Busy)
            return line with
            {
                Rest = $"{line.Rest} · machine busy{wait}",
                Tip = $"{line.Tip}\nMachine busy: {decision.Why}. Deskbar's own starts, resumes and messages wait until it calms down.{waits}",
            };
        var outAt = decision.RunsOutAt is { } at
            ? $" At this rate the window runs out at {TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture)}, before its reset."
            : "";
        return line with
        {
            Rest = $"{line.Rest} · pace {decision.Pace} of {decision.Max}{wait}",
            Tip = $"{line.Tip}\nPace: {decision.Pace} of {decision.Max} sessions for Deskbar's own work, because {decision.Why}.{outAt}{waits}",
        };
    }

    /// <summary>`deskbar.cmd usage`'s line for the pace.</summary>
    public static string Summary(PaceDecision decision) => $"pace {decision.Pace} of {decision.Max}: {decision.Why}";

    /// <summary>The trace's line when the pace changes.</summary>
    public static string TraceLine(PaceDecision decision) =>
        Inv($"usage pace: {decision.Pace} of {decision.Max} ({decision.Mode}, sum {decision.Target}): {decision.Why}");

    static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
