using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// SNOOZING A PROJECT, WITH ALL ITS TASKS (Deskbar task c6dc34b6, Petre: "make orgs snoozable, along with all their tasks.
// i'd hide eurocredit, gepha on the weekends"). An "org" is a project (TaskProjects): a name over a set of the bar's
// workspaces. Snoozing one puts every open task filed under those workspaces to sleep until the same time, so the org
// leaves the bar, the Inbox, the chimes, the stall watch and its assistant's wakes, exactly as if each task had been
// snoozed by hand. Every one of those already reads TaskItem.IsSnoozed, so writing the snooze onto the tasks keeps all of
// them right with no second rule to forget.
//
// TWO WAYS TO SLEEP, kept per project in AppState.ProjectSnoozes (a ProjectSnooze):
//   * once, until a time (the task presets: 1 hour, 3 hours, tomorrow 09:00, Monday 09:00; or a time on the pipe);
//   * EVERY WEEKEND, a switch: from Saturday 00:00 to Monday 09:00 (TaskSnooze.MorningHour), on the local clock, by
//     itself, every week. "Wake now" during a weekend wakes the org for the rest of that weekend only (Skip).
// When both apply, the later end wins.
//
// HOW IT REACHES THE TASKS: the app's 30-second snooze sweep (and every change made here) runs Sweep, which tells the board
// which projects sleep until when (ProjectSleep) and which woke (Wakes). TaskBoard.SnoozeProject writes the snooze with
// TaskItem.SleepsWithProject set, which is what keeps a task asleep when its session asks or finishes (Petre chose "Stays
// hidden until the org wakes"; a task snoozed on its own comes back at once). The first sweep of a sleep takes every open
// task; later sweeps only take tasks CREATED since the last sweep that took one (a new task filed into a sleeping org joins
// it), so a task Petre wakes by hand while its org sleeps stays awake, a new one included. The mark (AppliedAt) moves only
// when a sweep took a task, so a quiet sleep writes nothing to state.json every 30 seconds. The sleep ends by the tasks' own time (TaskBoard.WakeDue) or by Wake.
public static class ProjectSnoozes
{
    /// <summary>
    /// When the weekend sleep that covers <paramref name="now"/> (local) ends: Monday at TaskSnooze.MorningHour when
    /// <paramref name="now"/> falls between Saturday 00:00 and that Monday morning, none otherwise.
    /// </summary>
    public static Maybe<DateTimeOffset> WeekendEnd(DateTimeOffset now, Func<DateTime, TimeSpan> offsetAt)
    {
        // Days from now's date to the Monday that ends the weekend: Saturday 2, Sunday 1, Monday 0, other days none.
        var days = now.DayOfWeek switch { DayOfWeek.Saturday => 2, DayOfWeek.Sunday => 1, DayOfWeek.Monday => 0, _ => -1 };
        if (days < 0) return Maybe<DateTimeOffset>.None;
        var wall = DateTime.SpecifyKind(now.Date.AddDays(days).AddHours(TaskSnooze.MorningHour), DateTimeKind.Unspecified);
        var end = new DateTimeOffset(wall, offsetAt(wall));
        return end > now ? end : Maybe<DateTimeOffset>.None;
    }

    /// <summary>
    /// Until when the project sleeps at <paramref name="now"/>, none while it is awake: the later of its once-only time
    /// (when still ahead) and, with the weekend switch on, the end of the weekend now falls in (unless woken for it).
    /// </summary>
    public static Maybe<DateTimeOffset> SleepsUntil(ProjectSnooze snooze, DateTimeOffset now, Func<DateTime, TimeSpan> offsetAt)
    {
        var once = snooze.Until is { } until && until > now ? until : (DateTimeOffset?)null;
        var weekend = snooze.Weekends && WeekendEnd(now, offsetAt) is { HasValue: true, Value: var end } && end != snooze.Skip ? end : (DateTimeOffset?)null;
        var later = new[] { once, weekend }.Where(t => t.HasValue).Select(t => t!.Value).ToArray();
        return later.Length == 0 ? Maybe<DateTimeOffset>.None : later.Max();
    }

    /// <summary>The project snoozed once until <paramref name="until"/>; a weekend it was woken for stays woken.</summary>
    public static ProjectSnooze Snoozed(ProjectSnooze snooze, DateTimeOffset until) => snooze with { Until = until };

    /// <summary>
    /// The project woken now: its once-only time cleared and, when a weekend sleep covers <paramref name="now"/>, that
    /// weekend skipped (the switch stays on, so next Saturday it sleeps again).
    /// </summary>
    public static ProjectSnooze Woken(ProjectSnooze snooze, DateTimeOffset now, Func<DateTime, TimeSpan> offsetAt) =>
        // Only with the switch on: a weekend skipped while it was off would keep it awake if the switch went on later that weekend.
        snooze with { Until = null, Skip = snooze.Weekends ? WeekendEnd(now, offsetAt).Map(e => (DateTimeOffset?)e).GetValueOrDefault(snooze.Skip) : snooze.Skip };

    /// <summary>
    /// One sweep over every project: which sleep, until when and from which creation time on (<see cref="ProjectSleep"/>),
    /// which woke, and the snoozes as they are to be saved (applied marks updated, times that ran out cleared, projects
    /// that are gone dropped). Pure: the caller applies the sleeps and wakes to the board and saves the map.
    /// </summary>
    public static ProjectSweep Sweep(IReadOnlyList<TaskProject> projects, IReadOnlyDictionary<Guid, ProjectSnooze> snoozes,
        Func<ProjectSleep, bool> takesAny, DateTimeOffset now, Func<DateTime, TimeSpan> offsetAt)
    {
        var steps = projects.Where(p => snoozes.ContainsKey(p.Id)).Select(p =>
        {
            var snooze = snoozes[p.Id];
            var sleeps = SleepsUntil(snooze, now, offsetAt);
            // Asleep: the first sweep of this sleep (or of a new end time) takes every open task, later ones only tasks
            // created since it was applied (see the header).
            var sleep = sleeps.HasValue
                ? new ProjectSleep(p.Id, p.Workspaces, sleeps.Value, snooze.AppliedUntil == sleeps.Value && snooze.AppliedAt is { } at ? at : DateTimeOffset.MinValue)
                : null;
            var kept = (sleeps.HasValue
                    ? snooze.AppliedUntil == sleeps.Value && !takesAny(sleep!) ? snooze : snooze with { AppliedUntil = sleeps.Value, AppliedAt = now }
                    : snooze with { AppliedUntil = null, AppliedAt = null })
                // Times that ran out mean nothing any more; dropping them keeps state.json small and the map comparable.
                with
                {
                    Until = snooze.Until is { } u && u > now ? u : null,
                    Skip = snooze.Skip is { } s && s > now ? s : null,
                };
            // Awake now with tasks that slept with it: they wake (after a timeout they are awake already and this is a no-op).
            var woke = !sleeps.HasValue && snooze.AppliedUntil.HasValue;
            return (p.Id, Kept: kept, Sleep: sleep, Woke: woke);
        }).ToArray();
        return new ProjectSweep(
            steps.Where(s => !s.Kept.IsEmpty).ToDictionary(s => s.Id, s => s.Kept),
            steps.Where(s => s.Sleep is not null).Select(s => s.Sleep!).ToArray(),
            steps.Where(s => s.Woke).Select(s => s.Id).ToArray());
    }

    /// <summary>
    /// How a sleeping project's quiet line says when it wakes and why: "snoozed until Mon 09:00", with ", every weekend"
    /// while the switch is on.
    /// </summary>
    public static string SleepText(ProjectSnooze snooze, DateTimeOffset until, DateTimeOffset now) =>
        $"snoozed {TaskSnooze.UntilText(until, now)}{(snooze.Weekends ? ", every weekend" : "")}";

    /// <summary>
    /// A time typed on the pipe for `project snooze`: the task presets' words (1h, 3h, tomorrow, monday) or anything
    /// TaskSnooze.Parse reads.
    /// </summary>
    public static Result<DateTimeOffset> Parse(string text, DateTimeOffset now, Func<DateTime, TimeSpan> offsetAt) =>
        text.Trim().ToLowerInvariant() switch
        {
            "1h" or "hour" => TaskSnooze.Until(SnoozeChoice.Hour, now, offsetAt),
            "3h" => TaskSnooze.Until(SnoozeChoice.ThreeHours, now, offsetAt),
            "tomorrow" => TaskSnooze.Until(SnoozeChoice.Tomorrow, now, offsetAt),
            "monday" => TaskSnooze.Until(SnoozeChoice.Monday, now, offsetAt),
            _ => TaskSnooze.Parse(text, now, offsetAt),
        };

    /// <summary>The weekend switch's words in a menu, with the hours it covers.</summary>
    public static string WeekendsLabel => string.Create(CultureInfo.InvariantCulture, $"Every weekend (Sat 00:00 to Mon {TaskSnooze.MorningHour:00}:00)");
}

/// <summary>
/// A project's snooze as kept in AppState.ProjectSnoozes (ProjectSnoozes.cs): its once-only end (<see cref="Until"/>), the
/// weekend switch, the weekend end it was woken for (<see cref="Skip"/>), and what the sweep last applied to its tasks: the
/// end time and when (<see cref="AppliedUntil"/>, <see cref="AppliedAt"/>). Plain nullable times, as AppState stores them.
/// </summary>
public sealed record ProjectSnooze(DateTimeOffset? Until = null, bool Weekends = false, DateTimeOffset? Skip = null,
    DateTimeOffset? AppliedUntil = null, DateTimeOffset? AppliedAt = null)
{
    /// <summary>Nothing worth keeping: no time ahead, no switch, nothing applied.</summary>
    public bool IsEmpty => Until is null && !Weekends && Skip is null && AppliedUntil is null;
}

/// <summary>
/// One sleeping project for the board (TaskBoard.SnoozeProject): its id, its workspaces, until when, and the creation time
/// a task must be after to be taken (DateTimeOffset.MinValue: every open task).
/// </summary>
public sealed record ProjectSleep(Guid Project, IReadOnlyList<Guid> Workspaces, DateTimeOffset Until, DateTimeOffset CreatedAfter);

/// <summary>What one sweep found (ProjectSnoozes.Sweep): the snoozes to save, the sleeps and the projects that woke.</summary>
public sealed record ProjectSweep(IReadOnlyDictionary<Guid, ProjectSnooze> Snoozes, IReadOnlyList<ProjectSleep> Sleeps, IReadOnlyList<Guid> Wakes);

/// <summary>
/// The one path that changes a project's snooze and brings its tasks along (Deskbar task c6dc34b6): the Inbox's Snooze
/// menu, the pipe's `project snooze` and the app's 30-second sweep all come here, so the saved snooze and the board never
/// disagree for longer than one call. <c>now</c> is local time, as TaskSnooze reads it.
/// </summary>
public static class ProjectSnoozing
{
    /// <summary>The sweep: every project's sleep and wake put on the board, the snoozes saved.</summary>
    public static void Sweep(WorkspaceManager manager, TaskService tasks, DateTimeOffset now, Func<DateTime, TimeSpan> offsetAt)
    {
        // First the tasks still marked with a project id that is gone (an upgrade from Settings' list, a group made
        // again), so the sweep below sees them as asleep with their project (TaskBoard.RemarkProjectSleepers).
        tasks.RemarkProjectSleepers(manager.State.Projects);
        var sweep = ProjectSnoozes.Sweep(manager.State.Projects, manager.State.ProjectSnoozes ?? new Dictionary<Guid, ProjectSnooze>(),
            sleep => tasks.Board.Takes(sleep).Count > 0, now, offsetAt);
        tasks.SleepProjects(sweep.Sleeps, sweep.Wakes);
        manager.SaveProjectSnoozes(sweep.Snoozes);
    }

    /// <summary>
    /// The project named (or by id) with its snooze changed by <paramref name="change"/>, then swept at once so its tasks
    /// sleep or wake now rather than at the next sweep. Fails when there is no such project.
    /// </summary>
    public static Result<TaskProject> Change(WorkspaceManager manager, TaskService tasks, string nameOrId,
        Func<ProjectSnooze, ProjectSnooze> change, DateTimeOffset now, Func<DateTime, TimeSpan> offsetAt) =>
        TaskProjects.Named(manager.State.Projects, nameOrId).ToResult($"There is no project named '{nameOrId}'. `project list` lists them.")
            .Tap(project =>
            {
                var snoozes = new Dictionary<Guid, ProjectSnooze>(manager.State.ProjectSnoozes ?? new Dictionary<Guid, ProjectSnooze>());
                snoozes[project.Id] = change(snoozes.GetValueOrDefault(project.Id) ?? new ProjectSnooze());
                manager.SaveProjectSnoozes(snoozes);
                Sweep(manager, tasks, now, offsetAt);
            });

    /// <summary>Until when the project sleeps now, none while it is awake.</summary>
    public static Maybe<DateTimeOffset> SleepsUntil(WorkspaceManager manager, Guid project, DateTimeOffset now, Func<DateTime, TimeSpan> offsetAt) =>
        manager.State.ProjectSnoozes?.GetValueOrDefault(project) is { } snooze ? ProjectSnoozes.SleepsUntil(snooze, now, offsetAt) : Maybe<DateTimeOffset>.None;
}
