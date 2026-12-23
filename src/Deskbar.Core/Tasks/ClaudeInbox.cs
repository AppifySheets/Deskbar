using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE CLAUDE INBOX, ITS CLOCK (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md,
// "The flow" steps 6-9 and "Rules"; plan docs/superpowers/plans/2026-12-10-pr-comment-inbox.md, Task 3). The rules live in
// InboxRules, the gh calls in GitHubCli (Deskbar.Windows, handed in here as delegates), the memory on the board through
// TaskService.TakeThread. This class decides WHEN to ask GitHub and walks each thread through the take.
//
// ONCE A MINUTE it asks GitHub for the open issues and pull requests assigned to this login with the label `claude` (one
// call), and for each repository in the team intake setting, for its labelled issues with no assignee (one call each).
// A source that fails is skipped this tick. Every thread then goes through InboxRules.Decide:
//   - Skip: left alone on this PC, or its task is closed and nothing moved since. No call.
//   - Wake: an open task holds it on the receiving side. Its session is nudged, at most once per arrival (below), after
//     the same person gate as a take (one events call per arrival: a bot assigning the login wakes nothing).
//   - Take: no task holds it. The take below.
//   - TakeAgain: the task that held it is closed and the thread moved since. Only a candidate: updated_at moves on
//     anything (a bot's comment, a label, others talking review, a new commit), so the take below goes ahead only when
//     the look before posting shows a NEW QUESTION, a trusted comment from the other side written after the close
//     (InboxRules.AskedSince: another login, or this login with the asker marker; never a bot, never a claim). Without
//     one the thread is remembered as refused at its updated_at, nothing is posted, and it costs no call until it moves
//     again. With one, the new task's comment watch starts from the close (TakeThread's `since`), so its first look tells
//     the new session that question; Since = now would have put the question before the watch's start and lost it.
// So a quiet tick costs 1 call plus one per intake repository, and a thread costs calls only on the tick it is taken
// (or, refused, once per move).
//
// KNOWN TRADE-OFF: any trusted comment from another login after a close ("thanks", "LGTM") counts as a new question and
// takes the thread again; the rules cannot tell a question from a courtesy (InboxRules.Asks).
//
// THE TAKE, one thread after another (Concat), all in one tick:
//   1. The gate. An assigned thread needs a PERSON to have assigned it (assignedBy, one events call; a bot's or no
//      assignment refuses it). An intake thread needs its author to be one of the repository's people (OWNER, MEMBER or
//      COLLABORATOR, spec "Rules", "Who can hand work to a Claude"; no call). A refusal is remembered with the thread's
//      updated_at, so a thread that sits refused costs no events call every minute; a new assignment moves updated_at and
//      is checked again.
//   2. A look at the thread's comments BEFORE posting: a thread that already carries another PC's earliest claim is left
//      alone with no post (spec step 6: "every inbox skips a thread that carries a claim from another PC"; since Deskbar
//      task 443a40f4 another LOGIN's claim counts only on an intake issue, so every assignee of an assigned thread takes
//      it, see Contested), and a claim of
//      this PC's own (posted on an earlier tick whose look lagged, or before a restart) is found by its machine id and is
//      never posted a second time.
//      For a TakeAgain this look is also where the new question is looked for (above).
//      ON THE MAIN PC (`mainSince`, Deskbar task ee1dd4d3) a claim another machine wrote under this login before this PC
//      became main is no rival: only the main PC claims, so it is left over from before the person picked one. Such a
//      thread is taken over when something was asked on it after that claim and after the other PC's session's last word
//      (InboxRules.LeftOverSince; the TakeAgain rule, with that time for the close), and its new task's comment watch
//      starts from there; otherwise it is refused at its updated_at. The threads this PC lost before it
//      was main (`leftAlone`) are looked at again the same way.
//   3. An intake issue is assigned to this login (assignSelf; one this login cannot be assigned to is remembered as
//      refused at its updated_at, so a 403 is not asked again every minute), then the claim is posted
//      (InboxRules.ClaimBody), then the thread is looked at again and the earliest claim decides (InboxRules.EarliestClaim,
//      lowest comment id, of the trusted claims and those under this very login: two PCs on one login whose private org
//      membership reads as CONTRIBUTOR must still see each other's claims, or both would take):
//      - this PC's: TakeThread makes the task, and start(task, folder) starts its capped session when the placement found
//        a local clone (no clone: the task is the person's and nothing starts, spec step 9);
//      - another PC's, lower than this PC's claim: this PC lost. It deletes its own claim, takes its intake assignment
//        back (unassignSelf), and leaves the thread for good (leaveAlone, which Task 4 keeps on AppState so it survives a
//        restart; leftAlone reads it back for Decide);
//      - this PC's claim not to be seen yet (GitHub's list lagged behind the post, or the look failed): nothing is taken
//        and nothing withdrawn; the next tick looks again, and the claim posted is remembered (and found by machine id
//        after a restart), so that tick never posts a second one.
//
// WHEN A HELD THREAD WAKES ITS TASK (spec step 7, deviation from the brief's "once per updated_at", reasoned here): a
// thread wakes the task that holds it when it ARRIVES in the inbox, that is when it is in a source's good answer and was
// in none of the last good answers. Not on every updated_at: a comment moves updated_at, and the comment watch
// (IssueWatchPoll) already delivers that comment to the same task, so an inbox wake per updated_at would wake the session
// twice per comment, the second time to say "assigned to your Claude" about a thread it is already working on. The claim
// this PC posts moves updated_at too, and would wake the task it was just made for on the next tick. A thread unassigned
// and assigned again leaves the inbox and comes back, which is the new assignment that deserves a wake. The memory is
// in this object only, so the first good answer of a run PRIMES it and wakes nothing (see Sorted): otherwise every
// restart would wake each held, still-assigned thread, starting sessions even for Done tasks. A source that fails keeps
// its last good keys, so an offline minute does not make every held thread arrive again.
//
// STATE LOST ON A RESTART (selfAssigned, claimed) makes two rare paths imperfect, which is acceptable because both are
// self-healing or cosmetic: an intake take settled after a restart no longer knows it self-assigned, so the task names
// this login as the assigner; and a restart between the post and the look can leave this PC's invisible claim undeleted
// when it later loses (the winner's claim decides either way, so the leftover only shows on GitHub). A TakeAgain after a
// close reuses this PC's earlier claim on the thread (found by machine id): no new claim is posted.
// The wake carries no comment text (plan ledger, ruling 3): no look per wake, and the comment watch delivers the text.
//
// START'S CLAIM (task issue spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button" step 4). A task made
// by the Start a Deskbar task button on a thread the inbox could hand to another PC carries TaskItem.Unclaimed, and the
// ticks leave its thread alone (InboxRules.Decide). Pressing Start on it runs ClaimForStart: the same claim steps as a take
// (Claiming, shared, so the two can never drift), with the person's press in place of the gate, and nothing made, taken
// or started on a win. Start (ClaudeTaskActions in the app) clears the mark and starts the task itself.
//
// Threads: `scheduler` is where the board is read, this object's memory kept, TaskService told and the delegates the
// app hands in called (the UI thread in the app, a TestScheduler in the tests); `background` is where the gh calls start
// (the thread pool unless a test says otherwise). A tick is skipped while the last one is still out (`looking`), so a
// slow gh never piles calls up, and while `enabled` is false (sessions do not keep tasks at all).
public sealed class ClaudeInbox : IDisposable
{
    /// <summary>How often the inbox asks GitHub for the threads assigned to this login and the team intakes.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    // The key of the inbox query among the sources; an intake source is keyed by its lower-case "owner/repo", which has a
    // slash, so the two never collide.
    const string AssignedSource = "assigned";

    readonly TaskService tasks;
    readonly Func<Task<Result<IReadOnlyList<InboxThread>>>> assigned;
    readonly Func<string, string, Task<Result<IReadOnlyList<InboxThread>>>> intake;
    readonly Func<IssueLink, string, Task<Result<Maybe<string>>>> assignedBy;
    readonly Func<IssueLink, Task<Result<IssueFacts>>> look;
    readonly Func<IssueLink, string, Task<Result<long>>> post;
    readonly Func<string, string, long, Task<Result>> delete;
    readonly Func<IssueLink, string, Task<Result>> assignSelf;
    readonly Func<IssueLink, string, Task<Result>> unassignSelf;
    readonly Func<Task<Result<string>>> login;
    readonly Guid machineId;
    readonly string machine;
    readonly Func<IReadOnlyList<string>> intakeRepos;
    readonly Func<IReadOnlyList<string>, InboxPlace> place;
    readonly Func<IReadOnlySet<string>> leftAlone;
    readonly Action<string> leaveAlone;
    readonly Action<TaskItem, string> start;
    readonly IScheduler scheduler;
    readonly IScheduler background;
    readonly Action<string>? trace;
    readonly Func<bool> enabled;
    // Since when this PC is the login's main PC (MainPc, MainPcMark.SetAt), the only one of the login that claims; none when
    // it is not (Deskbar task ee1dd4d3). Then another machine's claim under this login from before that time is left over,
    // not a rival (InboxRules.EarliestClaim), and the memory of threads lost before (`leftAlone`) no longer keeps them out.
    readonly Func<Maybe<DateTimeOffset>> mainSince;
    readonly Func<IssueLink, Task<Result<ThreadFacts>>>? read;
    readonly PersonNames? names;
    readonly SerialDisposable lookCall = new();
    readonly CompositeDisposable subscriptions = new();

    bool looking;
    Maybe<string> me = Maybe<string>.None;
    // Per source, the thread keys of its last good answer: what "arrived" is measured against (the wake rule above).
    readonly Dictionary<string, HashSet<string>> seen = [];
    // Threads Start claimed (ClaimForStart won) that the assigned source has not listed since (final review of PR 2, M7).
    // Adding the key to `seen` alone was not enough: a tick whose assigned answer was asked before the claim, or a list
    // that lags behind the claim's self-assignment, overwrote `seen` without it, and the next answer that did list the
    // thread counted as an arrival and woke the task Start had just started. So every tick counts these as seen, and a
    // key is dropped once the assigned source lists the thread: from then on `seen` holds it in the ordinary way.
    readonly HashSet<string> claimedForStart = [];
    // Threads whose person gate FAILED as a call (assignedBy answered with a failed Result, as opposed to Some or None) on
    // the latest gate run: a wake must not be lost to a transient failure, so Waking takes such a key back out of `seen`.
    readonly HashSet<string> gateFailed = [];
    // Threads refused, with the updated_at they were refused at: asked again only once the thread moved. The gate refuses
    // (no person assigned them, or an intake author who is not the repository's), a TakeAgain whose look shows no new
    // question, and an intake issue this login could not be assigned to.
    readonly Dictionary<string, DateTimeOffset> refused = [];
    // This PC's claim comment per thread, posted and not settled yet (its look lagged): never posted a second time.
    readonly Dictionary<string, long> claimed = [];
    // Intake threads this PC assigned its login to and has not settled yet: a lost claim takes the assignment back, also
    // when the thread already shows in the assigned list (no longer flagged intake) by the time it is settled.
    readonly HashSet<string> selfAssigned = [];
    // The person the gate found assigning each assigned thread (the assigner on its newest `assigned` event for this login),
    // kept until the take settles: the task's first line and description name them. A take that settles on a later tick
    // (a lagging look) passes the gate again first, so the entry is always the current one.
    readonly Dictionary<string, string> assigners = [];
    // Sources and threads whose last call failed: traced once per run of failures.
    readonly HashSet<string> failing = [];

    // What one look at a thread says about its claims, for this PC: nobody has claimed it; this PC's claim is the earliest;
    // another PC's claim is earlier than this PC's (or this PC has none); this PC has a claim but it does not count yet.
    enum Standing { Nobody, Mine, Another, Unseen }

    // One place the inbox asks: the inbox query, or one team intake repository.
    sealed record Source(string Key, string What, Func<Task<Result<IReadOnlyList<InboxThread>>>> Ask);

    /// <param name="assigned">The open threads assigned to this login with the label `claude` (GitHubCli.Assigned).</param>
    /// <param name="intake">A team intake repository's labelled threads with no assignee (GitHubCli.Intake).</param>
    /// <param name="assignedBy">The person, not a bot, who assigned the login to the thread, or None (GitHubCli.AssignedBy).</param>
    /// <param name="look">What GitHub says about one thread, its comments included (GitHubCli.Issue).</param>
    /// <param name="post">Posts a comment and returns its id (GitHubCli.PostComment).</param>
    /// <param name="delete">Deletes a comment by owner, repo and id (GitHubCli.DeleteComment).</param>
    /// <param name="assignSelf">Assigns the login to an intake thread (GitHubCli.AssignSelf).</param>
    /// <param name="unassignSelf">Takes the login off it again (GitHubCli.UnassignSelf).</param>
    /// <param name="login">This machine's own GitHub login (GitHubCli.Login).</param>
    /// <param name="machineId">This PC's id, named in its claims (WorkspaceManager.MachineId).</param>
    /// <param name="machine">This PC's name, shown in its claims (Environment.MachineName).</param>
    /// <param name="intakeRepos">The team intake setting, "owner/repo" each.</param>
    /// <param name="place">The workspace and local clone for a thread's lower-case "owner/repo"s, in the order to try them (TaskIssueBody.PlacementRepos).</param>
    /// <param name="leftAlone">The thread keys this PC leaves for good (lost claims), as kept across restarts.</param>
    /// <param name="leaveAlone">Adds a thread key to that set.</param>
    /// <param name="start">Starts the capped session of a task the inbox made, in the folder the placement found.</param>
    /// <param name="enabled">Whether sessions keep their tasks at all (AppState.ClaudeTasksInEffect): a tick asks nothing while it is false.</param>
    /// <param name="read">What GitHub says about one thread's labels and assignees (GitHubCli.Thread), for Start's claim
    /// (<see cref="ClaimForStart"/>); without it that claim fails and starts nothing.</param>
    /// <param name="mainSince">Since when this PC is the login's main PC, the only one that claims (MainPc; Deskbar task
    /// ee1dd4d3), none when it is not: another PC's claim under this login from before then no longer keeps a thread out.
    /// Left null, every claim counts as before.</param>
    /// <param name="names">People's GitHub profile names (Deskbar task a9ade916), learnt before a take so the task's
    /// description names its author and assigner by name; without it they show by login.</param>
    public ClaudeInbox(TaskService tasks, Func<Task<Result<IReadOnlyList<InboxThread>>>> assigned,
        Func<string, string, Task<Result<IReadOnlyList<InboxThread>>>> intake, Func<IssueLink, string, Task<Result<Maybe<string>>>> assignedBy,
        Func<IssueLink, Task<Result<IssueFacts>>> look, Func<IssueLink, string, Task<Result<long>>> post,
        Func<string, string, long, Task<Result>> delete, Func<IssueLink, string, Task<Result>> assignSelf,
        Func<IssueLink, string, Task<Result>> unassignSelf, Func<Task<Result<string>>> login, Guid machineId, string machine,
        Func<IReadOnlyList<string>> intakeRepos, Func<IReadOnlyList<string>, InboxPlace> place, Func<IReadOnlySet<string>> leftAlone,
        Action<string> leaveAlone, Action<TaskItem, string> start, IScheduler scheduler, IScheduler? background = null,
        Action<string>? trace = null, Func<bool>? enabled = null, Func<IssueLink, Task<Result<ThreadFacts>>>? read = null,
        PersonNames? names = null, Func<Maybe<DateTimeOffset>>? mainSince = null)
    {
        this.tasks = tasks;
        this.assigned = assigned;
        this.intake = intake;
        this.assignedBy = assignedBy;
        this.look = look;
        this.post = post;
        this.delete = delete;
        this.assignSelf = assignSelf;
        this.unassignSelf = unassignSelf;
        this.login = login;
        this.machineId = machineId;
        this.machine = machine;
        this.intakeRepos = intakeRepos;
        this.place = place;
        this.leftAlone = leftAlone;
        this.leaveAlone = leaveAlone;
        this.start = start;
        this.scheduler = scheduler;
        this.background = background ?? TaskPoolScheduler.Default;
        this.trace = trace;
        this.enabled = enabled ?? (() => true);
        this.read = read;
        this.names = names;
        this.mainSince = mainSince ?? (() => Maybe<DateTimeOffset>.None);
        subscriptions.Add(Observable.Interval(Every, scheduler).StartWith(scheduler, 0L).Subscribe(_ => Look()));
        subscriptions.Add(lookCall);
    }

    // One tick, started on `scheduler`. Nothing is asked without the login: the claim names it and the gate asks about it.
    void Look()
    {
        if (looking || !enabled()) return;
        looking = true;
        lookCall.Disposable = Me()
            .ObserveOn(scheduler)
            .SelectMany(who => who.HasValue ? Tick(who.Value) : Observable.Empty<Unit>())
            .Subscribe(
                _ => { },
                error =>
                {
                    looking = false;
                    trace?.Invoke($"claude inbox: a look threw: {error.Message}");
                },
                () => looking = false);
    }

    // The sources asked this tick: the inbox query first, then each well-formed intake repository once.
    IReadOnlyList<Source> Sources() =>
        intakeRepos()
            .Select(entry => entry.Trim().Split('/'))
            .Where(parts => parts is [{ Length: > 0 }, { Length: > 0 }])
            .Select(parts => new Source($"{parts[0]}/{parts[1]}".ToLowerInvariant(), $"the team intake of {parts[0]}/{parts[1]}", () => intake(parts[0], parts[1])))
            .Prepend(new Source(AssignedSource, "the threads assigned to this login", assigned))
            .DistinctBy(s => s.Key)
            .ToArray();

    // Every source asked in turn, then, on `scheduler`, every thread sorted and its wakes and takes run one after another
    // (a wake waits for its person gate's events call). An intake repository taken out of the setting is forgotten with its keys.
    IObservable<Unit> Tick(string who)
    {
        var sources = Sources();
        seen.Keys.Except(sources.Select(s => s.Key)).ToList().ForEach(key => seen.Remove(key));
        return sources.ToObservable()
            .Select(s => Looked(s.What, s.Ask).Select(answer => (Source: s, Answer: answer)))
            .Concat()
            .ToList()
            .ObserveOn(scheduler)
            .SelectMany(answers => Sorted(answers, who).ToObservable().Concat());
    }

    // What to do with each thread of the good answers: wakes first, then takes, returned to run in sequence.
    IReadOnlyList<IObservable<Unit>> Sorted(IList<(Source Source, Result<IReadOnlyList<InboxThread>> Answer)> answers, string who)
    {
        answers.Where(a => a.Answer.IsFailure).ToList().ForEach(a => Failed(a.Source.Key, $"cannot read {a.Source.What}: {a.Answer.Error}"));
        var good = answers.Where(a => a.Answer.IsSuccess).Select(a => (a.Source, Threads: a.Answer.Value)).ToArray();
        good.ToList().ForEach(a => failing.Remove(a.Source.Key));
        // "Arrived" is against every source's last good answer, so a thread moving from the intake to the assigned list
        // (this PC assigned itself) has not arrived anew.
        // A source with no memory yet (the first good answer of this run, or an intake repository just added) PRIMES: its
        // threads count as already seen, so nothing it holds wakes. Otherwise every restart would wake each held,
        // still-assigned thread, starting sessions even for Done tasks. Trade-off: a bare re-assignment made while Deskbar
        // was off wakes nothing; the comment watch still delivers comments written meanwhile, as it counts from Since.
        var before = seen.Values.SelectMany(keys => keys)
            .Concat(good.Where(a => !seen.ContainsKey(a.Source.Key)).SelectMany(a => a.Threads.Select(t => t.Link.Key)))
            // A thread Start claimed is no arrival until the assigned source has listed it once (claimedForStart).
            .Concat(claimedForStart)
            .ToHashSet();
        good.ToList().ForEach(a => seen[a.Source.Key] = a.Threads.Select(t => t.Link.Key).ToHashSet());
        // Listed by the assigned source now, so `seen` keeps it from here on and the claim's own mark can go.
        good.Where(a => a.Source.Key == AssignedSource)
            .SelectMany(a => a.Threads.Select(t => t.Link.Key))
            .ToList()
            .ForEach(key => claimedForStart.Remove(key));
        var alone = Alone();
        var steps = good.SelectMany(a => a.Threads).DistinctBy(t => t.Link.Key)
            .Select(t => (Thread: t, Step: InboxRules.Decide(t, tasks.Board, alone)))
            .ToArray();
        var wakes = steps.Where(s => s.Step is InboxStep.Wake && !before.Contains(s.Thread.Link.Key))
            .Select(s => Waking(((InboxStep.Wake)s.Step).TaskId, s.Thread, who));
        var takes = steps.SelectMany(s => s.Step switch
            {
                InboxStep.Take => new[] { Taking(s.Thread, Maybe<InboxStep.TakeAgain>.None, who) },
                InboxStep.TakeAgain again => new[] { Taking(s.Thread, again, who) },
                _ => Array.Empty<IObservable<Unit>>(),
            });
        return wakes.Concat(takes).ToArray();
    }

    // A held thread that arrived passes the person gate before it wakes its task (final branch review, finding 4): without
    // it a bot assigning the login on a held thread started a session. The gate's events call is made once per ARRIVAL,
    // never on priming (Sorted only gets here for a thread that arrived), and a refusal is remembered at the thread's
    // updated_at like a take's. The assigner the gate found is not kept: the wake line names nobody.
    IObservable<Unit> Waking(Guid taskId, InboxThread thread, string who) =>
        Observable.Defer(() => Gate(thread, who))
            .Select(ok =>
            {
                assigners.Remove(thread.Link.Key);
                // The gate's CALL failed (no answer, not a refusal): `seen` already holds the key, so without this the
                // wake would be lost for good. Leaving the key out makes the next tick treat the thread as an arrival
                // again and ask once more. Nothing is cached as refused for a failed call.
                if (gateFailed.Remove(thread.Link.Key)) seen.Values.ToList().ForEach(keys => keys.Remove(thread.Link.Key));
                if (ok) Wake(taskId, thread);
                return Unit.Default;
            })
            .Catch<Unit, Exception>(e =>
            {
                trace?.Invoke($"claude inbox: waking for {thread.Link.Key} threw: {e.Message}");
                return Observable.Empty<Unit>();
            });

    // The task that holds a thread hears that it was assigned (spec step 7). StartsNew: a session that is not running is
    // started again (capped) to answer; ReachesDone: a task its session marked Done still hears it.
    void Wake(Guid taskId, InboxThread thread)
    {
        tasks.SendWatchNudge(new WatchNudge(taskId, InboxRules.WakeLine(thread)) { StartsNew = true, ReachesDone = true });
        trace?.Invoke($"claude inbox: {thread.Link.Key} was assigned again; woke the task that holds it");
    }

    // One thread's take (the header's steps 1 to 3); `again` when it is a TakeAgain candidate. A fault the delegates did
    // not turn into a Result is traced and ends this thread's take only, so the next thread in the tick is still taken.
    IObservable<Unit> Taking(InboxThread thread, Maybe<InboxStep.TakeAgain> again, string who) =>
        Observable.Defer(() => Gate(thread, who).SelectMany(ok => ok ? Claim(thread, again, who) : Observable.Empty<Unit>()))
            .Catch<Unit, Exception>(e =>
            {
                trace?.Invoke($"claude inbox: taking {thread.Link.Key} threw: {e.Message}");
                return Observable.Empty<Unit>();
            });

    // Step 1: may this thread be taken at all.
    IObservable<bool> Gate(InboxThread thread, string who)
    {
        gateFailed.Remove(thread.Link.Key);
        return refused.TryGetValue(thread.Link.Key, out var at) && at == thread.UpdatedAt
            ? Observable.Return(false)
            : thread.Intake
                ? Observable.Return(Admitted(thread, AskedByTheRepositorysPeople(thread), $"its author {thread.Author} is not one of the repository's people"))
                : Looked($"who assigned {thread.Link.Key}", () => assignedBy(thread.Link, who))
                    .ObserveOn(scheduler)
                    .Select(answer => answer.IsSuccess
                        ? Admitted(thread, answer.Value.Tap(assigner => assigners[thread.Link.Key] = assigner).HasValue, "no person assigned it to this login (a bot did, or the assignment is not in its events)")
                        : gateFailed.Add(thread.Link.Key) && Failed(thread.Link.Key, $"cannot tell who assigned {thread.Link.Key}: {answer.Error}"));
    }

    // An intake issue's author asks for the team, so the author is held to the comment watch's rule (TaskIssues.Trusted):
    // OWNER, MEMBER or COLLABORATOR, and no bot. The thread is read as a comment by its author for that one check.
    static bool AskedByTheRepositorysPeople(InboxThread thread) =>
        TaskIssues.Trusted(new IssueComment(0, thread.Author, "", thread.Link.Url, null, thread.AuthorAssociation));

    bool Admitted(InboxThread thread, bool ok, string why)
    {
        if (ok) return refused.Remove(thread.Link.Key) || true;
        refused[thread.Link.Key] = thread.UpdatedAt;
        trace?.Invoke($"claude inbox: {thread.Link.Key} is not taken: {why}");
        return false;
    }

    // Steps 2 and 3 for the inbox's take: the shared claim steps (Claiming), with a TakeAgain candidate's check on the look
    // before posting, and the task made and started when this PC wins (Won). The outcome is only Start's business
    // (ClaimForStart): the tick goes on to its next thread whatever it was.
    IObservable<Unit> Claim(InboxThread thread, Maybe<InboxStep.TakeAgain> again, string who) =>
        Claiming(thread, again, who, posts: true, won: facts => Won(thread, facts, again, who), tick: true).Select(_ => Unit.Default);

    // Where the hold of another PC of this login, which claimed the thread before this PC became the main one, ends
    // (InboxRules.LeftOverSince: its claim or its session's last word), while this PC is the main one; none otherwise.
    Maybe<DateTimeOffset> LeftOverSince(InboxThread thread, IssueFacts facts, string who) =>
        Main().Bind(main => InboxRules.LeftOverSince([.. facts.Comments, .. facts.Reviews ?? []], who, main, InboxRules.Reviews(thread, who)));

    /// <summary>
    /// Start's claim on a click-made task's thread (task issue spec docs/superpowers/specs/2026-12-10-task-issue-design.md,
    /// "The button" step 4): the inbox's own claim steps (the look, the self-assignment on an intake issue, the claim, the
    /// look again, the earliest claim decides), without making, taking or starting anything. Won: Start may start the task
    /// it already has. Lost: another PC's Claude took the thread first; this PC leaves it and withdraws as the inbox's loss
    /// does. Pending: this PC's claim is posted but does not decide yet. Failed: nothing to go on, with why.
    /// </summary>
    /// <param name="taskId">The click-made task the claim is for (traced only: the board is Start's to change).</param>
    /// <param name="thread">The thread the task holds as Picked.</param>
    //
    // WHY THE THREAD IS READ AGAIN FIRST: the click decided the task was Unclaimed from what the thread said then; by the
    // press it may be assigned to someone else, or have lost its label. ThreadFacts.FreeForClaude, the click's own rule,
    // says whether it is still the inbox's to give, and IsIntake whether the claim assigns this login first (an issue
    // nobody is assigned to) or only posts (assigned to this login). A thread no longer the inbox's to give is claimed by
    // nobody (`posts` false in Claiming), but a claim another PC made meanwhile still stops the start.
    // On `scheduler`, as every other step of the inbox, since the claim shares its memory (claimed, selfAssigned): the
    // login comes from the same cache the ticks use, and every answer is observed back on the scheduler before it is used.
    // Always exactly one outcome; a fault the delegates did not turn into a Result is a Failed one.
    public Task<ClaimOutcome> ClaimForStart(Guid taskId, IssueLink thread) =>
        Me()
            .ObserveOn(scheduler)
            .SelectMany(who => who.HasNoValue
                ? Observable.Return<ClaimOutcome>(new ClaimOutcome.Failed("this PC's GitHub login is not known (is gh signed in?)"))
                : read is null
                    ? Observable.Return<ClaimOutcome>(new ClaimOutcome.Failed("this Deskbar cannot read GitHub threads"))
                    : Looked($"what {thread.Key} says", () => read(thread))
                        .ObserveOn(scheduler)
                        .SelectMany(facts => facts.IsFailure
                            ? Observable.Return<ClaimOutcome>(new ClaimOutcome.Failed($"cannot read {thread.Key}: {facts.Error}"))
                            : ClaimingForStart(taskId, thread, facts.Value, who.Value)))
            .Catch<ClaimOutcome, Exception>(e => Observable.Return<ClaimOutcome>(new ClaimOutcome.Failed(e.Message)))
            .DefaultIfEmpty(new ClaimOutcome.Failed("the claim ended without an answer"))
            .Take(1)
            .ToTask();

    // The thread as the claim steps need it, from the read; its updated_at is unknown here and only matters to a refusal
    // remembered for the ticks, which then never matches a real one and costs nothing. Winning settles this PC's memory of
    // the thread and nothing else: the task exists, and Start starts it.
    // The thread counts as Intake (Contested: another login's claim stops this PC) on an intake issue, and also when it is
    // no longer this login's to give (posts false: assigned only to others since the click, its label gone, or closed).
    // Review of Deskbar task 443a40f4: a colleague who took an intake issue between the click and the press has assigned
    // themselves and claimed it, so the issue no longer reads as intake; without this their claim would not count and Start
    // would run a second Claude on a thread theirs already works. Intake is otherwise only read where `posts` is true
    // (SelfAssigned) or by the inbox's own Won, which Start never reaches, so the flag changes nothing else here.
    IObservable<ClaimOutcome> ClaimingForStart(Guid taskId, IssueLink link, ThreadFacts facts, string who) =>
        ClaimingForStart(taskId, link, facts, who, free: facts.FreeForClaude(link, who));

    IObservable<ClaimOutcome> ClaimingForStart(Guid taskId, IssueLink link, ThreadFacts facts, string who, bool free) =>
        Claiming(new InboxThread(link, facts.Title, facts.Body, facts.Author, facts.Association, tasks.CurrentTime(), facts.IsIntake(link) || !free),
            Maybe<InboxStep.TakeAgain>.None, who, posts: free, won: _ => Claimed(taskId, link, free));

    // Start's claim won (ClaimingForStart). `free` is whether this claim was the inbox's to make (ThreadFacts.FreeForClaude),
    // that is, whether it posted or assigned this login at all.
    void Claimed(Guid taskId, IssueLink link, bool free)
    {
        Settled(link.Key);
        assigners.Remove(link.Key);
        trace?.Invoke($"claude inbox: Start claimed {link.Key} for task {taskId:N}");
        // NO "ASSIGNED AGAIN" WAKE FOR THE CLAIM'S OWN ASSIGNMENT (review of Task 5, finding 1). An intake issue
        // won here was assigned to this login by the claim itself, so the next tick finds it in the assigned list,
        // where no earlier answer had it: it would count as an ARRIVAL (Sorted), Decide would answer Wake (Start
        // clears the Unclaimed mark), and a StartsNew nudge could start a second session beside the start still
        // queued. The thread is counted as already seen by the assigned source instead. A source with no memory
        // yet needs nothing: its first answer primes and wakes nothing anyway.
        // Final review of PR 2, M7: `seen` alone is overwritten by a tick in flight or a lagging list, so the key
        // is also kept in claimedForStart until the assigned source lists the thread.
        // Re-review R1: only a claim that was the inbox's to make (free: it posted, and on an intake issue assigned
        // this login) marks the thread. A win on the posts-false road (assigned to someone else since the click,
        // its label gone, or closed) touched nothing on GitHub, so a later assignment to this login is a genuine
        // arrival, and marking it would swallow that wake for the whole run.
        if (!free) return;
        if (seen.TryGetValue(AssignedSource, out var keys)) keys.Add(link.Key);
        claimedForStart.Add(link.Key);
    }

    // THE CLAIM STEPS, ONE PATH FOR THE INBOX'S TAKE AND FOR START'S CLAIM (task issue spec, "The button" step 4: "runs the
    // inbox's own claim step first"). The look before posting, what it says (a TakeAgain goes on only when it shows a new
    // question since its task closed, the header's TakeAgain; otherwise it is refused at the thread's updated_at, with no
    // claim posted, so the same move costs no call on the next tick; the check is here, not in the gate, because the look
    // is a call the claim path makes anyway), then for a thread nobody has claimed the self-assignment (intake issues only),
    // the claim and the look after it, and the earliest claim decides. The ONLY difference between the two callers is
    // `won`, what happens on this PC winning: the inbox makes and starts the task (Won), Start's claim only settles this
    // PC's memory of the thread and lets Start start the task it already has (ClaimForStart).
    // `posts` false is Start's claim on a thread that is no longer the inbox's to give (ThreadFacts.FreeForClaude: assigned
    // to someone else since the click, or its label gone): nobody claims such a thread, so nothing is posted and nobody is
    // assigned, but a claim another PC already made still decides, and the task does not start over it.
    // Every path ends in exactly one outcome; the inbox ignores it, Start says it on the task.
    // `tick` is the inbox's own take, against Start's press: a thread another PC of this login claimed before this PC became
    // the main one (InboxRules.LeftOverSince) is taken over by a tick only when something was asked on it since that hold,
    // as a closed holder's TakeAgain is (Deskbar task ee1dd4d3); a press is the person asking, so it goes on.
    IObservable<ClaimOutcome> Claiming(InboxThread thread, Maybe<InboxStep.TakeAgain> again, string who, bool posts, Action<IssueFacts> won, bool tick = false) =>
        Looked($"the comments on {thread.Link.Key}", () => look(thread.Link))
            .ObserveOn(scheduler)
            .SelectMany(before => before.IsFailure
                ? Stop(thread.Link.Key, $"cannot read {thread.Link.Key}: {before.Error}")
                // Deskbar-reports #109: a review written after the close (a colleague's "changes requested" with no
                // comment beside it) is a new request too, so the reviews are read with the comments.
                : again.HasValue && !InboxRules.AskedSince([.. before.Value.Comments, .. before.Value.Reviews ?? []], who, again.Value.ClosedAt, InboxRules.Reviews(thread, who))
                    ? Refuse(thread, "its task is closed and nothing new was asked on it since (the move was a bot, a label, a commit or others talking)")
                    : tick && again.HasNoValue && LeftOverSince(thread, before.Value, who) is { HasValue: true } stale
                        && !InboxRules.AskedSince([.. before.Value.Comments, .. before.Value.Reviews ?? []], who, stale.Value, InboxRules.Reviews(thread, who))
                        ? Refuse(thread, $"another PC of this login had it until {stale.Value:u}, before this PC was the main one, and nothing was asked on it since")
                    : Settle(thread, before.Value, who, won,
                        whenNobody: posts
                            ? () => SelfAssigned(thread, who).SelectMany(assigned => assigned.IsSuccess
                                ? Posted(thread, who, won)
                                : Observable.Return<ClaimOutcome>(new ClaimOutcome.Failed(assigned.Error)))
                            : () => Wins(before.Value, won)));

    IObservable<ClaimOutcome> Refuse(InboxThread thread, string why)
    {
        Admitted(thread, false, why);
        assigners.Remove(thread.Link.Key);
        return Observable.Return<ClaimOutcome>(new ClaimOutcome.Failed(why));
    }

    // An intake issue is assigned to this login before it is claimed (spec step 6), so the assignment shows the team who
    // took it; an assigned thread needs nothing here. A REFUSAL (gh's "HTTP 403", "HTTP 404" or "HTTP 422": a login without
    // triage access, a thread it cannot see, one it cannot be assigned to) is remembered as refused at the thread's
    // updated_at (final branch review, finding 5): otherwise every minute paid a look and a POST that fail the same way.
    // Any other failure (offline, a timeout, a 5xx) is transient and is tried again next tick. Either failure answers a
    // failed Result naming gh's error, which Start's claim says on the task.
    IObservable<Result> SelfAssigned(InboxThread thread, string who) =>
        thread.Intake
            ? Called($"assigning {thread.Link.Key} to this login", () => assignSelf(thread.Link, who))
                .ObserveOn(scheduler)
                .Select(answer =>
                {
                    if (answer.IsSuccess)
                    {
                        selfAssigned.Add(thread.Link.Key);
                        return answer;
                    }
                    _ = IsRefusal(answer.Error)
                        ? Admitted(thread, false, $"this login cannot be assigned to it, asked again once it moves: {answer.Error}")
                        : Failed(thread.Link.Key, $"cannot assign {thread.Link.Key} to this login, trying again next minute: {answer.Error}");
                    return Result.Failure($"cannot assign {thread.Link.Key} to this login: {answer.Error}");
                })
            : Observable.Return(Result.Success());

    // gh's error text for a refusal that repeats until the thread changes.
    static bool IsRefusal(string error) => new[] { "HTTP 403", "HTTP 404", "HTTP 422" }.Any(code => error.Contains(code, StringComparison.Ordinal));

    // The claim posted, then the look that tells whether it is the earliest. Once the claim is posted, a look that fails or
    // does not show it yet is Pending, not Failed: the claim stands on GitHub and is remembered (`claimed`), so the next
    // try (the next tick, or Start pressed again) looks without posting a second one.
    IObservable<ClaimOutcome> Posted(InboxThread thread, string who, Action<IssueFacts> won) =>
        Looked($"the claim on {thread.Link.Key}", () => post(thread.Link, InboxRules.ClaimBody(machineId, who, machine)))
            .ObserveOn(scheduler)
            .SelectMany(posted => posted.Tap(id => claimed[thread.Link.Key] = id).IsFailure
                ? Stop(thread.Link.Key, $"cannot post the claim on {thread.Link.Key}: {posted.Error}")
                : Looked($"the comments on {thread.Link.Key}", () => look(thread.Link))
                    .ObserveOn(scheduler)
                    .SelectMany(after => after.IsFailure
                        ? Stop(thread.Link.Key, $"cannot read {thread.Link.Key} after claiming it; looking again next minute: {after.Error}", pending: true)
                        : Settle(thread, after.Value, who, won,
                            whenNobody: () => Stop(thread.Link.Key, $"this PC's claim on {thread.Link.Key} does not show yet; looking again next minute", pending: true))));

    // What a look's claims mean for this PC. `whenNobody` is what happens on a thread nobody has claimed: post (the look
    // before posting) or wait (the look after, which should have shown this PC's claim).
    IObservable<ClaimOutcome> Settle(InboxThread thread, IssueFacts facts, string who, Action<IssueFacts> won, Func<IObservable<ClaimOutcome>> whenNobody) =>
        StandingOf(thread, facts, who) switch
        {
            Standing.Mine => Wins(facts, won),
            Standing.Another => Lost(thread, facts, who),
            Standing.Unseen => Stop(thread.Link.Key, $"this PC's claim on {thread.Link.Key} does not count yet; looking again next minute", pending: true),
            _ => whenNobody(),
        };

    static IObservable<ClaimOutcome> Wins(IssueFacts facts, Action<IssueFacts> won)
    {
        won(facts);
        return Observable.Return<ClaimOutcome>(new ClaimOutcome.Won());
    }

    // The earliest claim that counts decides (InboxRules.EarliestClaim: written under this login, or on an intake issue
    // (Contested) a trusted one under any login): this PC's
    // means mine. Another PC's earliest claim beats this PC only when it is lower than every claim of this PC's (seen, or
    // posted and remembered); GitHub numbers comments in order, so a lower id is a claim made first, whatever this look
    // happened to show. A same-login claim counts even when its association reads CONTRIBUTOR or NONE (private org
    // membership, final branch review finding 3): before, PC 1 ignored PC 2's such claim and PC 2 PC 1's, while each
    // counted its own (below), so both took the thread. The look before posting runs through here too, so PC 2 seeing PC
    // 1's same-login claim there leaves the thread without posting.
    Standing StandingOf(InboxThread thread, IssueFacts facts, string who)
    {
        var mine = MyClaims(thread, facts);
        var earliest = InboxRules.EarliestClaim(facts.Comments, who, Main(), Contested(thread, who));
        // This PC's own claims the look SHOWS count whatever their author and association (found by machine id): with the
        // login rule above this matters only for a claim this PC posted under a login it no longer runs as. Rivals under
        // another login still need to be trusted. Without this the standing stayed Unseen for good, two calls a minute.
        var shown = facts.Comments.Where(IsMine).Select(c => c.Id).ToArray();
        return earliest.HasNoValue ? (shown.Length > 0 ? Standing.Mine : mine.Count > 0 ? Standing.Unseen : Standing.Nobody)
            : IsMine(earliest.Value) || (shown.Length > 0 && shown.Min() < earliest.Value.Id) ? Standing.Mine
            : mine.Count == 0 || earliest.Value.Id < mine.Min() ? Standing.Another
            : Standing.Unseen;
    }

    // This PC as the login's main PC (`mainSince`), for InboxRules.EarliestClaim and LeftOverSince.
    Maybe<MainSince> Main() => mainSince().Map(since => new MainSince(machineId, since));

    // The threads this PC lost a claim on, as Decide skips them. On the main PC none is skipped (Deskbar task ee1dd4d3):
    // every loss in that memory was to a claim that counted when it was made, and a loss to another PC of this login no
    // longer would, so each is looked at again. A thread lost to another login loses again on that look, and Lost
    // remembers it refused at its updated_at, in memory only: it costs a look once per run and once per move.
    IReadOnlySet<string> Alone() => mainSince().HasValue ? new HashSet<string>() : leftAlone();

    // Whether another login's claim can take this thread from this PC (InboxRules.EarliestClaim's `otherLogins`, Deskbar
    // task 443a40f4): only on a team intake issue, which colleagues race for and one of them takes. Intake is the source's
    // word for it (no assignee when listed), or this PC's own self-assignment this run: the claim's next look, a tick later,
    // lists the issue among the assigned ones, where Intake is false. A thread assigned to this login by someone else is
    // this person's to answer, however many others it is assigned to, so only this login's other PCs compete for it.
    // The memory is lost on a restart, and a lost intake issue whose unassignSelf failed stays assigned to this login, so
    // the assignment's own events are asked too (review of this change): a thread this login assigned ITSELF to (the
    // gate's AssignerOf answer, `assigners`) is an intake issue it took, and a colleague's earlier claim still wins it.
    bool Contested(InboxThread thread, string who) =>
        thread.Intake
        || selfAssigned.Contains(thread.Link.Key)
        || (assigners.TryGetValue(thread.Link.Key, out var assigner) && string.Equals(assigner, who, StringComparison.OrdinalIgnoreCase));

    bool IsMine(IssueComment comment) => InboxRules.ClaimOf(comment.Body).Map(id => id == machineId).GetValueOrDefault(false);

    // This PC's claims on the thread: those the look shows (found by machine id, so one posted before a restart counts)
    // and the one posted this run, which a lagging look may not show yet.
    IReadOnlyList<long> MyClaims(InboxThread thread, IssueFacts facts) =>
        facts.Comments.Where(IsMine).Select(c => c.Id)
            .Concat(claimed.TryGetValue(thread.Link.Key, out var id) ? [id] : Array.Empty<long>())
            .Distinct()
            .ToArray();

    // This PC's claim is the earliest: the task is made, and its session started when there is a clone to start it in. A
    // TakeAgain's task is related to the closed one and its thread's comment watch starts from the close (TakeThread's
    // `since`), so the question that brought it back reaches the new session.
    //
    // THE HOLDER IS LOOKED UP AGAIN FIRST (final review of PR 2, M6). The tick decided Take from the board as it was when
    // its answers came back; the claim's calls took seconds since, and a click on the Start a Deskbar task button may have
    // made a task for this very thread meanwhile (TaskFromThread checks the board before its take, but the inbox had not
    // made its task yet). Both run on the UI thread, so nothing can slip in between this check and TakeThread. When the
    // board no longer answers Take or TakeAgain, the claim stays won and nothing is made: the click's task holds the
    // thread, and Start pressed on it finds this PC's claim the earliest and wins at once (StandingOf).
    // THE NAMES COME FIRST (Deskbar task a9ade916). The description names the thread's author and its assigner by their
    // GitHub profile names, which cost a call each the first time (PersonNames). A take whose people are all known already
    // makes its task at once, as before; otherwise the names are asked for (on `background`) and the task is made when
    // they answer, back on `scheduler`. A failed lookup only leaves that person shown by login. The wait is why the holder
    // check below sits in Make, after it: a second Won for the same thread while the names are out (the next tick's claim
    // finds this PC's claim the earliest and wins again) is then stopped by the first one's task, since both re-check on
    // `scheduler` right before TakeThread.
    void Won(InboxThread thread, IssueFacts facts, Maybe<InboxStep.TakeAgain> again, string who)
    {
        var key = thread.Link.Key;
        var wasIntake = thread.Intake || selfAssigned.Contains(key);
        Settled(key);
        var asked = Asked(thread, facts, who, wasIntake);
        // Where the new task's comment watch starts: a TakeAgain's close, or the claim of another PC of this login that held
        // the thread before this PC was the main one (Deskbar task ee1dd4d3), so the question asked since reaches the session.
        var since = again.Map(a => a.ClosedAt).Or(() => LeftOverSince(thread, facts, who));
        // An assigned thread names the person who assigned it, from the event. An intake issue was never assigned by a
        // person (this login assigned itself), so its requester, the issue's author, is the asker.
        var assigner = !wasIntake && assigners.TryGetValue(key, out var found) ? found : asked.Assigner;
        assigners.Remove(key);
        // The "Someone" placeholder (Asked, a thread with no author) is no login: asking GitHub for it would name a
        // stranger who happens to own that account.
        var people = new[] { thread.Author, assigner == NoAuthor ? "" : assigner };
        if (names is null || names.Knows(people))
        {
            Make(thread, asked.Question, assigner, again, since, who);
            return;
        }
        // The wait, review of this change: SubscribeOn(background) so gh's process start runs off the UI thread (FromAsync's
        // own scheduler only places the notifications); kept in `subscriptions` only while it is out, so a long run does
        // not collect one finished subscription per take; and Make guarded, since an exception here is outside Taking's
        // Catch and would otherwise reach the dispatcher and end the app.
        var wait = new SingleAssignmentDisposable();
        subscriptions.Add(wait);
        wait.Disposable = Observable.FromAsync(() => names.Learn(people))
            .SubscribeOn(background)
            .ObserveOn(scheduler)
            .Finally(() => subscriptions.Remove(wait))
            .Subscribe(
                _ => Guarded(key, () => Make(thread, asked.Question, assigner, again, since, who)),
                error =>
                {
                    trace?.Invoke($"claude inbox: the names for {key} could not be learnt, people show by login: {error.Message}");
                    Guarded(key, () => Make(thread, asked.Question, assigner, again, since, who));
                });
    }

    // A take that runs after the names' wait, where nothing else would catch what it throws: traced, as Taking's Catch
    // traces a take that throws on the immediate path.
    void Guarded(string key, Action make)
    {
        try
        {
            make();
        }
        catch (Exception e)
        {
            trace?.Invoke($"claude inbox: claimed {key} but making its task threw: {e.Message}");
        }
    }

    // The task itself, once the claim is won and the names are in. `thread` is the thread as listed, whose own body places
    // it (a companion issue names its code repository there); `question` is what the description carries as the body.
    void Make(InboxThread thread, string question, string assigner, Maybe<InboxStep.TakeAgain> again, Maybe<DateTimeOffset> since, string who)
    {
        var key = thread.Link.Key;
        if (InboxRules.Decide(thread, tasks.Board, Alone()) is not (InboxStep.Take or InboxStep.TakeAgain))
        {
            trace?.Invoke($"claude inbox: claimed {key}, but a task on this board took it meanwhile; no second task is made");
            return;
        }
        var where = place(TaskIssueBody.PlacementRepos(thread.Link, thread.Body));
        // `who` is this login: a pull request someone else wrote is taken for review (InboxRules.Reviews, task 7e033766).
        // The thread's OWN body (not `question`, which may be the asker's newest comment) names the task it comes from, a
        // colleague's on their PC (Deskbar task 5af45e5c): the new task takes that id when this board has none with it, so
        // the link atop the thread opens the task on both PCs. A task taken again is related to the closed one; otherwise
        // to the task the body names when it is this board's own.
        var related = again.Map(a => a.ClosedTaskId).Or(() => TaskIssueBody.RelatedOnBoard(thread.Body, tasks.Board));
        tasks.TakeThread(thread with { Body = question }, assigner, where, related, since,
                InboxRules.Reviews(thread, who), names is null ? null : names.Of, TaskIssueBody.SharedIdFor(thread.Body, tasks.Board), Maybe.From(who))
            .Tap(task => trace?.Invoke($"claude inbox: took {key} as task {task.Id:N}" + (where.Folder.HasValue ? "" : " (no local clone: it waits for its person)")))
            .Tap(task => where.Folder.Tap(folder => start(task, folder)))
            .TapError(error => trace?.Invoke($"claude inbox: claimed {key} but could not make its task: {error}"));
    }

    // A won claim is settled: this PC's posted claim, its intake self-assignment and its run of failures on the thread are
    // no longer waiting on anything, so they are forgotten (both Won and ClaimForStart's win).
    void Settled(string key)
    {
        claimed.Remove(key);
        selfAssigned.Remove(key);
        failing.Remove(key);
    }

    // What the asker asks (the task's description, spec step 8), and the asker for an intake issue (its author, the
    // requester); an assigned thread's assigner is the event's instead (Won). An issue's question is its body. A pull
    // request was usually opened by someone else before the asker assigned it (spec step 1: the asker assigns, then
    // comments the question), so its question is the asker's newest comment (InboxRules.Asks: the newest trusted one that
    // is no claim and is written either by another login or with the asker marker, one's own other session asking).
    // Without one, the pull request's own body stands in.
    static (string Assigner, string Question) Asked(InboxThread thread, IssueFacts facts, string who, bool intake) =>
        thread.Link.Kind == IssueKind.PullRequest && !intake
        && facts.Comments
            .Where(c => InboxRules.Asks(c, who, InboxRules.Reviews(thread, who)))
            .OrderBy(c => c.Id)
            .TryLast() is { HasValue: true } asked
            ? (asked.Value.Login, WithoutMarker(asked.Value.Body))
            : (thread.Author.Length > 0 ? thread.Author : NoAuthor, thread.Body);

    // Who the description names when a thread has no author to name; never looked up as a login (Won).
    const string NoAuthor = "Someone";

    // A comment's text without its side marker line (<!-- deskbar:asker --> and the like), which means nothing to the
    // person reading the description. Any hidden first line goes, as it always did (a template's own `<!-- ... -->` too);
    // a side marker near the end goes since Deskbar-reports #60 (TaskIssues.WithoutMarker).
    static string WithoutMarker(string body) =>
        TaskIssues.WithoutMarker(
            body.TrimStart().Split('\n', 2) is [var first, var rest] && first.Trim() is var line && line.StartsWith("<!--", StringComparison.Ordinal) && line.EndsWith("-->", StringComparison.Ordinal)
                ? rest
                : body);

    // Another PC claimed first: this PC leaves the thread for good (first, so a failure below never retakes it), deletes
    // its own claims and takes back its intake assignment. A failed delete is traced and left: the other PC's claim is the
    // earliest either way, so the leftover only shows on GitHub. The outcome names the login the winning claim is written
    // under, for Start's "Not started: <winner>'s Claude took this thread first." line; it comes once the withdrawal ran.
    IObservable<ClaimOutcome> Lost(InboxThread thread, IssueFacts facts, string who)
    {
        var key = thread.Link.Key;
        var mine = MyClaims(thread, facts);
        var winner = InboxRules.EarliestClaim(facts.Comments, who, Main(), Contested(thread, who));
        // Two PCs on ONE login share the assignee: when the winning claim is written under this very login, the
        // assignment is the winner's too, so the loser keeps its hands off it. Only a rival login's win takes it back.
        var unassign = selfAssigned.Remove(key)
            && !winner.Where(c => string.Equals(c.Login, who, StringComparison.OrdinalIgnoreCase)).HasValue;
        claimed.Remove(key);
        failing.Remove(key);
        leaveAlone(key);
        // On the main PC `leftAlone` keeps nothing out (Alone), so the loss is remembered at the thread's updated_at instead:
        // the next tick's gate skips it with no call until it moves or the app restarts (Deskbar task ee1dd4d3).
        if (mainSince().HasValue) refused[key] = thread.UpdatedAt;
        trace?.Invoke($"claude inbox: another PC claimed {key} first; this PC leaves it" + (mine.Count > 0 ? " and withdraws its claim" : ""));
        return mine.Select(id => Called($"deleting this PC's claim on {key}", () => delete(thread.Link.Owner, thread.Link.Repo, id)))
            .Concat(unassign ? [Called($"taking this login off {key}", () => unassignSelf(thread.Link, who))] : Array.Empty<IObservable<Result>>())
            .Concat()
            .ObserveOn(scheduler)
            .Do(answer => answer.TapError(error => trace?.Invoke($"claude inbox: withdrawing from {key} failed: {error}")))
            .ToList()
            .Select(_ => (ClaimOutcome)new ClaimOutcome.Lost(winner.Map(c => c.Login).GetValueOrDefault("another PC")));
    }

    // A failed call traced once per run of failures of its source or thread; false, so a gate reads it as "not now".
    bool Failed(string key, string message)
    {
        if (failing.Add(key)) trace?.Invoke($"claude inbox: {message}");
        return false;
    }

    // A claim that stops here: traced (once per run of failures), and answered as Failed, naming why, or as Pending when this
    // PC's claim is posted but does not decide yet (a later look settles it). The inbox ignores the outcome; Start says it.
    IObservable<ClaimOutcome> Stop(string key, string message, bool pending = false)
    {
        Failed(key, message);
        return Observable.Return<ClaimOutcome>(pending ? new ClaimOutcome.Pending() : new ClaimOutcome.Failed(message));
    }

    // The own login, asked only while it is not known yet; a failure leaves it unknown for the next tick.
    IObservable<Maybe<string>> Me() =>
        me.HasValue
            ? Observable.Return(me)
            : Looked("the GitHub login", login)
                .Select(answer =>
                {
                    answer.Tap(who => me = who).TapError(error => trace?.Invoke($"claude inbox: cannot tell this machine's GitHub login: {error}"));
                    return me;
                });

    // Starts one gh call off the UI thread, as IssueWatchPoll's Looked does: a fault the call did not turn into a Result
    // becomes a failed one here, so it never ends the tick with `looking` left set.
    IObservable<Result<T>> Looked<T>(string what, Func<Task<Result<T>>> call) =>
        Observable.FromAsync(async () =>
            {
                try { return await call(); }
                catch (Exception e) { return Result.Failure<T>($"{what}: {e.Message}"); }
            })
            .SubscribeOn(background);

    // The same for a call with no value (a delete, an assignment).
    IObservable<Result> Called(string what, Func<Task<Result>> call) =>
        Observable.FromAsync(async () =>
            {
                try { return await call(); }
                catch (Exception e) { return Result.Failure($"{what}: {e.Message}"); }
            })
            .SubscribeOn(background);

    public void Dispose() => subscriptions.Dispose();
}

/// <summary>
/// Where the inbox puts a thread (InboxPlacement.Place): the workspace for its task, and the folder its session starts in,
/// a local clone as a rule. No folder means no session: the task is the person's (spec "The flow" step 9), which since
/// Deskbar task 2ee391df happens only on a board where no session ever ran. <paramref name="NoClone"/> is the "owner/repo"
/// no clone of which was found, when the folder is only the folder that holds the user's clones: the task's first line
/// tells the session to clone it there (TaskService.TakeThread).
/// </summary>
public sealed record InboxPlace(Maybe<Guid> Workspace, Maybe<string> Folder, string? NoClone = null);

/// <summary>
/// What Start's claim on a click-made task's thread came to (<see cref="ClaudeInbox.ClaimForStart"/>; task issue spec
/// docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button" step 4).
/// </summary>
public abstract record ClaimOutcome
{
    /// <summary>This PC's claim is the earliest (or nobody claims a thread no longer the inbox's to give): Start goes ahead.</summary>
    public sealed record Won : ClaimOutcome;

    /// <summary>Another PC claimed first, under <see cref="Winner"/>'s login; this PC left the thread and withdrew.</summary>
    public sealed record Lost(string Winner) : ClaimOutcome;

    /// <summary>This PC's claim is posted but does not decide yet (GitHub's list lags): pressing Start again looks again.</summary>
    public sealed record Pending : ClaimOutcome;

    /// <summary>The claim could not be made, for the reason given; nothing was decided.</summary>
    public sealed record Failed(string Why) : ClaimOutcome;
}
