using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHEN A PROJECT'S ASSISTANT IS WOKEN, pure (step 2 of the project assistant design, approved on 2026-12-16; plan
// docs/superpowers/plans/2026-12-16-project-assistants.md, decision 5 and its revisions). The user's cost rules: "it
// sleeps; it wakes only when one of its project's tasks starts needing the user (a question, a merge, a deploy) or he
// writes to it, with wakes batched; a fresh conversation each day; no timer, no Monitor, no loop". His own message goes
// another road (ManagerActions.Send); this decides the rest, on every sessions poll, for one project.
//
// WHAT WAKES IT: a WAKE KEY it has not seen. One key per thing that waits, by CONTENT so the same thing is never news twice:
//   * a task's question (merge and deploy asks are questions too): its id and a stable hash of the words
//     (ManagerWakes.RelayKey). A question set aside and restored, or a session asking the same words again after the
//     assistant's nudge, keeps its key and wakes nothing; a question that turns into a merge ask has new words and wakes.
//   * a task handed back (its session went quiet with nothing asked, TaskItem.HandedBack, the Inbox's "Went quiet"): its id
//     and when. Kept as a wake on the plan review's finding: without it a stalled session is never nudged by itself.
//   * a permission question pending on a task (PermissionDesk, given in by the app): its id.
//   * a stall the task inspector found for a task of the project (TaskInspection: Stuck, HeldWake, MergedUnfinished,
//     IssueClosedTaskOpen, routed with TaskInspection.Route): its Finding.Key. A stall is what the assistant nudges.
//   * slow, waiting or piled-up workflow runs in one of the project's repositories (RunHealth), which no task owns: the kind,
//     the repository and the day, so a queue stuck all afternoon is one report and the same trouble next week is news.
// Snoozed tasks wake nothing (the user put them aside on purpose), as with the manager's wakes.
//
// SEEDED SILENTLY: the first time a project is looked at (no AssistantWatch stored) every key it has is stored as seen and
// nothing wakes. So the first start of Deskbar with assistants, or a new project, does not start one Fable session per
// project for what was already waiting.
//
// BATCHED: a wake goes out at most once per MinGap per project. New keys inside the gap stay unseen (nothing is stored),
// so the next tick after the gap takes them all in one wake.
//
// PRUNED BY TASK, NOT BY KEY: a seen key goes only once its task is no longer open in the project (closed, deleted, moved
// away). Pruning keys that are merely absent now would make a question set aside and restored news again.
//
// THE WATCH LIVES APART FROM THE DAY'S RECORD (AppState.AssistantWatches), so a new day does not reset it: a question left
// waiting overnight does not start a fresh assistant at midnight.
public static class AssistantWakes
{
    /// <summary>The least time between two wakes of one project's assistant.</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(30);

    /// <summary>How many seen keys a watch keeps at most, newest last; a safety bound, pruning normally keeps it small.</summary>
    public const int SeenKept = 500;

    /// <summary>The inspector's kinds that are a stall of one task, which the assistant nudges (see the header).</summary>
    public static readonly IReadOnlySet<FindingKind> StallKinds =
        new HashSet<FindingKind> { FindingKind.Stuck, FindingKind.HeldWake, FindingKind.MergedUnfinished, FindingKind.IssueClosedTaskOpen };

    /// <summary>
    /// What one project's assistant should do this tick: nothing (perhaps with a watch to store: the seed, or keys pruned),
    /// or a wake with its message and the watch to store once it is delivered.
    /// </summary>
    /// <param name="watch">The project's watch as stored; null the first time (seeded silently).</param>
    /// <param name="scoped">The board limited to the project (TaskProjects.Scope).</param>
    /// <param name="permissions">The project's tasks with a permission question pending.</param>
    /// <param name="findings">The inspector's findings routed to this project (TaskInspection.Route).</param>
    /// <param name="duetChat">The id of the user's Claude Duet chat (AppState.DuetChatId); null while none is set.</param>
    public static AssistantWake Plan(AssistantWatch? watch, TaskBoard scoped, IReadOnlyCollection<Guid> permissions,
        IReadOnlyList<Finding> findings, DateTimeOffset now, string? duetChat = null)
    {
        // Pruning reads every open task of the project, snoozed ones included, so a snooze does not make its question news
        // again when it ends (review finding); only the waiting things leave snoozed tasks out.
        var open = scoped.Tasks.Where(t => t.IsOpen).ToDictionary(t => t.Id);
        var waiting = Waiting(open.Values.Where(t => !t.IsSnoozed), permissions, findings);
        var current = waiting.Select(w => w.Key).ToList();
        if (watch is null) return new AssistantWake.Nothing(new AssistantWatch(Bounded(current), null));

        var seen = watch.Seen.ToHashSet(StringComparer.Ordinal);
        // Pruned by task (see the header): a key stays while the task it is about is open in the project. A key with no
        // task (a run finding) is kept until the bound pushes it out.
        var kept = watch.Seen.Where(key => TaskOf(key).Map(open.ContainsKey).GetValueOrDefault(true)).ToList();
        var fresh = waiting.Where(w => !seen.Contains(w.Key)).ToList();
        var pruned = kept.Count == watch.Seen.Count ? Maybe<AssistantWatch>.None : watch with { Seen = kept };
        if (fresh.Count == 0) return new AssistantWake.Nothing(pruned);
        if (watch.LastWake is { } last && now - last < MinGap) return new AssistantWake.Nothing(pruned);
        return new AssistantWake.Wake(Message(fresh, duetChat), new AssistantWatch(Bounded(kept.Concat(fresh.Select(f => f.Key)).Distinct().ToList()), now));
    }

    /// <summary>Everything in the project that waits on the user or stalls, one entry per wake key (see the header).</summary>
    public static IReadOnlyList<Waiting> Waiting(IEnumerable<TaskItem> open, IReadOnlyCollection<Guid> permissions, IReadOnlyList<Finding> findings)
    {
        var tasks = open.ToList();
        var byId = tasks.ToDictionary(t => t.Id);
        return tasks.Where(t => t.Question.HasValue).Select(t => new Waiting(ManagerWakes.RelayKey(t), t.Id, WaitKind(t), t.Title))
            .Concat(tasks.Where(t => t.HandedBack.HasValue && t.Question.HasNoValue)
                // One key per task per day (review finding): a session the assistant nudged that goes quiet again the same
                // day is not news again, so nudge and hand-back cannot loop. The briefing tells it to list such a task for
                // the user instead of nudging twice.
                .Select(t => new Waiting($"{t.Id:N}:back:{DateOnly.FromDateTime(t.HandedBack.Value.LocalDateTime):yyyyMMdd}", t.Id, "went quiet, nothing asked", t.Title)))
            .Concat(tasks.Where(t => permissions.Contains(t.Id)).Select(t => new Waiting($"{t.Id:N}:permission", t.Id, "asks for a permission", t.Title)))
            .Concat(findings.Where(f => StallKinds.Contains(f.Kind) && f.TaskId.Map(byId.ContainsKey).GetValueOrDefault(false))
                .Select(f => new Waiting($"{f.TaskId.Value:N}:finding:{f.Kind}", f.TaskId.Value, f.Line, byId[f.TaskId.Value].Title)))
            .Concat(SlowRuns(findings))
            .DistinctBy(w => w.Key)
            .ToList();
    }

    // The run findings (RunHealth), which are about a repository and no task: one per kind, repository and day of the newest
    // evidence. The finding's own key already names the kind and the repository.
    static IEnumerable<Waiting> SlowRuns(IReadOnlyList<Finding> findings) =>
        findings.Where(f => TaskInspection.RunKinds.Contains(f.Kind) && f.Since.HasValue)
            .Select(f => new Waiting(RunKey(f), Maybe<Guid>.None, f.Line, ""));

    static string RunKey(Finding f) => $"{f.Key}:{f.Since.Map(at => DateOnly.FromDateTime(at.LocalDateTime).ToString("yyyyMMdd")).GetValueOrDefault("")}";

    /// <summary>
    /// The findings less the run findings another project's assistant was already woken for: a repository moves to another
    /// project when the balance of open tasks in it does (TaskInspection.RunRepos), and the same slow runs are not news there.
    /// </summary>
    public static IReadOnlyList<Finding> NotReportedBy(IEnumerable<AssistantWatch> others, IReadOnlyList<Finding> findings)
    {
        var seen = others.SelectMany(watch => watch.Seen).ToHashSet(StringComparer.Ordinal);
        return findings.Where(f => !TaskInspection.RunKinds.Contains(f.Kind) || !seen.Contains(RunKey(f))).ToList();
    }

    // What a question waits on him for, in the Inbox's words.
    static string WaitKind(TaskItem task) =>
        AskedPullRequests.AsksMerge(task) ? "asks you to merge"
        : task.QuestionIsDeploy ? "waits for a deploy"
        // Deskbar's alert (Deskbar task 91dbb922): the briefing's own line says what the assistant may do about it.
        : RecurringRuns.IsAlert(task.Question) || RecurringRuns.IsRepeatQuestion(task.Question) ? "a scheduled run did not start"
        : "asks a question";

    // The task a key is about: every key starts with the task's id in N format.
    static Maybe<Guid> TaskOf(string key) =>
        key.Length >= 32 && Guid.TryParseExact(key[..32], "N", out var id) ? id : Maybe<Guid>.None;

    static IReadOnlyList<string> Bounded(IReadOnlyList<string> keys) => keys.Count <= SeenKept ? keys : keys.Skip(keys.Count - SeenKept).ToList();

    /// <summary>How every assistant wake starts; the briefing names it.</summary>
    public const string Prefix = ManagerWakes.Prefix;

    // The wake's text: what is new, one line each with the task's short id, then what to do, which the briefing repeats.
    // The Duet address goes in every wake and never in the briefing (Deskbar-reports #174 and #175): a running assistant
    // keeps the briefing it started with, so an address there would outlive the user's change. An assistant from before
    // this holds a briefing that says to look the chat up by name, hence "never to a session picked by its title".
    static string Message(IReadOnlyList<Waiting> fresh, string? duetChat) =>
        $"{Prefix} New in your project since you last looked:\n"
        + string.Join("\n", fresh.Select(w => w.Task.Match(id => $"- {id.ToString()[..8]} \"{w.Title}\": {w.What}", () => $"- {w.What}")))
        + (fresh.Any(w => w.Task.HasNoValue) ? $"\n\n{TaskInspection.RunAdvice}" : "")
        + "\n\nRun task overview, then write the do-next list with task project-next - (short, ordered, the user's own steps). "
        + "Nudge a stalled session with task comment <id> -. "
        + (duetChat is null
            ? "Send nothing to the user's Claude Duet chat: they have set no address for it, and a session with Duet in its title is not it. "
            : $"Send the user's Claude Duet chat what needs them now, one message: SendMessage to {duetChat}, the address they set, never to a session picked by its title (the briefing says what to write). ")
        + "Say nothing else in your reply unless the user must decide something.";
}

/// <summary>
/// One project's wake memory (AssistantWakes; AppState.AssistantWatches): the wake keys already seen, and when the last
/// wake went out, for the batching gap. Null LastWake: no wake yet.
/// </summary>
public sealed record AssistantWatch(IReadOnlyList<string> Seen, DateTimeOffset? LastWake)
{
    // By the list's contents, so a watch loaded from state.json equals the one saved and an unchanged watch is not saved again.
    public bool Equals(AssistantWatch? other) => other is not null && LastWake == other.LastWake && Seen.SequenceEqual(other.Seen);
    public override int GetHashCode() => HashCode.Combine(Seen.Count, LastWake);
}

/// <summary>One thing that waits on the user or stalls: its wake key, its task (none for a run finding), what it waits for, and the task's title.</summary>
public sealed record Waiting(string Key, Maybe<Guid> Task, string What, string Title);

/// <summary>What AssistantWakes.Plan decided for one project this tick.</summary>
public abstract record AssistantWake
{
    /// <summary>No wake; <paramref name="Store"/> is a watch to save (the seed, or keys pruned), none to leave it as it is.</summary>
    public sealed record Nothing(Maybe<AssistantWatch> Store) : AssistantWake;

    /// <summary>Wake the assistant with <paramref name="Message"/>; store <paramref name="After"/> once it is delivered.</summary>
    public sealed record Wake(string Message, AssistantWatch After) : AssistantWake;
}
