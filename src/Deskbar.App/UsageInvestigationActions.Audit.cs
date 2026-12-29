using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE USAGE AUDIT, THE APP'S HALF ([Deskbar task 1fa9d1fd], docs/superpowers/specs/2026-12-07-usage-audit-design.md).
// Core holds the rules: UsageAudits says which range an audit covers, which task it lands on and what the explainer is told;
// UsageAudit builds the report from the calls and the usage log. This half joins them to the board, the transcripts and the
// sessions, through the investigator's own pieces (Transcripts, OwnerOf, Labels' way of naming a session, the folder and the
// shim), which is why it is a part of UsageInvestigationActions and not a class of its own.
//
//   1. THE RANGE. The bar's audit button and a bare `usage audit` take the current five-hour window; "previous" the one before
//      (its reset named by the usage log's last reading before this window); two local times any range (UsageAudits.Parse).
//   2. THE TASK. A second audit of the same whole window, while its task is open, lands on that task (UsageAudits.SameWindowTask);
//      otherwise a new task in the "Deskbar" workspace, assigned to the user (the audit is theirs to read, nobody works on it),
//      titled after the range. Its record goes in state.json (AppState.UsageAudits), and the answer names the task at once.
//   3. THE TABLE. Off the UI thread, every transcript written since the range began is read, each call given the road that woke
//      its turn (UsageDigest.CallsOf over the wake ledger), and UsageAudit.Build counts them against the usage log's readings,
//      keep-warm pings and compactions. The markdown is written back on the UI thread as a Deskbar line on the task.
//   4. THE EXPLAINER, when asked (`--explain`, the button's "Explain the last audit"): a short Haiku session on the task, started
//      only once the table is on it, through ClaudeSessions.StartInvestigator in the investigator's folder. Its brief
//      (UsageAudits.ExplainerBrief) ends in a `task ask`, so the second InvestigationKeeper (`explainers`) stops it once the
//      question is up, exactly as an investigator is stopped. Its records live in AppState.UsageExplainers, apart from the
//      investigations, so an explainer never counts as the open investigation that would swallow a real trip.
//
// THREADS as in the other half: Audit runs on the UI thread (the pipe's requests and the bar's clicks run there), the
// transcripts are read on the task pool and the table brought back with ObserveOn.
public sealed partial class UsageInvestigationActions
{
    /// <summary>
    /// `usage audit [range] [--explain]` and the bar's audit button: the range picked (THE RANGE), the task found or added (THE
    /// TASK), and the answer at once naming it; the table follows a few seconds later, then the explainer when
    /// <paramref name="explain"/>. <paramref name="explain"/> with no range words explains the newest audit still on the board
    /// without a new table (the button's "Explain the last audit"); without one, it audits the current window first.
    /// <paramref name="open"/> opens the task's page (the bar's clicks); the pipe leaves the panel alone. Called on the UI thread.
    /// </summary>
    public Result<string> Audit(IReadOnlyList<string> words, bool explain, bool open = false)
    {
        var now = scheduler.Now;
        var past = UsageAudits.Kept(manager.State.UsageAudits ?? [], now);
        // "Explain the last audit": the newest audit's task, told to the explainer as it stands.
        if (explain && words.Count == 0 && UsageAudits.Newest(past, tasks.Board).Bind(Find) is { HasValue: true } last)
        {
            if (open) openTask(last.Value.Id);
            return Explained(last.Value)
                .Map(() => $"Task {Short(last.Value.Id)} \"{last.Value.Title}\" holds the last audit: Deskbar starts the usage explainer on {UsageAudits.ExplainerModel}, and it asks you on the task.");
        }
        var events = usageEvents();
        var current = UsageAudits.Current(manager.State.Usage?.FiveHour, now);
        return UsageAudits.Parse(words, current, () => UsageAudits.Previous(current, events, zone, manager.State.Usage?.FiveHour), now, zone)
            .Bind(range => AuditTask(range, past, now)
                .Tap(task =>
                {
                    manager.SetUsageAudits([.. past, new UsageAuditRecord(task.Id, range.From, range.To, now, range.WholeWindow)], now);
                    trace?.Invoke($"usage audit: {range.From:O} to {range.To:O} on task {task.Id}{(explain ? ", then explained" : "")}");
                    if (open) openTask(task.Id);
                    Tabled(task, range, events, explain);
                })
                .Map(task => $"Task {Short(task.Id)} \"{task.Title}\" holds the audit: Deskbar writes its table on it in a few seconds"
                    + (explain ? $", then starts the usage explainer on {UsageAudits.ExplainerModel}." : ".")));
    }

    // How long an explainer counts as at work for the one-at-a-time rule in Explained: a Haiku pass over a table and three
    // transcript tails takes a few minutes, so half an hour is generous and still lets a stuck one be retried.
    static readonly TimeSpan ExplainerRuns = TimeSpan.FromMinutes(30);

    Maybe<TaskItem> Find(Guid id) => tasks.Board.Tasks.TryFirst(t => t.Id == id);

    // THE TASK: the open one holding this window's audit already, or a new one in the Deskbar workspace, assigned to the user.
    Result<TaskItem> AuditTask(AuditRange range, IReadOnlyList<UsageAuditRecord> past, DateTimeOffset now) =>
        UsageAudits.SameWindowTask(past, tasks.Board, range).Bind(Find).Match(
            task => Result.Success(task),
            () => tasks.AddNote(UsageAudits.Title(range, now, zone), manager.State.Workspaces
                    .TryFirst(w => string.Equals(w.Name, WorkspaceName, StringComparison.OrdinalIgnoreCase))
                    .Map(w => w.Id))
                .Check(task => tasks.Assign(task.Id, Assignee.Me)));

    // THE TABLE off the UI thread, written on the task back on it, then the explainer when one was asked for. Everything that
    // reads the board, the state or the ledger is taken here, on the UI thread, before the work leaves it.
    void Tabled(TaskItem task, AuditRange range, IReadOnlyList<UsageEvent> events, bool explain)
    {
        var who = SessionsByTask();
        var entries = wakeEntries();
        var title = UsageAudits.Title(range, scheduler.Now, zone);
        running.Add(Observable.Start(() => Report(range, events, who, entries, title), TaskPoolScheduler.Default)
            .ObserveOn(scheduler)
            .Catch((Exception e) => Observable.Return(Result.Failure<string>(e.Message)))
            .Subscribe(table =>
            {
                var written = table.Match(
                    markdown => tasks.Note(task.Id, markdown).TapError(e => trace?.Invoke($"usage audit: table not written on {task.Id}: {e}")),
                    error => tasks.Note(task.Id, $"Deskbar could not build the usage audit: {error}"));
                // No table, nothing to explain: the explainer would only read the failure back.
                if (explain && table.IsSuccess && written.IsSuccess) Explained(Find(task.Id).GetValueOrDefault(task));
            }));
    }

    // Who each session is, with its task: the investigator's labels (a task's short id and title, "manager") plus the task's id,
    // which the audit needs to match a keep-warm ping or a compaction (logged by task) to that task's calls.
    IReadOnlyDictionary<string, (string Label, Maybe<Guid> TaskId)> SessionsByTask()
    {
        var byTask = tasks.Board.Tasks
            .SelectMany(t => t.Sessions.Select(s => (s.Id, Label: $"{Short(t.Id)} \"{t.Title}\"", TaskId: Maybe.From(t.Id))))
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (g.Last().Label, g.Last().TaskId), StringComparer.OrdinalIgnoreCase);
        if (manager.State.Manager is { } record) byTask[record.SessionId] = (UsageAudit.ManagerLabel, Maybe<Guid>.None);
        // Each project's assistant (step 2 of the project assistant design) counts as the manager did.
        (manager.State.Assistants ?? new Dictionary<Guid, Core.Tasks.ManagerRecord>()).Values.ToList()
            .ForEach(record => byTask[record.SessionId] = (UsageAudit.ManagerLabel, Maybe<Guid>.None));
        return byTask;
    }

    // The audit's markdown (UsageAudit.Markdown) from every transcript written since the range began. Off the UI thread.
    Result<string> Report(AuditRange range, IReadOnlyList<UsageEvent> events, IReadOnlyDictionary<string, (string Label, Maybe<Guid> TaskId)> who,
        IReadOnlyList<WakeEntry> entries, string title) =>
        Result.Success(UsageAudit.Markdown(Audited(range, events, who, entries), title, zone));

    // The audit's report itself. The investigator's gather calls it too, with read: the transcripts its digest already
    // read, so they are read once, and rate: its trip's, so both comments and the alarm count points alike (reports #159
    // and #201). Off the UI thread.
    AuditReport Audited(AuditRange range, IReadOnlyList<UsageEvent> events, IReadOnlyDictionary<string, (string Label, Maybe<Guid> TaskId)> who,
        IReadOnlyList<WakeEntry> entries,
        IReadOnlyList<(string SessionId, string Project, string Path, IReadOnlyList<string> Lines)>? read = null,
        ReckoningRate? rate = null)
    {
        read ??= Transcripts(range.From);
        var calls = UsageDigest.Once(read.SelectMany(t => UsageDigest.CallsOf(t.SessionId, t.Lines, entries, range.From)));
        var auditSessions = AuditSessions(read, calls, who);
        // Before the ledger's first entry a turn's road is not known, so a "typed" call there is "unknown" (UsageAudit.Counted).
        var ledgerFrom = entries.Count == 0 ? Maybe<DateTimeOffset>.None : Maybe.From(entries.Min(e => e.At));
        var input = new AuditInput(range.From, range.To, range.WholeWindow, auditSessions, calls, events, ledgerFrom,
            // The compactions the transcripts record: the usage log only has those run before a resume (report #188).
            read.SelectMany(t => ClaudeUsage.CompactionsOf(t.Lines).Select(boundary => (t.SessionId, boundary))).ToList(), rate);
        return UsageAudit.Build(input);
    }

    // The sessions that made these calls, each with its task: what a usage-log line (logged by task) is matched to a session
    // by. The digest names its keep-warm pings with the same list (UsageAudit.WithKeepWarm).
    static IReadOnlyList<AuditSession> AuditSessions(IReadOnlyList<(string SessionId, string Project, string Path, IReadOnlyList<string> Lines)> read,
        IReadOnlyList<DigestCall> calls, IReadOnlyDictionary<string, (string Label, Maybe<Guid> TaskId)> who)
    {
        var spending = calls.Select(c => c.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return read.Where(t => spending.Contains(t.SessionId))
            .Select(t => who.TryGetValue(t.SessionId, out var known)
                ? new AuditSession(t.SessionId, known.Label, known.TaskId, t.Path)
                : new AuditSession(t.SessionId, $"no task, {t.Project}", Maybe<Guid>.None, t.Path))
            .ToList();
    }

    // THE EXPLAINER on a task holding an audit: its record, then its session, through the investigator's folder and allow list
    // on Haiku. A start that fails says so on the task; there is no retry, the button is the retry.
    Result Explained(TaskItem task)
    {
        if (!manager.State.ClaudeTasksInEffect)
            return tasks.Note(task.Id, "No usage explainer starts: Claude sessions are off in Deskbar's settings.")
                .Bind(() => Result.Failure("Claude sessions are off, so no usage explainer starts."));
        var now = scheduler.Now;
        // One explainer per task at a time (review of the branch: two clicks started two Haiku sessions, and the keeper then
        // wrote the newer id on both records). One counts as running from its start until the keeper stops it, its start
        // fails, or ExplainerRuns passes (an explainer that ended by marking its task done is never "stopped").
        if ((manager.State.UsageExplainers ?? []).Any(p => p.TaskId == task.Id && p.Started && !p.StartFailed && !p.Stopped
                && p.StartedAt is { } started && now - started < ExplainerRuns))
            return Result.Failure($"The usage explainer is already at work on task {Short(task.Id)}: its question comes on the task.");
        var arguments = Result.Try(() => Directory.CreateDirectory(folder))
            .Map(_ => UsageInvestigator.StartArguments(UsageAudits.ExplainerModel, shim, projectsDir, folder,
                UsageAudits.ExplainerBrief(task, shim)));
        if (arguments.IsFailure)
            return tasks.Note(task.Id, $"The usage explainer did not start: its folder {folder} could not be made: {arguments.Error}")
                .Bind(() => Result.Failure(arguments.Error));
        manager.SetUsageExplainers(
            [.. UsageInvestigations.Kept(manager.State.UsageExplainers ?? [], now), new UsageInvestigation(task.Id, UsageAudits.ExplainerSignal, now) { Started = true, StartedAt = now }],
            now);
        running.Add(Observable.Defer(() => sessions.StartInvestigator(task, folder, arguments.Value).ToObservable(scheduler))
            .Catch((Exception e) => Observable.Return(Result.Failure<string>(e.Message)))
            .Subscribe(found => found.Match(
                sessionId =>
                {
                    trace?.Invoke($"usage explainer: session {sessionId} started on {task.Id}");
                    explainers.Update(task.Id, record => record with { SessionId = sessionId });
                },
                error =>
                {
                    trace?.Invoke($"usage explainer: not started on {task.Id}: {error}");
                    // A late listing or a question at its start did start (see Failed in the other half): its line as it is.
                    tasks.Note(task.Id, LateListing.Says(error) || WaitingAtStart.Says(error) ? error : $"The usage explainer did not start: {error}");
                    if (!LateListing.Says(error) && !WaitingAtStart.Says(error)) explainers.Update(task.Id, record => record with { StartFailed = true });
                })));
        return Result.Success();
    }
}
