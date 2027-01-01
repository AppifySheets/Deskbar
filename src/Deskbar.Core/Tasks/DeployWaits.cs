using System.Collections.Immutable;

namespace Deskbar.Core.Tasks;

// A QUESTION WAITING ON A DEPLOY IS CHECKED BY ITS SESSION, AND DESKBAR WAKES IT TO DO SO (task 6a4104c0).
//
// WHY. On 2026-11-27 an iam.ge task (d8ec9aa7) asked the user to merge its stacks pull request and redeploy three stacks
// in Portainer. Its session ended the turn with "Once the logs show the new version running, I'll confirm the deploy"
// and set nothing to bring it back: no cron, no wakeup, no monitor (it had set one for every earlier pull request it
// asked about). The user deployed, and for over an hour the task still asked him to deploy. Nothing in Deskbar could catch
// it: the stalled ask covers only tasks In progress (StalledTasks), the repository watch only follows the pull requests a
// task recorded (the stacks one was opened by CI), and a Portainer redeploy is invisible to Deskbar. The briefing did
// tell the session to "check on a schedule", in one clause of a long bullet. The user picked the fix: Deskbar wakes the
// session to check, rather than trusting each session to remember.
//
// WHO IS WOKEN. An open task waiting on the user (Waiting on you) whose question is a deploy hand-over (`task ask
// --deploy`, task a87891ca; see ONLY A HAND-OVER below), that DeployNotices.WaitingOn says still waits on one (a
// session, not Done, Closed, snoozed or between runs, and a pull request outside this build's
// repository that GitHub says is merged with no deploy reported), with a LIVE session and none of its sessions busy. Both
// halves are needed: the question alone would wake a task whose change is reported already, and the merged pull request
// alone would wake a task waiting on the user for something else entirely (d8ec9aa7 waited hours on clinical questions
// with its design pull request merged and no deploy reported). A session that has ended is left alone: resuming a dead
// session once a day for good costs more than the nudge is worth, and the user sees the question anyway.
//
// ONLY A HAND-OVER, AND NEVER AFTER "CANNOT TELL" (Deskbar-reports #157 and #185, task f177f7ca). Any question holding the
// word "deploy" used to count, for sessions whose briefing did not know --deploy yet. But a merged pull request with no
// deploy report plus a passing mention is common: a phone install that named a redeploy as an extra (#157), a decision
// on who fixes two code gaps that said a deploy pull request was merged (#185). Each woke its session to check a deploy
// nobody was making, and told it to run `task answered`, which would have closed the user's open decision. The session
// says which question is a deploy, so its mark alone is read; the reply to a plain ask that mentions a deploy tells the
// session so (RemoteControl.HandOverHintText). A session that reported `task deployed - --unknown` (TaskItem.DeployUnknown)
// said it cannot look, so a hand-over of its is not checked either while that stands: a new pull request or a deploy
// report clears it. A recipe handed over later and dropped is newer word that it can look (DeployRecipes.DroppedUnreported
// compares the times), so that one is still checked.
//
// WHEN. On a schedule counted from when the question began to stand (RepliedTasks.AskedAt), backing off: 15 minutes after
// the ask, then 30 minutes later, then 50, then 6 hours, then once a day. The schedule is fixed by the ask, not by the
// last change on the task, so a session that sets its status line while checking does not restart it. A new question
// starts a new schedule.
//
// WHY ONCE A DAY IN THE END (task f75b93a4). The last gap was 2 hours until 2027-01-01. The prompt cache lives one hour,
// so each of those checks wrote the whole conversation again, a little longer each time, and mostly to read "not yet": on
// 2026-12-31 two tasks got 18 checks that wrote 1.9M of the day's 2.77M cold tokens, about 18 points of the five-hour
// window. A cold check costs the same whatever the gap before it, so only fewer checks cost less. Most deploys land soon
// after the ask, so the first three stay close together and inside the cache's hour: the third comes 50 minutes after the
// second, KeepWarm.RoundAfter's figure, where the old 60 found the cache just gone. The one 6 hours later finds a deploy
// made the same day. After that a deploy can go unseen for up to a day, unless another task reports one of the same
// repository (DeployNotices) or the user writes on the task, both of which wake the session at once. A page that shows
// its commit costs nothing to check, and the check itself asks for it (SessionBriefing.DeployCheck).
//
// A SLOT IS SPENT BY A CHECK THAT REACHED THE SESSION, and by nothing else (task f75b93a4). The wake ledger says when that
// was: every road writes its entry once the message went out, on this PC or to a server, and the file outlives a restart
// (WakeLedger). A slot later than the task's last deploy-check entry is due, however long ago it passed. So a slot missed
// while the sessions were busy or Deskbar was not running is taken late, once, and a restart (a release restarts Deskbar
// several times a day) repeats no check that was made. Before, the slot counted as spent when the check was handed to
// CommentWaker, in memory only, and one from before the start was skipped: with 2 hours between checks that hardly
// mattered, but with a day between them a computer off every night at the slot's hour would never check, and a check held
// for the usage reset and lost to a restart, or skipped because the session had no waiter, would be a day late.
//
// A CHECK THAT DID NOT GET THERE IS TRIED AGAIN after RetryAfter, or at the next slot if that comes first. Trying costs no
// tokens when nothing is woken, and while CommentWaker still holds the last one, or it waits for a server that is away, the
// new one is dropped (HeldOnce, HostedActQueue.DeployCheckWaits). One gap is accepted: a compaction before the resume writes
// the same ledger entry, so when it works and the resume after it does not, the next check is the next slot's.
//
// DEPLOY RECIPES (Deskbar task 30a1e404, spec docs/superpowers/specs/2026-11-29-deploy-recipes-design.md, "The seam
// with the round sessions"). A task with a LIVE recipe is left out: Deskbar reads the app's page and compares the commit
// itself (DeployRecipeWatch), so no check here touches it, and its session costs nothing while it waits. A task whose
// recipe Deskbar DROPPED (an hour of failures, or 24 hours with no match) comes back here, and with no deploy reported
// since it waits on a check even with no deploy question: its session handed the check over and stopped, so nobody
// else would ever look. Its slots count from the drop, not from an ask long gone, so the first check comes 15 minutes
// after it and a drop does not wake the session at once for a slot long due. SessionBriefing.DeployCheck tells that
// session what the recipe was and why Deskbar dropped it.
//
// A SLOT IS HELD, NOT SPENT, WHILE THE CHECK COULD ONLY WAIT UNREAD (C3 of the limit-resume fix, applied to the deploy
// check on 2026-11-29). At the cap on running task sessions, or while the task's session is stopped on a usage limit that
// has not reset, CommentWaker puts Deskbar's own messages in the session's inbox instead of resuming it. For a deploy
// check that inbox is read by nobody: the session waits on the user, nothing else resumes it, and once its waiter was
// retired every later slot found "only a lapsed inbox" and was skipped. Measured on 2026-11-29: two personalized-health
// tasks were checked at 13:50 and 13:51 with 8 to 15 sessions running against a cap of 5, both checks still sat unread in
// their inboxes an hour later, and the 14:20 and 14:21 slots were skipped. So those polls nudge nothing and mark no slot,
// as a busy session's do, and the slot is taken on the first poll under the cap (or after the limit's reset). The stalled
// ask has held itself back the same way since C3 (StalledTasks.Step's holdAsks).
//
// A PURE FUNCTION: the board, the busy sessions, GitHub's answers, the clock, when each task's last check went
// out and when one was last tried come in; the tasks to nudge now and the next tries go out. TaskService keeps the tries in
// memory only.
public static class DeployWaits
{
    /// <summary>The gaps between checks: the first after the ask, each next one after the last, the final one repeating.</summary>
    public static readonly IReadOnlyList<TimeSpan> Gaps =
        [TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), KeepWarm.RoundAfter, TimeSpan.FromHours(6), TimeSpan.FromDays(1)];

    /// <summary>How long after a check that did not reach its session another is tried for the same slot.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(2);

    /// <summary>When each task's last deploy check reached a session, from the wake ledger's entries.</summary>
    public static IReadOnlyDictionary<Guid, DateTimeOffset> CheckedAt(IEnumerable<WakeEntry> wakes) =>
        wakes.Where(w => w.Reason == WakeReason.DeployCheck && w.TaskId.HasValue)
            .GroupBy(w => w.TaskId.Value)
            .ToDictionary(g => g.Key, g => g.Max(w => w.At));

    /// <summary>
    /// The latest check slot of a question asked at <paramref name="askedAt"/> that is due by <paramref name="now"/>, or
    /// null before the first one.
    /// </summary>
    public static DateTimeOffset? LatestSlot(DateTimeOffset askedAt, DateTimeOffset now)
    {
        // The slots before the repeating gap, walked one by one (four of them), then the repeating gap by arithmetic, so
        // a question left for weeks costs no loop.
        var slot = askedAt;
        DateTimeOffset? latest = null;
        foreach (var gap in Gaps.Take(Gaps.Count - 1))
        {
            slot += gap;
            if (slot > now) return latest;
            latest = slot;
        }
        var last = Gaps[^1];
        var more = (now - slot).Ticks / last.Ticks;
        return slot + TimeSpan.FromTicks(last.Ticks * more);
    }

    /// <summary>
    /// Whether the task waits on the user for a deploy its session can check (see WHO IS WOKEN), regardless of whether a
    /// session is busy now. The app's CommentWaker asks again just before delivery, so a nudge that waited in its queue is
    /// dropped once the question was answered or the deploy reported.
    /// </summary>
    public static bool WaitsOnDeploy(TaskItem task, IReadOnlyDictionary<string, PullRequestArrival> pullRequests,
        Func<PullRequestLink, bool> selfChecked) =>
        task.IsOpen
        // A live recipe is Deskbar's own check (see DEPLOY RECIPES above); DeployNotices.WaitingOn leaves it out too.
        && !task.HasLiveRecipe
        && (AsksDeploy(task) || DeployRecipes.DroppedUnreported(task).HasValue)
        && task.Sessions.Any(s => s.IsLive)
        && DeployNotices.WaitingOn(task,
            // Its deploy pull requests too (task a193f19f, DeployNotices' A DEPLOY PULL REQUEST IS THE TASK'S TOO).
            DeployNotices.Recorded(task).Select(p => DeployNotices.RepositoryOf(p.Key)).Distinct().ToList(),
            pullRequests, selfChecked).Count > 0;

    // The task waits on the user with a deploy hand-over whose outcome its session has not said it cannot see. Never read
    // from the question's words (see ONLY A HAND-OVER above).
    static bool AsksDeploy(TaskItem task) => task.AwaitsDeploy && task.DeployUnknown.HasNoValue;

    /// <summary>
    /// When the task's check schedule starts: the drop of its recipe when one was dropped with no deploy reported since
    /// (see DEPLOY RECIPES above), otherwise when its question began to stand (RepliedTasks.AskedAt).
    /// </summary>
    public static DateTimeOffset ScheduleFrom(TaskItem task) =>
        DeployRecipes.DroppedUnreported(task).GetValueOrDefault(RepliedTasks.AskedAt(task));

    /// <param name="busy">Every session Claude Code lists busy now: a task with one of them is not woken this poll.</param>
    /// <param name="checkedAt">When each task's last check reached its session (<see cref="CheckedAt"/>).</param>
    /// <param name="tried">When a check was last sent off per task (the previous step's <see cref="DeployWaitStep.Tried"/>).</param>
    /// <param name="limitHeld">
    /// Sessions stopped on a usage limit that has not reset (ClaudeSessions.LimitHeldSessions): a task with a live one of
    /// them keeps its slot for after the reset (see A SLOT IS HELD). Left out, none is.
    /// </param>
    /// <param name="atCap">The cap on running task sessions is reached: no task is checked and no slot is spent this poll.</param>
    public static DeployWaitStep Step(TaskBoard board, IReadOnlySet<string> busy,
        IReadOnlyDictionary<string, PullRequestArrival> pullRequests, Func<PullRequestLink, bool> selfChecked,
        DateTimeOffset now, IReadOnlyDictionary<Guid, DateTimeOffset> checkedAt, ImmutableDictionary<Guid, DateTimeOffset> tried,
        IReadOnlySet<string>? limitHeld = null, bool atCap = false)
    {
        var held = limitHeld ?? new HashSet<string>();
        // A helper (Deskbar task 2cac9192) is never woken to check a deploy: Deskbar does not write into its session.
        var waiting = board.Tasks.Where(t => !t.IsHelper && WaitsOnDeploy(t, pullRequests, selfChecked)).ToArray();
        var due = waiting
            .Where(_ => !atCap)
            .Where(t => !t.Sessions.Any(s => s.IsLive && (busy.Contains(s.Id) || held.Contains(s.Id))))
            .Select(t => (Task: t, Slot: LatestSlot(ScheduleFrom(t), now)))
            .Where(x => x.Slot is { } slot
                && (!checkedAt.TryGetValue(x.Task.Id, out var reached) || slot > reached)
                && (!tried.TryGetValue(x.Task.Id, out var last) || slot > last || now - last >= RetryAfter))
            .Select(x => x.Task.Id)
            .ToArray();
        // Every OPEN task keeps its memory, waiting or not (review finding): a task drops out of WaitsOnDeploy for a poll
        // whenever its session leaves Claude Code's list (a stop-then-resume delivery of this very check, a VS Code reload,
        // a snooze), and forgetting its try then would send a check still on its way again once the session is back. A new question
        // on the same task gets new slots, all later than the old try, so the memory needs no reset; only closed or
        // deleted tasks are dropped, so the map does not grow.
        var keep = board.Tasks.Where(t => t.IsOpen).Select(t => t.Id).ToHashSet();
        var next = tried
            .RemoveRange(tried.Keys.Where(id => !keep.Contains(id)).ToArray())
            .SetItems(due.Select(id => KeyValuePair.Create(id, now)));
        return new DeployWaitStep(due, next);
    }
}

/// <summary>One poll's answer (DeployWaits.Step): the tasks whose session to wake now, and when a check was last sent off per task.</summary>
public sealed record DeployWaitStep(IReadOnlyList<Guid> Nudge, ImmutableDictionary<Guid, DateTimeOffset> Tried);
