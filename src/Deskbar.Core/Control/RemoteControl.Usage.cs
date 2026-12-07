using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// THE USAGE INVESTIGATOR'S PIPE FORMS (step 2 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, sections 4 to 6;
// Core's UsageInvestigations has the rules, the App's UsageInvestigationActions the session).
//
//   usage investigate [<note>]          a trip by hand: the digest on a new task, and an investigator session on it
//   usage alert <text>|- --session <id> the investigator's one alert, which wakes the manager to put it to the user
//   usage audit [previous|<from> <to>] [--explain]
//                                       where a window's points went (task 1fa9d1fd): the table on a task, and with
//                                       --explain a Haiku session that puts it to the user in words
//   usage-investigator-model [<model>]  the investigator's model (sonnet until set)
//   usage-investigations-per-day [<n>]  the sessions a day's trips may start (4 until set, 0 for digests only)
//
// The alarm that trips on its own is a later step of the design; until it exists, `usage investigate` is the trigger.
public sealed partial class RemoteControl
{
    // `usage investigate`: the App decides by the cooldown (an open investigation gets a line, never a second session),
    // answers at once with what it decided, and gathers the transcripts and starts the session off the pipe's thread.
    ControlReply UsageInvestigate(string[] note) =>
        WithSessions(c => c.UsageInvestigate(string.Join(' ', note).Trim())
            .Match(said => Success(new { usage = said }), ControlReply.Fail));

    // `usage audit [previous|<from> <to>] [--explain]` (docs/superpowers/specs/2026-12-07-usage-audit-design.md): the bar's
    // audit button by pipe. The App picks the range (UsageAudits.Parse), opens or finds the window's task, answers at once
    // with it, and reads the transcripts and writes the table off the pipe's thread, as `usage investigate` does. A
    // session that wants the table reads the task with `task show` a few seconds later.
    ControlReply UsageAuditCommand(string[] words) =>
        WithSessions(c => c.UsageAudit(words.Where(w => !w.Equals("--explain", StringComparison.OrdinalIgnoreCase)).ToList(),
                words.Any(w => w.Equals("--explain", StringComparison.OrdinalIgnoreCase)))
            .Match(said => Success(new { usage = said }), ControlReply.Fail));

    // `usage alert <text>|- --session <id>` (section 4, "Telling the manager"; Petre: "if abnormality is found by the
    // investigator, it should tell the manager to alert me"). Accepted only from the session of an open investigation that
    // has not alerted yet (UsageInvestigations.AlertFrom), and marked as sent so a second is refused. Today's manager is
    // woken with ManagerWakes.UsageAlert (the App delivers it at the next sessions poll, into its inbox while it is busy,
    // exempt from the event wakes' 30-minute gap). With no manager today nothing is started for it: the task, which
    // already carries the investigator's question, is marked urgent instead, so it stands out on the bar.
    //
    // The caller's folder is checked first (review of the branch, risk 4): the client appends it last
    // (ControlArguments.WithCallerFolder), and only the investigator's own folder may alert, so another session that read
    // an investigator's id from a task cannot pass for it. A copy with no investigator folder accepts no alert at all.
    ControlReply UsageAlert(string[] rest)
    {
        if (tasks is not { } service) return ControlReply.Fail("Tasks are not available");
        var (words, from) = SplitFrom(rest);
        if (!IsInvestigatorFolder(Folder(from)))
            return ControlReply.Fail("usage alert is only for Deskbar's usage investigator session, run from its own folder");
        var (args, session) = SplitSession(words);
        var text = string.Join(' ', args).Trim();
        if (string.IsNullOrWhiteSpace(session) || text.Length == 0) return ControlReply.Fail(ControlUsage.LineFor("usage"));
        return WithSessions(c => SendInvestigatorAlert(c, service, manager.State.UsageInvestigations ?? [],
                kept => manager.SetUsageInvestigations(kept, service.Now),
                task => ManagerWakes.UsageAlert(text, task), WakeReason.UsageAlert, "usage alert", session.Trim())
            .Match(said => Success(new { usage = said }), ControlReply.Fail));
    }

    // THE ONE ALERT PATH of both investigators (`usage alert`, `memory alert`): the open investigation of <session> that has
    // not alerted yet (UsageInvestigations.AlertFrom, its refusal words naming <verb>), its task, then today's manager woken
    // with the text <wake> builds from that task. With no manager the task is marked urgent instead. The record is marked
    // Alerted, through <save>, whichever way it went: the alert reached the user once, through the manager or the flag.
    // Each caller has already checked the folder and keeps its own record list, reply key and wake wording.
    Result<string> SendInvestigatorAlert(TaskSessionCommands c, TaskService service, IReadOnlyList<UsageInvestigation> past,
        Action<IReadOnlyList<UsageInvestigation>> save, Func<TaskItem, string> wake, WakeReason reason, string verb, string session) =>
        UsageInvestigations.AlertFrom(past, service.Board, session, verb)
            .Bind(investigation => service.Board.Tasks.TryFirst(t => t.Id == investigation.TaskId)
                .ToResult("this investigation's task is gone")
                .Map(task => (investigation, task)))
            .Map(found =>
            {
                var told = c.ManagerAlert(wake(found.task), reason);
                if (told.IsFailure) service.SetFlag(found.task.Id, TaskFlag.Urgent, true);
                save(past.Select(p => p == found.investigation ? p with { Alerted = true } : p).ToList());
                return told.IsSuccess
                    ? "Deskbar wakes the manager with your alert. Now stop."
                    : $"No manager to tell ({told.Error}), so your task is marked urgent for the user instead. Now stop.";
            });

    // `usage log [--since <span>] [--task <id>] [--kind <kind>]` (task 3206e543, UsageLog): the log's lines, oldest first,
    // in local time, as plain text rather than JSON, since it is read by eye and pasted into a task. The span is minutes,
    // hours or days (UsageEvents.Span); the task an id or a prefix of one (TaskBoard.Find), which may be a task since
    // deleted only by its full id; the kind one of UsageEvents.KindNames.
    ControlReply UsageLogCommand(string[] options)
    {
        if (usageEvents is null) return ControlReply.Fail("The usage log is not available in this copy of Deskbar");
        Result<(TimeSpan Since, Maybe<Guid> Task, Maybe<UsageEventKind> Kind)> Parse(string[] rest,
            (TimeSpan Since, Maybe<Guid> Task, Maybe<UsageEventKind> Kind) so) => rest switch
            {
                [] => Result.Success(so),
                ["--since", var span, .. var more] => UsageEvents.Span(span).Bind(since => Parse(more, so with { Since = since })),
                ["--task", var id, .. var more] => (Guid.TryParse(id, out var full) ? Result.Success(full)
                        : tasks is { } service ? service.Board.Find(id).Map(task => task.Id) : Result.Failure<Guid>($"No task {id}"))
                    .Bind(task => Parse(more, so with { Task = Maybe.From(task) })),
                ["--kind", var kind, .. var more] => UsageEvents.KindNamed(kind)
                    .ToResult($"--kind takes one of {string.Join(", ", UsageEvents.KindNames)}, not \"{kind}\".")
                    .Bind(known => Parse(more, so with { Kind = Maybe.From(known) })),
                _ => Result.Failure<(TimeSpan, Maybe<Guid>, Maybe<UsageEventKind>)>(ControlUsage.LineFor("usage")),
            };
        var now = DateTimeOffset.Now;
        return Parse(options, (UsageEvents.DefaultSince, Maybe<Guid>.None, Maybe<UsageEventKind>.None))
            .Map(asked => UsageEvents.Select(usageEvents(), now - asked.Since, asked.Task, asked.Kind))
            .Match(
                shown => Said(shown.Count == 0
                    ? "Nothing in the usage log for that span."
                    : string.Join("\n", shown.Select(entry => UsageEvents.Show(entry, now, TimeZoneInfo.Local)))),
                ControlReply.Fail);
    }

    // The investigator's model (AppState.UsageInvestigatorModel), read or set like claude-model.
    ControlReply UsageInvestigatorModel(Maybe<string> model) =>
        model.Match(name => Reply(manager.SetUsageInvestigatorModel(name), DescribeUsageInvestigatorModel),
            () => Success(DescribeUsageInvestigatorModel()));

    object DescribeUsageInvestigatorModel() => new { usageInvestigatorModel = manager.State.UsageInvestigatorModelInEffect };

    // How many investigator sessions a local day's trips may start (AppState.UsageInvestigationsPerDay), read or set like
    // claude-max-sessions; 0 is allowed here (every trip then gets its digest and no session).
    ControlReply UsageInvestigationsPerDay(Maybe<string> perDay) =>
        perDay.Match(
            text => int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                ? Reply(manager.SetUsageInvestigationsPerDay(n), DescribeUsageInvestigationsPerDay)
                : ControlReply.Fail(ControlUsage.LineFor("usage-investigations-per-day")),
            () => Success(DescribeUsageInvestigationsPerDay()));

    object DescribeUsageInvestigationsPerDay() => new { usageInvestigationsPerDay = manager.State.UsageInvestigationsPerDayInEffect };
}
