using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The task issue's writer (TaskIssueWriter, spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "Which repository,
// and when the issue is opened", "Keeping it current"): when it opens a task's own GitHub issue, when it edits and closes
// it, and what it says on the task when GitHub refuses. GitHub is a fake here (Hub): it answers each repository's
// visibility from a table, numbers new issues in order and records every call, so a test reads what was asked of gh.
public sealed class TaskIssueWriterTests
{
    static readonly DateTimeOffset Made = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
    const string Me = "octo-me";

    // Folders and the GitHub origins their checkouts would have: two of the login's own (one private, one public), a
    // client's private one, one whose repository is gone, and a scratch folder that is no checkout at all.
    const string Shop = @"C:\repos\shop";
    const string Site = @"C:\repos\site";
    const string Client = @"C:\repos\client";
    const string Gone = @"C:\repos\gone";
    const string Scratch = @"C:\scratch";

    static Maybe<string> OriginOf(string folder) =>
        folder switch
        {
            Shop => "octo-me/shop",
            Site => "octo-me/site",
            Client => "client-org/app",
            Gone => "octo-me/gone",
            _ => Maybe<string>.None,
        };

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // A fake GitHub: what each repository is, what each write answers, and a log of every call in order.
    sealed class Hub
    {
        int next = 1;
        public List<string> Calls { get; } = [];
        public Result<string> LoginAnswer { get; set; } = Me;
        public Result<IReadOnlySet<string>> AdminAnswer { get; set; } = Result.Success<IReadOnlySet<string>>(new HashSet<string>());
        public Dictionary<string, RepoKind> Kinds { get; } = new()
        {
            ["octo-me/shop"] = RepoKind.Private,
            ["octo-me/site"] = RepoKind.Public,
            ["client-org/app"] = RepoKind.Private,
        };
        public Result<IReadOnlyList<string>> CompanionAnswer { get; set; } = Result.Success<IReadOnlyList<string>>([]);
        public Result EditAnswer { get; set; } = Result.Success();
        public Result StateAnswer { get; set; } = Result.Success();

        public IReadOnlyList<string> Of(string verb) => Calls.Where(c => c.StartsWith(verb + " ", StringComparison.Ordinal) || c == verb).ToArray();

        public TaskIssuePorts Ports => new(
            Login: () =>
            {
                Calls.Add("login");
                return Task.FromResult(LoginAnswer);
            },
            AdminOrgs: () =>
            {
                Calls.Add("admins");
                return Task.FromResult(AdminAnswer);
            },
            Visibility: repo =>
            {
                Calls.Add($"visibility {repo}");
                return Task.FromResult(Result.Success(Kinds.TryGetValue(repo, out var kind) ? kind : RepoKind.Missing));
            },
            CreateCompanion: (companion, from) =>
            {
                Calls.Add($"companion {companion} from {from}");
                if (CompanionAnswer.IsSuccess) Kinds[companion] = RepoKind.Private;
                return Task.FromResult(CompanionAnswer);
            },
            Create: (repo, title, body) =>
            {
                Calls.Add($"create {repo} {title}");
                var parts = repo.Split('/');
                return Task.FromResult(Result.Success(new IssueLink(parts[0], parts[1], next++)));
            },
            Edit: (link, title, body) =>
            {
                Calls.Add($"edit {link.Key} {title}");
                return Task.FromResult(EditAnswer);
            },
            SetState: (link, closed, completed) =>
            {
                Calls.Add($"state {link.Key} {(closed ? completed ? "completed" : "not_planned" : "open")}");
                return Task.FromResult(StateAnswer);
            });
    }

    // One writer over one board, ticking on a TestScheduler; the gh calls run at once (Scheduler.Immediate).
    sealed class Rig : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public Hub GitHub { get; }
        public TaskService Tasks { get; }
        public IssueRepoSwitches Switches { get; set; }
        public List<string> Traces { get; } = [];
        public TaskIssueWriter Writer { get; }

        public Rig(TaskBoard board, IssueRepoSwitches? switches = null, Hub? hub = null, Func<string, Maybe<string>>? originOf = null)
        {
            Clock.AdvanceTo(Made.UtcTicks);
            GitHub = hub ?? new Hub();
            Switches = switches ?? IssueRepoSwitches.None;
            Tasks = new TaskService(new MemoryStore { Stored = board }, () => Clock.Now);
            Tasks.Load();
            Writer = new TaskIssueWriter(Tasks, GitHub.Ports, originOf ?? OriginOf, () => Switches, Clock, Scheduler.Immediate, Traces.Add);
        }

        // The first tick runs at once; this lets it (and what it scheduled) happen.
        public void First() => Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        public void Next(int ticks = 1) => Enumerable.Range(0, ticks).ToList().ForEach(_ => Clock.AdvanceBy(TaskIssueWriter.Every.Ticks));

        public TaskItem Task(Guid id) => Tasks.Board.Tasks.Single(t => t.Id == id);

        public IReadOnlyList<string> Lines(Guid id) => Task(id).Comments.Where(c => c.ByDeskbar).Select(c => c.Markdown).ToArray();

        public void Dispose() => Writer.Dispose();
    }

    // A board with one task per folder, each made a second after the one before, so "oldest first" is the given order.
    static (TaskBoard Board, IReadOnlyList<Guid> Ids) Board(params string[] folders) =>
        folders.Select((folder, i) => (folder, i)).Aggregate((Board: TaskBoard.Empty, Ids: (IReadOnlyList<Guid>)[]), (acc, x) =>
        {
            var at = Made.AddSeconds(-100 + x.i);
            var made = acc.Board.Create($"Task {x.i + 1}", Maybe<Guid>.None, new TaskSession($"s{x.i}", x.folder, at, Maybe<DateTimeOffset>.None), at, Guid.NewGuid()).Value;
            return (made.Board, [.. acc.Ids, made.Task.Id]);
        });

    static IssueRepoSwitches RepoSwitch(string repo, bool on) =>
        IssueRepoSwitches.None with { Repos = new Dictionary<string, bool> { [repo] = on } };

    // WHAT MANAGE SHOWS: the writer's read-only view of what it has learned, never a call to gh.
    [Fact]
    public void Nothing_is_known_before_the_first_tick_and_the_open_repositories_are_listed()
    {
        var (board, _) = Board(Shop, Client, Shop, Scratch);
        using var rig = new Rig(board);

        Assert.Equal(["client-org/app", "octo-me/shop"], rig.Writer.OpenTaskRepos());
        Assert.False(rig.Writer.KnownKind("octo-me/shop").HasValue);
        Assert.False(rig.Writer.EffectiveOn("octo-me/shop").HasValue);
        Assert.False(rig.Writer.OwnerOn("octo-me").HasValue);
        Assert.Empty(rig.GitHub.Calls);
    }

    [Fact]
    public void Once_learned_the_effective_state_follows_the_default_and_the_switches()
    {
        var (board, _) = Board(Shop, Site, Client);
        using var rig = new Rig(board, RepoSwitch("octo-me/site", true));

        rig.First();

        Assert.Equal(RepoKind.Private, rig.Writer.KnownKind("OCTO-me/shop").Value);
        Assert.True(rig.Writer.EffectiveOn("octo-me/shop").Value);
        Assert.True(rig.Writer.OwnerOn("octo-me").Value);
        // The client's repository was never asked about (its owner is not mine and nothing switches it on): unknown.
        Assert.False(rig.Writer.KnownKind("client-org/app").HasValue);
        Assert.False(rig.Writer.OwnerOn("client-org").Value);
        // An explicit switch is the user's word, known without asking gh.
        Assert.True(rig.Writer.EffectiveOn("octo-me/site").Value);
        rig.Switches = RepoSwitch("octo-me/shop", false);
        Assert.False(rig.Writer.EffectiveOn("octo-me/shop").Value);
    }

    [Fact]
    public void Listing_the_open_repositories_reads_each_folder_once_and_never_keeps_a_miss()
    {
        var (board, _) = Board(Shop, Scratch);
        var reads = new List<string>();
        var rig = new Rig(board, originOf: f => { reads.Add(f); return OriginOf(f); });
        using var _ = rig;

        rig.Writer.OpenTaskRepos();
        rig.Writer.OpenTaskRepos();

        Assert.Equal(1, reads.Count(f => f == Shop));
        Assert.Equal(2, reads.Count(f => f == Scratch));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, false)]
    [InlineData(false, null)]
    public void A_click_cycles_none_on_off_none(bool? stored, bool? next) =>
        Assert.Equal(next is { } n ? Maybe.From(n) : Maybe<bool>.None,
            TaskIssueRepos.NextSwitch(stored is { } s ? Maybe.From(s) : Maybe<bool>.None));

    [Fact]
    public void An_open_task_in_my_private_repository_gets_one_issue()
    {
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board);

        rig.First();
        rig.Next(3);

        Assert.Equal(["create octo-me/shop Task 1"], rig.GitHub.Of("create"));
        var task = rig.Task(ids[0]);
        Assert.Equal([new IssueLink("octo-me", "shop", 1)], task.Issues.Where(i => i.Side == IssueSide.Briefing).Select(i => i.Link));
        Assert.True(task.BriefingSync.HasValue);
        Assert.Equal("Task 1", task.BriefingSync.Value.Title);
        Assert.False(task.BriefingSync.Value.Finished);
        Assert.Empty(rig.GitHub.Of("edit"));
        Assert.Empty(rig.Lines(ids[0]));
    }

    [Fact]
    public void Two_tasks_get_their_issues_a_minute_apart()
    {
        var (board, ids) = Board(Shop, Shop);
        using var rig = new Rig(board);

        rig.First();
        Assert.Equal(["create octo-me/shop Task 1"], rig.GitHub.Of("create"));
        Assert.Empty(rig.Task(ids[1]).Issues);

        rig.Next();
        Assert.Equal(["create octo-me/shop Task 1", "create octo-me/shop Task 2"], rig.GitHub.Of("create"));
        Assert.Single(rig.Task(ids[1]).Issues, i => i.Side == IssueSide.Briefing);
    }

    [Fact]
    public void A_switched_off_repository_gets_nothing()
    {
        // The shop is mine but switched off; the client's repository is nobody's switch and so off by default.
        var (board, ids) = Board(Shop, Client);
        using var rig = new Rig(board, RepoSwitch("octo-me/shop", false));

        rig.First();
        rig.Next(2);

        Assert.Empty(rig.GitHub.Of("create"));
        Assert.Empty(rig.GitHub.Of("visibility"));
        Assert.All(ids, id => Assert.Empty(rig.Task(id).Issues));
        Assert.All(ids, id => Assert.Empty(rig.Lines(id)));
    }

    [Fact]
    public void A_public_repository_gets_its_companion_once_then_the_issue_there()
    {
        var (board, ids) = Board(Site, Site);
        using var rig = new Rig(board, RepoSwitch("octo-me/site", true));

        rig.First();
        rig.Next(2);

        Assert.Equal(["companion octo-me/site-tasks from octo-me/site"], rig.GitHub.Of("companion"));
        Assert.Equal(["create octo-me/site-tasks Task 1", "create octo-me/site-tasks Task 2"], rig.GitHub.Of("create"));
        Assert.Equal(new IssueLink("octo-me", "site-tasks", 1), rig.Task(ids[0]).Issues.Single().Link);
        // Visibility is asked once per repository for the run: the code repository's and the companion's.
        Assert.Equal(["visibility octo-me/site", "visibility octo-me/site-tasks"], rig.GitHub.Of("visibility"));
    }

    [Fact]
    public void A_failed_companion_says_so_once_and_is_not_retried()
    {
        var hub = new Hub { CompanionAnswer = Result.Failure<IReadOnlyList<string>>("no right to create repositories") };
        var (board, ids) = Board(Site);
        using var rig = new Rig(board, RepoSwitch("octo-me/site", true), hub);

        rig.First();
        rig.Next(3);

        Assert.Single(rig.GitHub.Of("companion"));
        Assert.Empty(rig.GitHub.Of("create"));
        Assert.Equal(["No GitHub issue: could not create octo-me/site-tasks: no right to create repositories"], rig.Lines(ids[0]));
        Assert.Empty(rig.Task(ids[0]).Issues);
    }

    [Fact]
    public void An_unchanged_body_is_not_written_again_after_a_restart()
    {
        var (board, ids) = Board(Shop);
        TaskBoard written;
        using (var first = new Rig(board))
        {
            first.First();
            written = first.Tasks.Board;
        }
        Assert.True(written.Tasks.Single().BriefingSync.HasValue);

        using var again = new Rig(written);
        again.First();
        again.Next(15);

        Assert.Empty(again.GitHub.Of("create"));
        Assert.Empty(again.GitHub.Of("edit"));
        Assert.Empty(again.GitHub.Of("state"));
        Assert.Empty(again.Lines(ids[0]));
    }

    [Fact]
    public void A_changed_body_waits_ten_minutes_since_the_last_write()
    {
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board);
        rig.First();
        Assert.True(rig.Tasks.Describe(ids[0], "The shop's front page loads slowly.").IsSuccess);

        rig.Next(9);
        Assert.Empty(rig.GitHub.Of("edit"));

        rig.Next();
        Assert.Equal(["edit octo-me/shop#1 Task 1"], rig.GitHub.Of("edit"));
        // Stamped when the edit landed: the tick at ten minutes, give or take the scheduler's hops.
        Assert.InRange(rig.Task(ids[0]).BriefingSync.Value.At, Made.AddMinutes(10), Made.AddMinutes(10).AddSeconds(1));

        rig.Next(12);
        Assert.Single(rig.GitHub.Of("edit"));
    }

    [Fact]
    public void A_rename_goes_out_at_once()
    {
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board);
        rig.First();

        Assert.True(rig.Tasks.Rename(ids[0], "Speed up the shop").IsSuccess);
        rig.Next();

        Assert.Equal(["edit octo-me/shop#1 Speed up the shop"], rig.GitHub.Of("edit"));
        Assert.Equal("Speed up the shop", rig.Task(ids[0]).BriefingSync.Value.Title);
    }

    [Fact]
    public void Done_closes_the_issue_as_completed_and_closed_as_not_planned()
    {
        var (board, ids) = Board(Shop, Shop);
        using var rig = new Rig(board);
        rig.First();
        rig.Next();

        Assert.True(rig.Tasks.MarkDone(ids[0]).IsSuccess);
        Assert.True(rig.Tasks.Close(ids[1], stoppingClaude: true, anyway: true).IsSuccess);
        rig.Next();

        Assert.Equal(["state octo-me/shop#1 completed", "state octo-me/shop#2 not_planned"], rig.GitHub.Of("state"));
        Assert.True(rig.Task(ids[0]).BriefingSync.Value.Finished);
        Assert.True(rig.Task(ids[1]).BriefingSync.Value.Finished);
    }

    [Fact]
    public void A_reopened_task_reopens_its_issue()
    {
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board);
        rig.First();
        Assert.True(rig.Tasks.Close(ids[0], stoppingClaude: true, anyway: true).IsSuccess);
        rig.Next();

        Assert.True(rig.Tasks.Reopen(ids[0]).IsSuccess);
        rig.Next();

        Assert.Equal(["state octo-me/shop#1 not_planned", "state octo-me/shop#1 open"], rig.GitHub.Of("state"));
        Assert.False(rig.Task(ids[0]).BriefingSync.Value.Finished);
    }

    [Fact]
    public void An_issue_reopened_on_github_is_left_open_while_the_task_stays_done()
    {
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board);
        rig.First();
        Assert.True(rig.Tasks.MarkDone(ids[0]).IsSuccess);
        rig.Next();
        Assert.Single(rig.GitHub.Of("state"));

        // Someone reopens the issue on GitHub; the task stays Done. Only a change of the TASK's finished state acts, so
        // the writer never closes it again, however many ticks pass.
        rig.Next(30);

        Assert.Single(rig.GitHub.Of("state"));
    }

    [Fact]
    public void Sixty_writes_an_hour_is_the_ceiling()
    {
        // 61 tasks whose issues exist and whose titles changed since the last write: every one wants an edit at once.
        var (made, ids) = Board(Enumerable.Repeat(Shop, 61).ToArray());
        var board = ids.Select((id, i) => (id, i)).Aggregate(made, (b, x) =>
        {
            var withIssue = b.AddIssue(x.id, new IssueLink("octo-me", "shop", 100 + x.i), IssueSide.Briefing, Made).Value;
            return withIssue.BriefingWritten(x.id, new BriefingSync("old", "Old title", false, Made.AddHours(-1))).Value;
        });
        using var rig = new Rig(board);

        rig.First();
        Assert.Equal(60, rig.GitHub.Of("edit").Count);

        rig.Next(59);
        Assert.Equal(60, rig.GitHub.Of("edit").Count);

        // Sixty minutes after the first writes, the window has room again and the held edit goes out.
        rig.Next();
        Assert.Equal(61, rig.GitHub.Of("edit").Count);
    }

    [Fact]
    public void Without_gh_nothing_is_called_and_no_line_is_written()
    {
        var hub = new Hub { LoginAnswer = Result.Failure<string>("gh.exe is not on the PATH") };
        var (board, ids) = Board(Shop, Site);
        using var rig = new Rig(board, RepoSwitch("octo-me/site", true), hub);

        rig.First();
        rig.Next(3);

        Assert.All(rig.GitHub.Calls, call => Assert.Equal("login", call));
        Assert.All(ids, id => Assert.Empty(rig.Lines(id)));
        Assert.All(ids, id => Assert.Empty(rig.Task(id).Issues));
    }

    // Binding resolutions beyond the brief's twelve.

    [Fact]
    public void A_task_whose_repository_is_missing_gets_nothing_even_when_switched_on()
    {
        var (board, ids) = Board(Gone, Scratch);
        using var rig = new Rig(board, RepoSwitch("octo-me/gone", true));

        rig.First();
        rig.Next(2);

        Assert.Empty(rig.GitHub.Of("create"));
        Assert.Empty(rig.GitHub.Of("companion"));
        Assert.All(ids, id => Assert.Empty(rig.Task(id).Issues));
        Assert.All(ids, id => Assert.Empty(rig.Lines(id)));
    }

    [Fact]
    public void An_existing_issue_in_a_switched_off_repository_is_not_edited()
    {
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board);
        rig.First();
        Assert.Single(rig.GitHub.Of("create"));

        rig.Switches = RepoSwitch("octo-me/shop", false);
        Assert.True(rig.Tasks.Rename(ids[0], "Speed up the shop").IsSuccess);
        Assert.True(rig.Tasks.MarkDone(ids[0]).IsSuccess);
        rig.Next(15);

        Assert.Empty(rig.GitHub.Of("edit"));
        Assert.Empty(rig.GitHub.Of("state"));
        // Nothing is ever deleted: the issue stays on the task.
        Assert.Single(rig.Task(ids[0]).Issues, i => i.Side == IssueSide.Briefing);
    }

    [Fact]
    public void A_failed_edit_says_so_once_and_waits_for_the_next_change()
    {
        var hub = new Hub { EditAnswer = Result.Failure("HTTP 502") };
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board, hub: hub);
        rig.First();

        Assert.True(rig.Tasks.Rename(ids[0], "Speed up the shop").IsSuccess);
        rig.Next(3);
        Assert.Single(rig.GitHub.Of("edit"));

        Assert.True(rig.Tasks.Rename(ids[0], "Speed up the shop's front page").IsSuccess);
        rig.Next(3);
        Assert.Equal(2, rig.GitHub.Of("edit").Count);

        Assert.Equal(["Could not update the GitHub issue [shop#1](https://github.com/octo-me/shop/issues/1): HTTP 502"], rig.Lines(ids[0]));
        Assert.Equal("Task 1", rig.Task(ids[0]).BriefingSync.Value.Title);
    }

    [Fact]
    public void A_failed_visibility_is_asked_again_and_a_good_one_is_kept()
    {
        var hub = new Hub();
        var answers = new Queue<Result<RepoKind>>([Result.Failure<RepoKind>("offline"), RepoKind.Private]);
        var ports = hub.Ports with
        {
            Visibility = repo =>
            {
                hub.Calls.Add($"visibility {repo}");
                return Task.FromResult(answers.Count > 0 ? answers.Dequeue() : RepoKind.Private);
            },
        };
        var (board, _) = Board(Shop, Shop);
        var clock = new TestScheduler();
        clock.AdvanceTo(Made.UtcTicks);
        var tasks = new TaskService(new MemoryStore { Stored = board }, () => clock.Now);
        tasks.Load();
        using var writer = new TaskIssueWriter(tasks, ports, OriginOf, () => IssueRepoSwitches.None, clock, Scheduler.Immediate);

        clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Empty(hub.Of("create"));

        Enumerable.Range(0, 3).ToList().ForEach(_ => clock.AdvanceBy(TaskIssueWriter.Every.Ticks));
        Assert.Equal(2, hub.Of("create").Count);
        Assert.Equal(2, hub.Of("visibility").Count);
    }

    [Fact]
    public void An_admin_orgs_repository_is_mine()
    {
        var hub = new Hub { AdminAnswer = Result.Success<IReadOnlySet<string>>(new HashSet<string> { "client-org" }) };
        var (board, _) = Board(Client);
        using var rig = new Rig(board, hub: hub);

        rig.First();

        Assert.Equal(["create client-org/app Task 1"], rig.GitHub.Of("create"));
    }
}
