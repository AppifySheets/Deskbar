using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// THE MEMORY INVESTIGATOR'S PIPE FORMS (Task 5 of docs/superpowers/plans for
// docs/superpowers/specs/2026-12-05-memory-investigator-design.md, sections 3, 4 and 6; Core's MemoryInvestigations,
// MemoryStops and MemoryInvestigator have the rules, the App's memory investigation actions the session and the stop).
// A sibling of RemoteControl.Usage.cs, and it borrows that file's rules rather than repeating them.
//
//   memory investigate [<note>]                   a trip by hand: the snapshot on a new task, and an investigator session on it
//   memory processes [--session <id>]             the snapshot taken now, as text (--session is accepted and ignored)
//   memory stop <pid> [--approved] --session <id> end a process tree the guard allows (MemoryStops.Check)
//   memory alert <text>|- --session <id>          the investigator's one alert, which wakes the manager to put it to the user
//   memory-investigator-model [<model>]           the investigator's model (sonnet until set)
//   memory-investigations-per-day [<n>]           the sessions a day's trips may start (4 until set, 0 for snapshots only)
//
// `memory stop` and `memory alert` are the two that act, so both check, in this order: the caller's folder (the client
// appends it last, ControlArguments.WithCallerFolder; only the memory investigator's own folder may send them, so a session
// that read its id off a task cannot pass for it, review risk 4 of the usage branch), then that the session is the open
// memory investigation's (UsageInvestigations over AppState.MemoryInvestigations, which keeps its records apart from the
// usage investigator's). `memory processes` only reads, so it asks for neither.
public sealed partial class RemoteControl
{
    // `memory investigate`: the App decides by the cooldown (an open investigation gets a line, never a second session),
    // answers at once with what it decided, and does the slow half off the pipe's thread, exactly as `usage investigate`.
    ControlReply MemoryInvestigateCommand(string[] note) =>
        WithSessions(c => c.MemoryInvestigate(string.Join(' ', note).Trim())
            .Match(said => Success(new { memory = said }), ControlReply.Fail));

    // `memory processes [--session <id>]`: the brief and the SessionStart line tell the investigator to pass --session to
    // every memory command, so it is taken off and ignored here (the snapshot is the same whoever asks); anything else after
    // it is a mistake and gets the usage line rather than being dropped.
    ControlReply MemoryProcessesCommand(string[] rest) =>
        SplitSession(rest) is (var extra, _) && extra.Length == 0
            ? WithSessions(c => c.MemoryProcesses().Match(text => Said(text), ControlReply.Fail))
            : ControlReply.Fail(ControlUsage.LineFor("memory"));

    // The two checks `memory stop` and `memory alert` share, in the order the session reads their refusals: the folder
    // (the last --from pair, taken off the end), then the words with --session taken out. Succeeds with those words and the
    // session id; the caller then decides what else it needs of them.
    Result<(string[] Words, string Session)> InvestigatorCall(string verb, string[] rest)
    {
        var (afterFrom, from) = SplitFrom(rest);
        if (!IsMemoryInvestigatorFolder(Folder(from)))
            return Result.Failure<(string[], string)>($"{verb} is only for Deskbar's memory investigator session, run from its own folder");
        var (words, session) = SplitSession(afterFrom);
        return string.IsNullOrWhiteSpace(session)
            ? Result.Failure<(string[], string)>(ControlUsage.LineFor("memory"))
            : (words, session.Trim());
    }

    // `memory stop <pid> [--approved] --session <id>` (spec section 4). The investigation must be open, alerted or not: the
    // investigator is resumed to carry out the user's answer after its one alert, and that answer is a stop with --approved.
    // Whether --approved is earned (the pid named in the latest question, the user replied since) is the stop guard's to
    // read from the task's thread, in the App; here the flag is only passed on with the pid and the session.
    ControlReply MemoryStopCommand(string[] rest)
    {
        if (tasks is not { } service) return ControlReply.Fail("Tasks are not available");
        return InvestigatorCall("memory stop", rest)
            .Bind(ParseStop)
            .Bind(stop => UsageInvestigations.OpenFrom(manager.State.MemoryInvestigations ?? [], service.Board, stop.Session, "memory stop")
                .Map(_ => stop))
            .Match(stop => WithSessions(c => c.MemoryStop(stop.Pid, stop.Approved, stop.Session)
                .Match(said => Success(new { memory = said }), ControlReply.Fail)), ControlReply.Fail);
    }

    // The words of `memory stop` once --session is off: one pid and, anywhere beside it, --approved; nothing else.
    static Result<(int Pid, bool Approved, string Session)> ParseStop((string[] Words, string Session) call) =>
        call.Words.Where(w => w != "--approved").ToArray() is [var pid]
        && int.TryParse(pid, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? (id, call.Words.Contains("--approved"), call.Session)
            : Result.Failure<(int, bool, string)>(ControlUsage.LineFor("memory"));

    // `memory alert <text>|- --session <id>` (spec section 6), `usage alert` over the memory records: accepted from the
    // session of an open investigation that has not alerted yet, marked as sent so a second is refused. Today's manager is
    // woken with ManagerWakes.MemoryAlert; with none, the task (which already carries the question, or the freed line) is
    // marked urgent instead so it stands out on the bar. Marked whichever way it went: the alert reached the user once.
    ControlReply MemoryAlertCommand(string[] rest)
    {
        if (tasks is not { } service) return ControlReply.Fail("Tasks are not available");
        return InvestigatorCall("memory alert", rest)
            .Ensure(call => call.Words.Length > 0 && string.Join(' ', call.Words).Trim().Length > 0, ControlUsage.LineFor("memory"))
            .Match(call => WithSessions(c =>
            {
                var text = string.Join(' ', call.Words).Trim();
                var past = manager.State.MemoryInvestigations ?? [];
                return UsageInvestigations.AlertFrom(past, service.Board, call.Session, "memory alert")
                    .Bind(investigation => service.Board.Tasks.TryFirst(t => t.Id == investigation.TaskId)
                        .ToResult("this investigation's task is gone")
                        .Map(task => (investigation, task)))
                    .Map(found =>
                    {
                        var told = c.ManagerAlert(ManagerWakes.MemoryAlert(text, found.task));
                        if (told.IsFailure) service.SetFlag(found.task.Id, TaskFlag.Urgent, true);
                        manager.SetMemoryInvestigations(
                            past.Select(p => p == found.investigation ? p with { Alerted = true } : p).ToList(), service.Now);
                        return told.IsSuccess
                            ? "Deskbar wakes the manager with your alert. Now stop."
                            : $"No manager to tell ({told.Error}), so your task is marked urgent for the user instead. Now stop.";
                    })
                    .Match(said => Success(new { memory = said }), ControlReply.Fail);
            }), ControlReply.Fail);
    }

    // The investigator's model (AppState.MemoryInvestigatorModel), read or set like usage-investigator-model.
    ControlReply MemoryInvestigatorModel(Maybe<string> model) =>
        model.Match(name => Reply(manager.SetMemoryInvestigatorModel(name), DescribeMemoryInvestigatorModel),
            () => Success(DescribeMemoryInvestigatorModel()));

    object DescribeMemoryInvestigatorModel() => new { memoryInvestigatorModel = manager.State.MemoryInvestigatorModelInEffect };

    // How many investigator sessions a local day's trips may start (AppState.MemoryInvestigationsPerDay), read or set like
    // usage-investigations-per-day; 0 is allowed here (every trip then gets its snapshot and no session).
    ControlReply MemoryInvestigationsPerDay(Maybe<string> perDay) =>
        perDay.Match(
            text => int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                ? Reply(manager.SetMemoryInvestigationsPerDay(n), DescribeMemoryInvestigationsPerDay)
                : ControlReply.Fail(ControlUsage.LineFor("memory-investigations-per-day")),
            () => Success(DescribeMemoryInvestigationsPerDay()));

    object DescribeMemoryInvestigationsPerDay() => new { memoryInvestigationsPerDay = manager.State.MemoryInvestigationsPerDayInEffect };
}
