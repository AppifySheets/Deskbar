using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The Claude inbox's poll (ClaudeInbox, part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-
// watch-design.md, "The flow" steps 6-9): which threads it takes, how it claims them on GitHub, what it does when another
// PC claimed first, and when it wakes a task that already holds a thread. The pure rules are InboxRulesTests'. GitHub is
// a fake here (Hub): it keeps each thread's comments, hands out comment ids in order and records every call.
public sealed class ClaudeInboxTests
{
    static readonly DateTimeOffset Made = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
    static readonly Guid ThisPc = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid OtherPc = Guid.Parse("22222222-2222-2222-2222-222222222222");
    static readonly IssueLink Issue3 = new("octo-org", "briefs", 3);
    static readonly IssueLink Pull5 = new("octo-org", "shop", 5, IssueKind.PullRequest);
    static readonly Guid Workspace = Guid.Parse("33333333-3333-3333-3333-333333333333");
    const string Me = "octo-me";
    const string Colleague = "octo-colleague";

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // A fake GitHub: the inbox's answers, each thread's comments, and a log of every call in order.
    sealed class Hub
    {
        long next = 1000;
        public List<string> Calls { get; } = [];
        public Result<IReadOnlyList<InboxThread>> Assigned { get; set; } = Result.Success<IReadOnlyList<InboxThread>>([]);
        public Dictionary<string, Result<IReadOnlyList<InboxThread>>> Intake { get; } = [];
        // Who the events say assigned this login: a person who is neither the thread's author nor the login, so a test can
        // tell the event's assigner from an assigner guessed out of the issue author or its comments.
        public const string Assigner = "dana";
        public Result<Maybe<string>> AssignedBy { get; set; } = Maybe.From(Assigner);
        public Dictionary<string, List<IssueComment>> Comments { get; } = [];
        // Another PC claims in the same minute: when this PC posts, a claim of the other PC lands just before it.
        public bool Race { get; set; }
        // Another PC claims a moment after this PC: its claim lands just after this PC's.
        public bool LateRival { get; set; }
        // GitHub lags: the look right after a post does not show this PC's new comment yet.
        public bool LagOnce { get; set; }
        long? hidden;

        public List<IssueComment> On(IssueLink link) =>
            Comments.TryGetValue(link.Key, out var list) ? list : Comments[link.Key] = [];

        // The login the other PC's claims are written under: this login when both PCs run on one account (the default),
        // another when a colleague's Deskbar races this one.
        public string RivalLogin { get; set; } = Me;

        // The author association GitHub shows on the claims the race makes: MEMBER, or CONTRIBUTOR for a login whose org
        // membership is private (both PCs on one such login).
        public string Association { get; set; } = "MEMBER";

        // What assigning this login to an intake issue answers: a success, or a 403 for a login without triage access.
        public Result AssignSelfAnswer { get; set; } = Result.Success();

        public IssueComment Claim(Guid pc, long id, string? association = null) =>
            new(id, pc == ThisPc ? Me : RivalLogin, InboxRules.ClaimBody(pc, Me, pc == ThisPc ? "THIS-PC" : "OTHER-PC"), $"https://example.test/c{id}", null, association ?? Association);

        public Task<Result<IReadOnlyList<InboxThread>>> AskAssigned()
        {
            Calls.Add("assigned");
            return Task.FromResult(Assigned);
        }

        public Task<Result<IReadOnlyList<InboxThread>>> AskIntake(string owner, string repo)
        {
            Calls.Add($"intake {owner}/{repo}");
            return Task.FromResult(Intake.TryGetValue($"{owner}/{repo}", out var answer) ? answer : Result.Success<IReadOnlyList<InboxThread>>([]));
        }

        public Task<Result<Maybe<string>>> AskAssignedBy(IssueLink link, string login)
        {
            Calls.Add($"assignedBy {link.Key} {login}");
            return Task.FromResult(AssignedBy);
        }

        public Task<Result<IssueFacts>> Look(IssueLink link)
        {
            Calls.Add($"look {link.Key}");
            var comments = On(link).Where(c => c.Id != hidden).ToArray();
            hidden = null;
            return Task.FromResult(Result.Success(new IssueFacts(false, "", comments)));
        }

        // Runs when this PC posts its claim, before the claim is written: something that happens on the board while the
        // claim's calls are out (a click on the Start a Deskbar task button, final review of PR 2, M6).
        public Action? OnPost { get; set; }

        public Task<Result<long>> Post(IssueLink link, string body)
        {
            Calls.Add($"post {link.Key}");
            OnPost?.Invoke();
            if (PostFails) return Task.FromResult(Result.Failure<long>("HTTP 502: Bad Gateway"));
            if (Race) On(link).Add(Claim(OtherPc, next));
            var mine = new IssueComment(next + 1, Me, body, $"https://example.test/c{next + 1}", null, Association);
            next += 10;
            On(link).Add(mine);
            if (LateRival) On(link).Add(Claim(OtherPc, mine.Id + 1));
            hidden = LagOnce ? mine.Id : null;
            LagOnce = false;
            return Task.FromResult(Result.Success(mine.Id));
        }

        public Task<Result> Delete(string owner, string repo, long id)
        {
            Calls.Add($"delete {id}");
            Comments.Values.ToList().ForEach(list => list.RemoveAll(c => c.Id == id));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> AssignSelf(IssueLink link, string login)
        {
            Calls.Add($"assignSelf {link.Key}");
            return Task.FromResult(AssignSelfAnswer);
        }

        public Task<Result> UnassignSelf(IssueLink link, string login)
        {
            Calls.Add($"unassignSelf {link.Key}");
            return Task.FromResult(Result.Success());
        }

        // What reading a thread answers for Start's claim (GitHubCli.Thread): by default labelled `claude` and assigned to
        // this login alone, so the claim posts without assigning (an intake test empties the assignees).
        public ThreadFacts Facts { get; set; } = new("Which shop does the brief mean?", "Is it the shop in the brief or the old one?",
            Colleague, "MEMBER", true, ["claude"], [Me]);

        // A post or a read that fails the way gh does.
        public bool PostFails { get; set; }
        public bool ReadFails { get; set; }

        public Task<Result<ThreadFacts>> Read(IssueLink link)
        {
            Calls.Add($"read {link.Key}");
            return Task.FromResult(ReadFails ? Result.Failure<ThreadFacts>("HTTP 404: Not Found") : Result.Success(Facts));
        }
    }

    sealed class Inbox : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public Hub GitHub { get; } = new();
        public InboxPlace Place { get; set; } = new(Workspace, @"C:\repos\briefs");
        public List<string> IntakeRepos { get; } = [];
        public HashSet<string> LeftAlone { get; } = [];
        public List<(TaskItem Task, string Folder)> Starts { get; } = [];
        public List<string> Placed { get; } = [];
        public List<WatchNudge> Nudges { get; } = [];
        public List<string> Traces { get; } = [];
        public TaskService Tasks { get; }
        public ClaudeInbox Poll { get; }

        // `sole`: this PC is the login's main PC since MainSince, the only one that claims (Deskbar task ee1dd4d3).
        public Inbox(Func<TaskBoard, TaskBoard>? arrange = null, Action<Hub>? hub = null, bool sole = false)
        {
            Clock.AdvanceTo(Made.UtcTicks);
            hub?.Invoke(GitHub);
            Tasks = new TaskService(new MemoryStore { Stored = arrange?.Invoke(TaskBoard.Empty) ?? TaskBoard.Empty }, () => Clock.Now);
            Tasks.Load();
            Tasks.WatchNudges.Subscribe(Nudges.Add);
            Poll = new ClaudeInbox(Tasks, GitHub.AskAssigned, GitHub.AskIntake, GitHub.AskAssignedBy, GitHub.Look, GitHub.Post,
                GitHub.Delete, GitHub.AssignSelf, GitHub.UnassignSelf, () => Task.FromResult(Result.Success(Me)), ThisPc, "THIS-PC",
                () => IntakeRepos, repos =>
                {
                    Placed.Add(repos[0]);
                    return Place;
                },
                () => LeftAlone, key => LeftAlone.Add(key), (task, folder) => Starts.Add((task, folder)),
                Clock, Scheduler.Immediate, trace: Traces.Add, read: GitHub.Read,
                mainSince: () => sole ? Maybe.From(MainSince) : Maybe<DateTimeOffset>.None);
        }

        // The first tick runs at once; this lets it (and anything it scheduled) happen.
        public void First() => Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        public void Next() => Clock.AdvanceBy(ClaudeInbox.Every.Ticks);

        public void Dispose() => Poll.Dispose();
    }

    static InboxThread Thread(IssueLink link, DateTimeOffset updated, bool intake = false, string author = Colleague, string association = "MEMBER") =>
        new(link, "Which shop does the brief mean?", "Is it the shop in the brief or the old one?", author, association, updated, intake);

    static Result<IReadOnlyList<InboxThread>> Threads(params InboxThread[] threads) => Result.Success<IReadOnlyList<InboxThread>>(threads);

    // A board with one open task holding the thread on the given side.
    // A closed holder is one an older build closed (TaskIssue.HeardClosed unset): a task closed since hears its thread itself
    // (TaskBoard.HearsAfterClose, ClosedTaskReawakensTests), and the inbox leaves the thread to it.
    static Func<TaskBoard, TaskBoard> Holding(IssueLink link, IssueSide side, bool closed = false) => board =>
    {
        var made = board.AddNote("Holder", Maybe<Guid>.None, Made - TimeSpan.FromDays(1), Guid.NewGuid()).Value;
        var held = made.Board.AddIssue(made.Task.Id, link, side, Made - TimeSpan.FromDays(1)).Value;
        if (!closed) return held;
        var shut = held.Close(made.Task.Id, Made - TimeSpan.FromHours(2), stoppingClaude: true, anyway: true).Value;
        return shut.RememberIssue(made.Task.Id, shut.Tasks.Single(t => t.Id == made.Task.Id).Issues.Single() with { HeardClosed = false }).Value;
    };

    static IReadOnlyList<TaskItem> Taking(Inbox inbox, IssueLink link) =>
        inbox.Tasks.Board.Tasks.Where(t => t.Issues.Any(i => i.Link.Key == link.Key && i.Side == IssueSide.Picked)).ToArray();

    [Fact]
    public void First_tick_takes_an_assigned_thread()
    {
        using var inbox = new Inbox(hub: h => h.Assigned = Threads(Thread(Issue3, Made)));
        inbox.First();
        var task = Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Equal("briefs issue #3 Which shop does the brief mean?", task.Title);
        Assert.Equal(IssueSide.Picked, Assert.Single(task.Issues).Side);
        Assert.Equal(Maybe.From(Workspace), task.WorkspaceId);
        Assert.Equal(Assignee.Claude, task.Assignee);
        Assert.Contains(Issue3.Url, task.Description);
        Assert.Contains(Hub.Assigner, task.Description);
        Assert.Contains("Is it the shop in the brief or the old one?", task.Description);
        // The first line names the assigner on the assigned event, not the issue's author (Colleague).
        Assert.Contains(task.Comments, c => c.Markdown.Contains($"{Hub.Assigner} assigned [briefs issue #3]({Issue3.Url}) to your Claude."));
        Assert.DoesNotContain(task.Comments, c => c.Markdown.Contains($"{Colleague} assigned"));
        Assert.Equal(Maybe.From(ThisPc), InboxRules.ClaimOf(Assert.Single(inbox.GitHub.On(Issue3)).Body));
        var start = Assert.Single(inbox.Starts);
        Assert.Equal(task.Id, start.Task.Id);
        Assert.Equal(@"C:\repos\briefs", start.Folder);
        Assert.Equal(["octo-org/briefs"], inbox.Placed);
        Assert.Empty(inbox.Nudges);
    }

    // A companion issue lives in a tasks-only repository; its hidden repo line names the code repository the task belongs to.
    [Fact]
    public void A_companion_issue_is_placed_by_its_code_repository()
    {
        var companion = new IssueLink("o", "site-tasks", 4);
        using var inbox = new Inbox(hub: h => h.Assigned = Threads(Thread(companion, Made) with { Body = "Brief.\n\n<!-- deskbar:task 11111111-1111-1111-1111-111111111111 -->\n<!-- deskbar:repo o/site -->\n" }));
        inbox.First();
        Assert.Equal(["o/site"], inbox.Placed);
        Assert.Equal(Maybe.From(Workspace), Assert.Single(inbox.Tasks.Board.Tasks).WorkspaceId);
    }

    [Fact]
    public void Losing_claim_withdraws()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.Race = true;
        });
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.Contains(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal));
        Assert.Equal(Maybe.From(OtherPc), InboxRules.ClaimOf(Assert.Single(inbox.GitHub.On(Issue3)).Body));
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
        Assert.Empty(inbox.Starts);
        inbox.GitHub.Calls.Clear();
        inbox.Next();
        Assert.Equal(["assigned"], inbox.GitHub.Calls);
        Assert.Empty(inbox.Tasks.Board.Tasks);
    }

    [Fact]
    public void Another_pcs_claim_already_there_is_left_without_posting()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.On(Issue3).Add(h.Claim(OtherPc, 7));
        });
        inbox.First();
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal) || c.StartsWith("delete ", StringComparison.Ordinal));
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
        Assert.Empty(inbox.Tasks.Board.Tasks);
    }

    [Fact]
    public void Own_asking_task_does_not_count()
    {
        using var inbox = new Inbox(Holding(Pull5, IssueSide.Asked), h => h.Assigned = Threads(Thread(Pull5, Made, author: Me)));
        inbox.First();
        Assert.Equal(2, inbox.Tasks.Board.Tasks.Count);
        Assert.Single(Taking(inbox, Pull5));
        Assert.Empty(inbox.Nudges);
    }

    [Fact]
    public void No_clone_assigns_the_person_and_does_not_retake()
    {
        using var inbox = new Inbox(hub: h => h.Assigned = Threads(Thread(Issue3, Made)));
        inbox.Place = new InboxPlace(Maybe<Guid>.None, Maybe<string>.None);
        inbox.First();
        var task = Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Equal(Assignee.Me, task.Assignee);
        Assert.Empty(inbox.Starts);
        inbox.GitHub.Assigned = Threads(Thread(Issue3, Made + TimeSpan.FromSeconds(5)));
        inbox.Next();
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Empty(inbox.Nudges);
    }

    // The holder (Holding) closed at Made - 2h.
    static readonly DateTimeOffset HolderClosed = Made - TimeSpan.FromHours(2);

    // A colleague asked again after the close: one new task, related to the closed one, whose comment watch starts at the
    // close, so that question (written before this take) reaches the new session on the watch's first look.
    [Fact]
    public void Closed_holder_with_a_new_question_takes_again_related_from_the_close()
    {
        using var inbox = new Inbox(Holding(Issue3, IssueSide.Picked, closed: true), h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.On(Issue3).Add(new IssueComment(60, Colleague, "One more: the old shop too?", "https://example.test/c60", Made - TimeSpan.FromHours(1), "MEMBER"));
        });
        var closed = Assert.Single(inbox.Tasks.Board.Tasks);
        inbox.First();
        var taken = Assert.Single(inbox.Tasks.Board.Tasks, t => t.Id != closed.Id);
        Assert.True(taken.IsOpen);
        Assert.Contains(closed.Id, taken.Related);
        Assert.Equal(HolderClosed, Assert.Single(taken.Issues, i => i.Side == IssueSide.Picked).Since);
        Assert.Single(inbox.Starts);
    }

    // updated_at moved after the close, but only a bot spoke: nothing is taken, nothing posted, and the same move costs
    // no call on the next tick.
    [Fact]
    public void Closed_holder_with_only_a_bot_comment_since_is_not_taken_again()
    {
        using var inbox = new Inbox(Holding(Issue3, IssueSide.Picked, closed: true), h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.On(Issue3).Add(new IssueComment(60, "ci[bot]", "Build passed.", "https://example.test/c60", Made - TimeSpan.FromHours(1), "NONE", Bot: true));
        });
        inbox.First();
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
        Assert.Empty(inbox.Starts);
        inbox.GitHub.Calls.Clear();
        inbox.Next();
        Assert.Equal(["assigned"], inbox.GitHub.Calls);
        Assert.Single(inbox.Tasks.Board.Tasks);
    }

    // Two PCs on one login whose org membership is private: every claim reads CONTRIBUTOR. The rival's lower claim still
    // counts (it is under this login), so this PC loses: it deletes its claim and makes no task.
    [Fact]
    public void Same_login_rival_with_an_untrusted_association_still_wins()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.Association = "CONTRIBUTOR";
            h.Race = true;
        });
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.Contains(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal));
        Assert.Equal(Maybe.From(OtherPc), InboxRules.ClaimOf(Assert.Single(inbox.GitHub.On(Issue3)).Body));
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
    }

    // PC 2's look before posting sees PC 1's claim under the same login, untrusted by association: it does not post and
    // leaves the thread.
    [Fact]
    public void Same_login_claim_with_an_untrusted_association_seen_before_posting_is_left()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.On(Issue3).Add(h.Claim(OtherPc, 7, "CONTRIBUTOR"));
        });
        inbox.First();
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal) || c.StartsWith("delete ", StringComparison.Ordinal));
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
        Assert.Empty(inbox.Tasks.Board.Tasks);
    }

    // A bot assigning the login on a held thread wakes nothing: the arrival passes the person gate first (one events
    // call), and the refusal is remembered.
    [Fact]
    public void A_bots_assignment_of_a_held_thread_does_not_wake_it()
    {
        using var inbox = new Inbox(Holding(Pull5, IssueSide.Author), h => h.Assigned = Threads(Thread(Pull5, Made)));
        inbox.First();
        // Priming asks nobody.
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("assignedBy ", StringComparison.Ordinal));
        inbox.GitHub.Assigned = Threads();
        inbox.Next();
        inbox.GitHub.AssignedBy = Maybe<string>.None;
        inbox.GitHub.Assigned = Threads(Thread(Pull5, Made + TimeSpan.FromMinutes(2)));
        inbox.GitHub.Calls.Clear();
        inbox.Next();
        Assert.Empty(inbox.Nudges);
        Assert.Equal(["assigned", $"assignedBy {Pull5.Key} {Me}"], inbox.GitHub.Calls);
        inbox.GitHub.Calls.Clear();
        inbox.Next();
        Assert.Equal(["assigned"], inbox.GitHub.Calls);
        Assert.Empty(inbox.Nudges);
    }

    // The person gate's CALL failing (not a None answer) must not lose the wake: the key stays out of `seen`, so the next
    // tick treats the thread as an arrival again, and nothing is cached as refused.
    [Fact]
    public void A_failed_gate_call_does_not_lose_the_wake()
    {
        using var inbox = new Inbox(Holding(Pull5, IssueSide.Author), h => h.Assigned = Threads(Thread(Pull5, Made)));
        inbox.First();
        inbox.GitHub.Assigned = Threads();
        inbox.Next();
        inbox.GitHub.Assigned = Threads(Thread(Pull5, Made + TimeSpan.FromMinutes(2)));
        inbox.GitHub.AssignedBy = Result.Failure<Maybe<string>>("offline");
        inbox.Next();
        Assert.Empty(inbox.Nudges);
        inbox.GitHub.AssignedBy = Maybe.From(Hub.Assigner);
        inbox.Next();
        Assert.Single(inbox.Nudges);
    }

    // Only a refusal (HTTP 403, 404, 422) of the self-assignment is remembered; any other failure is tried again.
    [Theory]
    [InlineData("HTTP 403", 1)]
    [InlineData("HTTP 404: Not Found", 1)]
    [InlineData("HTTP 422", 1)]
    [InlineData("HTTP 502 bad gateway", 2)]
    [InlineData("timed out", 2)]
    public void Only_a_refused_self_assignment_is_cached(string error, int expectedAttempts)
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Intake["octo-org/briefs"] = Threads(Thread(Issue3, Made, intake: true));
            h.AssignSelfAnswer = Result.Failure(error);
        });
        inbox.IntakeRepos.Add("octo-org/briefs");
        inbox.First();
        inbox.Next();
        Assert.Equal(expectedAttempts, inbox.GitHub.Calls.Count(c => c == $"assignSelf {Issue3.Key}"));
    }

    // An intake issue this login cannot be assigned to (a 403) is remembered at its updated_at: no look and POST a minute.
    [Fact]
    public void Intake_issue_that_cannot_be_self_assigned_is_not_retried_until_it_moves()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Intake["octo-org/briefs"] = Threads(Thread(Issue3, Made, intake: true));
            h.AssignSelfAnswer = Result.Failure("HTTP 403");
        });
        inbox.IntakeRepos.Add("octo-org/briefs");
        inbox.First();
        Assert.Contains($"assignSelf {Issue3.Key}", inbox.GitHub.Calls);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
        inbox.GitHub.Calls.Clear();
        inbox.Next();
        Assert.Equal(["assigned", "intake octo-org/briefs"], inbox.GitHub.Calls);
        inbox.GitHub.Intake["octo-org/briefs"] = Threads(Thread(Issue3, Made + TimeSpan.FromMinutes(5), intake: true));
        inbox.GitHub.Calls.Clear();
        inbox.Next();
        Assert.Contains($"assignSelf {Issue3.Key}", inbox.GitHub.Calls);
        Assert.Empty(inbox.Tasks.Board.Tasks);
    }

    [Fact]
    public void Closed_holder_without_new_activity_is_skipped()
    {
        using var inbox = new Inbox(Holding(Issue3, IssueSide.Picked, closed: true), h => h.Assigned = Threads(Thread(Issue3, Made - TimeSpan.FromHours(3))));
        inbox.First();
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Equal(["assigned"], inbox.GitHub.Calls);
    }

    [Fact]
    public void Wake_once_per_arrival()
    {
        using var inbox = new Inbox(Holding(Pull5, IssueSide.Author), h => h.Assigned = Threads(Thread(Pull5, Made)));
        var holder = Assert.Single(inbox.Tasks.Board.Tasks);
        inbox.First();
        // The first answer of a run only primes the memory (First_answer_after_start_wakes_nothing).
        Assert.Empty(inbox.Nudges);
        inbox.GitHub.Assigned = Threads();
        inbox.Next();
        inbox.GitHub.Assigned = Threads(Thread(Pull5, Made + TimeSpan.FromMinutes(2)));
        inbox.Next();
        var nudge = Assert.Single(inbox.Nudges);
        Assert.Equal(holder.Id, nudge.TaskId);
        Assert.True(nudge.StartsNew);
        Assert.True(nudge.ReachesDone);
        Assert.Contains($"[shop PR #5]({Pull5.Url})", nudge.Text);
        Assert.Contains("was assigned to your Claude again", nudge.Text);
        inbox.Next();
        Assert.Single(inbox.Nudges);
    }

    // The memory of what is in the inbox lives in this object only, so after an app restart every held, still-assigned
    // thread would look newly arrived and start a session (even for a Done task). The first good answer of a run primes
    // the memory instead. Trade-off: a bare re-assignment made while Deskbar was off wakes nothing; comments written
    // meanwhile still arrive through the comment watch, which counts from Since.
    [Fact]
    public void First_answer_after_start_wakes_nothing()
    {
        using var inbox = new Inbox(Holding(Pull5, IssueSide.Author), h => h.Assigned = Threads(Thread(Pull5, Made)));
        inbox.First();
        Assert.Empty(inbox.Nudges);
        inbox.GitHub.Assigned = Threads();
        inbox.Next();
        Assert.Empty(inbox.Nudges);
        inbox.GitHub.Assigned = Threads(Thread(Pull5, Made + TimeSpan.FromMinutes(2)));
        inbox.Next();
        Assert.Single(inbox.Nudges);
    }

    // A comment moves the thread's updated_at, but the comment watch already delivers it: waking the task again with
    // "assigned to your Claude" for every comment would wake it twice per comment. Only a thread coming back into the
    // inbox (assigned again after it left) is a new assignment.
    [Fact]
    public void A_comment_on_a_held_thread_does_not_wake_it_again_but_a_new_assignment_does()
    {
        using var inbox = new Inbox(Holding(Pull5, IssueSide.Author), h => h.Assigned = Threads(Thread(Pull5, Made)));
        inbox.First();
        inbox.GitHub.Assigned = Threads(Thread(Pull5, Made + TimeSpan.FromMinutes(1)));
        inbox.Next();
        Assert.Empty(inbox.Nudges);
        inbox.GitHub.Assigned = Threads();
        inbox.Next();
        inbox.GitHub.Assigned = Threads(Thread(Pull5, Made + TimeSpan.FromMinutes(3)));
        inbox.Next();
        Assert.Single(inbox.Nudges);
    }

    // The claim this PC posts moves the thread's updated_at, and on the next tick the thread is on the new task: that is
    // the assignment the task was made for, not a new one.
    [Fact]
    public void A_thread_just_taken_does_not_wake_its_new_task()
    {
        using var inbox = new Inbox(hub: h => h.Assigned = Threads(Thread(Issue3, Made)));
        inbox.First();
        inbox.GitHub.Assigned = Threads(Thread(Issue3, Made + TimeSpan.FromSeconds(2)));
        inbox.Next();
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Empty(inbox.Nudges);
    }

    [Fact]
    public void A_failed_inbox_answer_does_not_wake_held_threads_again()
    {
        using var inbox = new Inbox(Holding(Pull5, IssueSide.Author), h => h.Assigned = Threads(Thread(Pull5, Made)));
        inbox.First();
        inbox.GitHub.Assigned = Result.Failure<IReadOnlyList<InboxThread>>("offline");
        inbox.Next();
        inbox.GitHub.Assigned = Threads(Thread(Pull5, Made));
        inbox.Next();
        Assert.Empty(inbox.Nudges);
        // Back after the failure: the thread never left, so it has not arrived anew.
        inbox.GitHub.Assigned = Threads();
        inbox.Next();
        inbox.GitHub.Assigned = Threads(Thread(Pull5, Made));
        inbox.Next();
        Assert.Single(inbox.Nudges);
    }

    [Fact]
    public void Intake_issue_is_assigned_then_claimed()
    {
        using var inbox = new Inbox(hub: h => h.Intake["octo-org/briefs"] = Threads(Thread(Issue3, Made, intake: true)));
        inbox.IntakeRepos.Add("octo-org/briefs");
        inbox.First();
        var calls = inbox.GitHub.Calls;
        Assert.True(calls.IndexOf($"assignSelf {Issue3.Key}") < calls.IndexOf($"post {Issue3.Key}"));
        Assert.True(calls.IndexOf($"assignSelf {Issue3.Key}") >= 0);
        Assert.DoesNotContain(calls, c => c.StartsWith("assignedBy ", StringComparison.Ordinal));
        Assert.Single(inbox.Tasks.Board.Tasks);
    }

    [Fact]
    public void Intake_issue_lost_to_a_rival_login_is_unassigned()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Intake["octo-org/briefs"] = Threads(Thread(Issue3, Made, intake: true));
            h.RivalLogin = "octo-rival";
            h.Race = true;
        });
        inbox.IntakeRepos.Add("octo-org/briefs");
        inbox.First();
        Assert.Contains($"unassignSelf {Issue3.Key}", inbox.GitHub.Calls);
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
    }

    // Two PCs on ONE login share the assignee: the loser must not take the winner's assignment away.
    [Fact]
    public void Intake_issue_lost_to_another_pc_of_the_same_login_stays_assigned()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Intake["octo-org/briefs"] = Threads(Thread(Issue3, Made, intake: true));
            h.Race = true;
        });
        inbox.IntakeRepos.Add("octo-org/briefs");
        inbox.First();
        Assert.DoesNotContain($"unassignSelf {Issue3.Key}", inbox.GitHub.Calls);
        Assert.Contains(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal));
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
    }

    // An own claim whose author association is not trusted (private org membership shows as CONTRIBUTOR) is still this
    // PC's: with no rival it counts, instead of leaving the thread Unseen for good.
    [Fact]
    public void Own_claim_with_an_untrusted_association_and_no_rival_is_taken()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.On(Issue3).Add(h.Claim(ThisPc, 7, "CONTRIBUTOR"));
        });
        inbox.First();
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
    }

    [Fact]
    public void Intake_issue_from_a_stranger_is_not_taken()
    {
        using var inbox = new Inbox(hub: h => h.Intake["octo-org/briefs"] = Threads(Thread(Issue3, Made, intake: true, association: "NONE")));
        inbox.IntakeRepos.Add("octo-org/briefs");
        inbox.First();
        Assert.Equal(["assigned", "intake octo-org/briefs"], inbox.GitHub.Calls);
        Assert.Empty(inbox.Tasks.Board.Tasks);
    }

    [Fact]
    public void Bot_assignment_is_not_taken()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.AssignedBy = Maybe<string>.None;
        });
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
        // Asked once per thread and updated_at: the same thread a minute later costs no second events call.
        inbox.GitHub.Calls.Clear();
        inbox.Next();
        Assert.Equal(["assigned"], inbox.GitHub.Calls);
    }

    [Fact]
    public void Own_claim_not_seen_yet_waits_and_does_not_post_twice()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.LagOnce = true;
        });
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal));
        inbox.Next();
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Single(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
        Assert.Single(inbox.GitHub.On(Issue3));
    }

    // The look after posting shows another PC's claim but not this PC's own, which was posted first (a lower id): the
    // other claim is not the earliest, so this PC neither gives up nor takes, and the next look settles it.
    [Fact]
    public void A_later_rival_claim_seen_before_own_claim_shows_does_not_make_this_pc_give_up()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.LateRival = true;
            h.LagOnce = true;
        });
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.Empty(inbox.LeftAlone);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal));
        inbox.Next();
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Single(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_pull_request_takes_the_askers_newest_comment_as_the_question()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Pull5, Made, author: Me));
            // The asker assigns the pull request, then comments the question: the event's assigner is the comment's author.
            h.AssignedBy = Maybe.From(Colleague);
            h.On(Pull5).Add(new IssueComment(50, Colleague, TaskIssues.AskerMarker + "\nWhy does the cart round down?", "https://example.test/c50", null, "MEMBER"));
        });
        inbox.First();
        var task = Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Contains("Why does the cart round down?", task.Description);
        Assert.DoesNotContain(TaskIssues.AskerMarker, task.Description);
        Assert.Contains(task.Comments, c => c.Markdown.StartsWith($"{Colleague} assigned [shop PR #5]", StringComparison.Ordinal));
    }

    // START'S CLAIM (task issue spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button" step 4): a task the
    // Start a Deskbar task button made waits, Unclaimed, until the person presses Start; Start then runs the inbox's own claim
    // steps through ClaimForStart. These tests run it the way the app does: after the first tick has learnt the login.

    // A board whose one task holds Issue3 as Picked and carries Unclaimed, as a click on the button leaves it.
    static Func<TaskBoard, TaskBoard> ClickMade() => board =>
    {
        var held = Holding(Issue3, IssueSide.Picked)(board);
        return held.SetUnclaimed(held.Tasks.Single().Id, on: true).Value;
    };

    // ClaimForStart, run to its answer: the claim's calls run on the test clock, so it moves a second.
    static ClaimOutcome ClaimForStart(Inbox inbox)
    {
        var claim = inbox.Poll.ClaimForStart(inbox.Tasks.Board.Tasks.Single().Id, Issue3);
        inbox.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.True(claim.IsCompleted);
        return claim.Result;
    }

    [Fact]
    public void Claim_for_start_wins_when_this_pc_is_first()
    {
        using var inbox = new Inbox(ClickMade());
        inbox.First();
        inbox.GitHub.Calls.Clear();

        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        // Assigned to this login already: read, the look before posting, the claim, the look after it. No assignment.
        Assert.Equal(["read octo-org/briefs#3", "look octo-org/briefs#3", "post octo-org/briefs#3", "look octo-org/briefs#3"], inbox.GitHub.Calls);
        Assert.Equal(Maybe.From(ThisPc), InboxRules.ClaimOf(Assert.Single(inbox.GitHub.On(Issue3)).Body));
        Assert.Empty(inbox.LeftAlone);
    }

    [Fact]
    public void Claim_for_start_loses_to_an_earlier_claim_and_withdraws()
    {
        using var inbox = new Inbox(ClickMade(), h =>
        {
            // An intake issue a colleague's Deskbar claims in the same minute: their claim lands just before this PC's.
            h.Facts = h.Facts with { Assignees = [] };
            h.Race = true;
            h.RivalLogin = Colleague;
        });
        inbox.First();
        inbox.GitHub.Calls.Clear();

        Assert.Equal(new ClaimOutcome.Lost(Colleague), ClaimForStart(inbox));
        // As the inbox's own loss: this PC's claim deleted, its self-assignment taken back, the thread left alone here.
        Assert.Equal(Maybe.From(OtherPc), InboxRules.ClaimOf(Assert.Single(inbox.GitHub.On(Issue3)).Body));
        Assert.Contains(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal));
        Assert.Contains("unassignSelf octo-org/briefs#3", inbox.GitHub.Calls);
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
    }

    [Fact]
    public void Claim_for_start_on_an_intake_issue_assigns_this_login_first()
    {
        using var inbox = new Inbox(ClickMade(), h => h.Facts = h.Facts with { Assignees = [] });
        inbox.First();
        inbox.GitHub.Calls.Clear();

        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        Assert.Equal(["read octo-org/briefs#3", "look octo-org/briefs#3", "assignSelf octo-org/briefs#3", "post octo-org/briefs#3", "look octo-org/briefs#3"],
            inbox.GitHub.Calls);
        Assert.DoesNotContain("unassignSelf octo-org/briefs#3", inbox.GitHub.Calls);
    }

    // The claim is all ClaimForStart does: Start starts the session itself once the claim is won. No task is made (the
    // click made it), none is started and none is woken, and the inbox's next tick still leaves the thread to that task.
    [Fact]
    public void Claim_for_start_never_takes_or_starts()
    {
        using var inbox = new Inbox(ClickMade(), h => h.Assigned = Threads(Thread(Issue3, Made)));
        inbox.First();
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));

        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        inbox.Next();

        var task = Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.True(task.Unclaimed);
        Assert.Empty(inbox.Starts);
        Assert.Empty(inbox.Nudges);
        Assert.Single(inbox.GitHub.On(Issue3));
    }

    // Review of Task 5, finding 1: the claim's own self-assignment puts the intake issue in the assigned list on the next
    // tick. That is no new assignment, so it must not wake the task Start has just started ("assigned again"), nor take it.
    [Fact]
    public void A_won_claim_for_start_does_not_wake_its_task_when_the_thread_shows_as_assigned()
    {
        using var inbox = new Inbox(ClickMade(), h => h.Facts = h.Facts with { Assignees = [] });
        inbox.First();
        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        // What Start does on Won, then GitHub lists the thread as assigned to this login.
        Assert.True(inbox.Tasks.Claimed(inbox.Tasks.Board.Tasks.Single().Id).IsSuccess);
        inbox.GitHub.Assigned = Threads(Thread(Issue3, Made.AddMinutes(1)));
        inbox.Next();

        Assert.Empty(inbox.Nudges);
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Single(inbox.GitHub.On(Issue3));
    }

    // Final review of PR 2, M7: the won claim's seen mark must survive a tick whose assigned list does not show the thread
    // yet (a tick in flight when the claim won, or a list lagging behind the claim's self-assignment). Before, that tick
    // overwrote `seen` without the thread, and the next tick that listed it counted it as an arrival and woke the task.
    [Fact]
    public void A_won_claim_for_start_wakes_nothing_after_a_tick_that_does_not_list_the_thread_yet()
    {
        using var inbox = new Inbox(ClickMade(), h => h.Facts = h.Facts with { Assignees = [] });
        inbox.First();
        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        Assert.True(inbox.Tasks.Claimed(inbox.Tasks.Board.Tasks.Single().Id).IsSuccess);
        // The assigned list lags: still empty on the next tick.
        inbox.Next();
        // Then it lists the thread, and again a tick later.
        inbox.GitHub.Assigned = Threads(Thread(Issue3, Made.AddMinutes(1)));
        inbox.Next();
        inbox.Next();

        Assert.Empty(inbox.Nudges);
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.Single(inbox.GitHub.On(Issue3));
    }

    // Re-review R1: a Start claim won on the posts-false road (the thread assigned to a colleague since the click) touched
    // nothing on GitHub, so it must not mark the thread as seen: a later genuine assignment to this login wakes the task.
    [Fact]
    public void A_won_claim_for_start_on_a_colleagues_thread_still_hears_a_later_assignment()
    {
        using var inbox = new Inbox(ClickMade(), h => h.Facts = h.Facts with { Assignees = [Colleague] });
        inbox.First();
        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        Assert.Empty(inbox.GitHub.On(Issue3));
        Assert.True(inbox.Tasks.Claimed(inbox.Tasks.Board.Tasks.Single().Id).IsSuccess);
        inbox.Next();
        // Later a person assigns the thread to this login.
        inbox.GitHub.Assigned = Threads(Thread(Issue3, Made.AddMinutes(5)));
        inbox.Next();

        var nudge = Assert.Single(inbox.Nudges);
        Assert.Equal(inbox.Tasks.Board.Tasks.Single().Id, nudge.TaskId);
    }

    // Final review of PR 2, M6: a click on the button lands while the inbox's claim is out (between the look and the claim
    // winning). The inbox looks the holder up again before its take, so the click's task is the only one, and nothing is
    // started; the claim it won stays on the thread for Start to find.
    [Fact]
    public void A_click_landing_during_an_inbox_claim_gives_one_task()
    {
        using var inbox = new Inbox(hub: h => h.Assigned = Threads(Thread(Issue3, Made)));
        inbox.GitHub.OnPost = () => inbox.Tasks.TakeClicked(Thread(Issue3, Made), inbox.Place, Maybe<Guid>.None, unclaimed: true);

        inbox.First();

        var task = Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.True(task.Unclaimed);
        Assert.Empty(inbox.Starts);
        Assert.Equal(Maybe.From(ThisPc), InboxRules.ClaimOf(Assert.Single(inbox.GitHub.On(Issue3)).Body));
        // Start pressed on the click's task finds this PC's claim the earliest and wins without posting again.
        inbox.GitHub.Calls.Clear();
        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
    }

    // A thread no longer the inbox's to give (assigned to someone else since the click): nobody claims it, so nothing is
    // posted or assigned, and with no claim on it the start goes ahead.
    [Fact]
    public void Claim_for_start_on_a_thread_assigned_elsewhere_posts_nothing_and_wins()
    {
        using var inbox = new Inbox(ClickMade(), h => h.Facts = h.Facts with { Assignees = [Colleague] });
        inbox.First();
        inbox.GitHub.Calls.Clear();

        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        Assert.Equal(["read octo-org/briefs#3", "look octo-org/briefs#3"], inbox.GitHub.Calls);
        Assert.Empty(inbox.GitHub.On(Issue3));
    }

    // Another PC's claim already on an intake issue: Lost, naming the login it is written under, with nothing posted.
    [Fact]
    public void Claim_for_start_finds_another_pcs_claim_and_loses_without_posting()
    {
        using var inbox = new Inbox(ClickMade(), h =>
        {
            h.Facts = h.Facts with { Assignees = [] };
            h.RivalLogin = Colleague;
            h.On(Issue3).Add(h.Claim(OtherPc, 7));
        });
        inbox.First();

        Assert.Equal(new ClaimOutcome.Lost(Colleague), ClaimForStart(inbox));
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal) || c.StartsWith("delete ", StringComparison.Ordinal));
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
    }

    // Review of Deskbar task 443a40f4: a colleague took the intake issue between the click and the press (assigned
    // themselves and claimed). It is no longer this login's to give, so their claim still stops Start, with nothing posted.
    [Fact]
    public void Claim_for_start_loses_to_a_colleague_who_took_the_intake_issue_since_the_click()
    {
        using var inbox = new Inbox(ClickMade(), h =>
        {
            h.Facts = h.Facts with { Assignees = [Colleague] };
            h.RivalLogin = Colleague;
            h.On(Issue3).Add(h.Claim(OtherPc, 7));
        });
        inbox.First();

        Assert.Equal(new ClaimOutcome.Lost(Colleague), ClaimForStart(inbox));
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
    }

    // Deskbar task 443a40f4: a thread assigned to this login by name is this person's to answer, whoever else it is
    // assigned to. A colleague's claim on it (the other assignee's PC was faster) does not stop Start: it posts its own claim
    // and wins, and nothing of the colleague's is touched.
    [Fact]
    public void Claim_for_start_on_a_thread_assigned_to_this_login_ignores_a_colleagues_claim()
    {
        using var inbox = new Inbox(ClickMade(), h =>
        {
            h.Facts = h.Facts with { Assignees = [Colleague, Me] };
            h.RivalLogin = Colleague;
            h.On(Issue3).Add(h.Claim(OtherPc, 7));
        });
        inbox.First();

        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        Assert.Contains($"post {Issue3.Key}", inbox.GitHub.Calls);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal) || c.StartsWith("unassignSelf ", StringComparison.Ordinal));
        Assert.DoesNotContain(Issue3.Key, inbox.LeftAlone);
    }

    // GitHub lags after the post: Pending. Start pressed again looks, finds the claim posted the first time and wins,
    // without posting a second one.
    [Fact]
    public void Claim_for_start_pending_then_won_posts_once()
    {
        using var inbox = new Inbox(ClickMade(), h => h.LagOnce = true);
        inbox.First();

        Assert.IsType<ClaimOutcome.Pending>(ClaimForStart(inbox));
        Assert.IsType<ClaimOutcome.Won>(ClaimForStart(inbox));
        Assert.Single(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
        Assert.Single(inbox.GitHub.On(Issue3));
    }

    // A read or a post that fails is Failed, naming gh's error; the task keeps its mark, so Start can try again.
    [Theory]
    [InlineData(true, false, "HTTP 404")]
    [InlineData(false, true, "HTTP 502")]
    public void Claim_for_start_fails_on_a_failed_read_or_post(bool readFails, bool postFails, string error)
    {
        using var inbox = new Inbox(ClickMade(), h =>
        {
            h.ReadFails = readFails;
            h.PostFails = postFails;
        });
        inbox.First();

        var failed = Assert.IsType<ClaimOutcome.Failed>(ClaimForStart(inbox));
        Assert.Contains(error, failed.Why);
        Assert.True(inbox.Tasks.Board.Tasks.Single().Unclaimed);
        Assert.Empty(inbox.LeftAlone);
        Assert.Empty(inbox.Starts);
    }

    // MAIN PC AND CLAIMS LEFT OVER FROM BEFORE (Deskbar task ee1dd4d3, stock PR 754). Another PC of this login claimed the
    // thread before this PC was made the main one; its author answered afterwards. The main PC takes it over: its own claim,
    // a task, a session, and the comment watch starting at the old claim so the answer reaches the session.
    static readonly DateTimeOffset OldClaim = Made - TimeSpan.FromDays(2);

    // When the person made this PC the main one: after OldClaim, before the tests' questions.
    static readonly DateTimeOffset MainSince = Made - TimeSpan.FromDays(1);

    static IssueComment StaleClaim(Hub h, long id = 7) => h.Claim(OtherPc, id) with { Created = OldClaim };

    // The other PC's session answered the question after it; the author said thanks after that, then asked again.
    [Fact]
    public void Main_pc_takes_over_only_what_was_asked_after_the_other_pcs_session_last_answered()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Pull5, Made));
            h.On(Pull5).Add(StaleClaim(h));
            h.On(Pull5).Add(new IssueComment(20, Colleague, "Please review.", "https://example.test/c20", OldClaim.AddMinutes(1), "MEMBER"));
            h.On(Pull5).Add(new IssueComment(30, Me, "Reviewed: two findings.", "https://example.test/c30", OldClaim.AddMinutes(30), "MEMBER"));
        }, sole: true);
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));

        inbox.GitHub.On(Pull5).Add(new IssueComment(40, Colleague, "Both fixed.", "https://example.test/c40", Made - TimeSpan.FromHours(1), "MEMBER"));
        inbox.GitHub.Assigned = Threads(Thread(Pull5, Made + TimeSpan.FromMinutes(1)));
        inbox.Next();
        var task = Assert.Single(Taking(inbox, Pull5));
        Assert.Equal(OldClaim.AddMinutes(30), Assert.Single(task.Issues, i => i.Side == IssueSide.Picked).Since);
    }

    // Another PC of this login claimed AFTER this PC became main (Start pressed there): that is its live work, a rival.
    [Fact]
    public void Main_pc_still_leaves_a_claim_another_pc_of_the_login_made_after_it_became_main()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Pull5, Made));
            h.On(Pull5).Add(h.Claim(OtherPc, 7) with { Created = MainSince.AddHours(1) });
            h.On(Pull5).Add(new IssueComment(60, Colleague, "Fixed, please look again.", "https://example.test/c60", Made - TimeSpan.FromHours(3), "MEMBER"));
        }, sole: true);
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
    }

    [Fact]
    public void Main_pc_takes_over_a_thread_another_pc_of_the_login_claimed_once_it_was_asked_since()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Pull5, Made));
            h.On(Pull5).Add(StaleClaim(h));
            h.On(Pull5).Add(new IssueComment(60, Colleague, "All three are addressed.", "https://example.test/c60", Made - TimeSpan.FromHours(3), "MEMBER"));
        }, sole: true);
        inbox.First();
        var task = Assert.Single(Taking(inbox, Pull5));
        Assert.Equal(OldClaim, Assert.Single(task.Issues, i => i.Side == IssueSide.Picked).Since);
        Assert.Contains("All three are addressed.", task.Description);
        Assert.Contains(inbox.GitHub.On(Pull5), c => InboxRules.ClaimOf(c.Body) == Maybe.From(ThisPc));
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal));
        Assert.Single(inbox.Starts);
    }

    // The same leftover claim with nothing asked since: the other PC's board took it and may have finished it, so nothing is
    // posted or made, and the same updated_at costs no call on the next tick.
    [Fact]
    public void Main_pc_leaves_a_leftover_claim_alone_while_nothing_was_asked_since()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Pull5, Made));
            h.On(Pull5).Add(StaleClaim(h));
        }, sole: true);
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
        inbox.GitHub.Calls.Clear();
        inbox.Next();
        Assert.Equal(["assigned"], inbox.GitHub.Calls);
    }

    // A thread this PC lost before it was the main one sits in the left-alone memory. On the main PC that memory keeps it out
    // no longer: the look finds the leftover claim and the question since, and the thread is taken.
    [Fact]
    public void Main_pc_looks_again_at_a_thread_it_left_alone_after_losing_to_another_pc_of_the_login()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Pull5, Made));
            h.On(Pull5).Add(StaleClaim(h));
            h.On(Pull5).Add(new IssueComment(60, Colleague, "Fixed, please look again.", "https://example.test/c60", Made - TimeSpan.FromHours(3), "MEMBER"));
        }, sole: true);
        inbox.LeftAlone.Add(Pull5.Key);
        inbox.First();
        Assert.Single(Taking(inbox, Pull5));
    }

    // Not the main PC: the left-alone memory and another PC's claim still count, as before.
    [Fact]
    public void A_pc_that_is_not_main_still_leaves_a_thread_it_lost()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Pull5, Made));
            h.On(Pull5).Add(StaleClaim(h));
            h.On(Pull5).Add(new IssueComment(60, Colleague, "Fixed, please look again.", "https://example.test/c60", Made - TimeSpan.FromHours(3), "MEMBER"));
        });
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.Contains(Pull5.Key, inbox.LeftAlone);
    }

    // A colleague's main PC is a real rival on a team intake issue: its claim under another login still wins on the main
    // PC, and the loss is remembered at the thread's updated_at, so the next tick makes no call for it although the memory
    // keeps nothing out.
    [Fact]
    public void Main_pc_still_loses_to_another_logins_claim_and_does_not_look_every_minute()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Intake["octo-org/briefs"] = Threads(Thread(Issue3, Made, intake: true));
            h.RivalLogin = Colleague;
            h.On(Issue3).Add(h.Claim(OtherPc, 7));
        }, sole: true);
        inbox.IntakeRepos.Add("octo-org/briefs");
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
        inbox.GitHub.Calls.Clear();
        inbox.Next();
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("look ", StringComparison.Ordinal));
    }

    // Deskbar task 443a40f4 (intra-db PR 14): a pull request assigned to two people. The other assignee's PC claimed it
    // first; this PC still takes it, posting its own claim beside the colleague's, and makes its task: each assignee's
    // Claude answers for its own person.
    [Fact]
    public void A_thread_assigned_to_this_login_is_taken_despite_a_colleagues_claim()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Pull5, Made));
            h.RivalLogin = Colleague;
            h.On(Pull5).Add(h.Claim(OtherPc, 7));
        });
        inbox.First();
        Assert.Contains($"post {Pull5.Key}", inbox.GitHub.Calls);
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(Pull5.Key, inbox.LeftAlone);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal));
    }

    // Review of Deskbar task 443a40f4: a thread this login assigned ITSELF to is an intake issue it took (after a restart,
    // or a lost race whose unassignSelf failed, nothing in memory says so), so a colleague's earlier claim still wins it.
    [Fact]
    public void A_self_assigned_thread_still_loses_to_a_colleagues_claim()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Issue3, Made));
            h.AssignedBy = Maybe.From(Me);
            h.RivalLogin = Colleague;
            h.On(Issue3).Add(h.Claim(OtherPc, 7));
        });
        inbox.First();
        Assert.Empty(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("post ", StringComparison.Ordinal));
        Assert.Contains(Issue3.Key, inbox.LeftAlone);
    }

    // The same race on an assigned thread, both claims posted in one minute and the colleague's lower: neither PC loses,
    // so this PC keeps its claim and its task. The claims of this login's other PCs still compete (Race with the default
    // RivalLogin, elsewhere in this file).
    [Fact]
    public void An_assigned_thread_raced_by_a_colleague_is_still_taken()
    {
        using var inbox = new Inbox(hub: h =>
        {
            h.Assigned = Threads(Thread(Pull5, Made));
            h.RivalLogin = Colleague;
            h.Race = true;
        });
        inbox.First();
        Assert.Single(inbox.Tasks.Board.Tasks);
        Assert.DoesNotContain(inbox.GitHub.Calls, c => c.StartsWith("delete ", StringComparison.Ordinal));
        Assert.DoesNotContain(Pull5.Key, inbox.LeftAlone);
    }

    [Fact]
    public void Nothing_is_asked_while_disabled()
    {
        var enabled = false;
        var hub = new Hub { Assigned = Threads(Thread(Issue3, Made)) };
        var clock = new TestScheduler();
        clock.AdvanceTo(Made.UtcTicks);
        var tasks = new TaskService(new MemoryStore(), () => clock.Now);
        tasks.Load();
        using var poll = new ClaudeInbox(tasks, hub.AskAssigned, hub.AskIntake, hub.AskAssignedBy, hub.Look, hub.Post, hub.Delete,
            hub.AssignSelf, hub.UnassignSelf, () => Task.FromResult(Result.Success(Me)), ThisPc, "THIS-PC", () => [],
            _ => new InboxPlace(Maybe<Guid>.None, Maybe<string>.None), () => new HashSet<string>(), _ => { }, (_, _) => { },
            clock, Scheduler.Immediate, enabled: () => enabled);
        clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Empty(hub.Calls);
        enabled = true;
        clock.AdvanceBy(ClaudeInbox.Every.Ticks);
        Assert.Single(tasks.Board.Tasks);
    }
}
