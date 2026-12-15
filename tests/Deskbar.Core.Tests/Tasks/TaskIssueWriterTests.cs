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

    // A fake GitHub: what each repository is, what each write answers, the issues it holds (each create adds one, with
    // its body, unless the create is refused outright), and a log of every call in order.
    sealed class Hub
    {
        int next = 1;
        public List<string> Calls { get; } = [];
        public Result<string> LoginAnswer { get; set; } = Me;
        public Dictionary<string, RepoKind> Kinds { get; } = new()
        {
            ["octo-me/shop"] = RepoKind.Private,
            ["octo-me/site"] = RepoKind.Public,
            ["client-org/app"] = RepoKind.Private,
        };
        public Result<CompanionGrants> CompanionAnswer { get; set; } = Result.Success(new CompanionGrants(0, []));
        // A create's answer: none answers with the new issue. With CreateLands the issue is made anyway (a gh timeout
        // after GitHub created it); without, GitHub refused and nothing exists.
        public string? CreateError { get; set; }
        public bool CreateLands { get; set; }
        public Result EditAnswer { get; set; } = Result.Success();
        public Result StateAnswer { get; set; } = Result.Success();
        public List<FoundIssue> Issues { get; } = [];
        // Every edit's issue and body, to read what the follow-up edit wrote.
        public List<(IssueLink Link, string Body)> Edits { get; } = [];

        public IReadOnlyList<string> Of(string verb) => Calls.Where(c => c.StartsWith(verb + " ", StringComparison.Ordinal) || c == verb).ToArray();

        public TaskIssuePorts Ports => new(
            Login: () =>
            {
                Calls.Add("login");
                return Task.FromResult(LoginAnswer);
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
                if (CreateError is not null && !CreateLands) return Task.FromResult(Result.Failure<IssueLink>(CreateError));
                var link = new IssueLink(parts[0], parts[1], next++);
                Issues.Insert(0, new FoundIssue(link, title, body, false));
                return Task.FromResult(CreateError is null ? Result.Success(link) : Result.Failure<IssueLink>(CreateError));
            },
            Edit: (link, title, body) =>
            {
                Calls.Add($"edit {link.Key} {title}");
                Edits.Add((link, body));
                return Task.FromResult(EditAnswer);
            },
            SetState: (link, closed, completed) =>
            {
                Calls.Add($"state {link.Key} {(closed ? completed ? "completed" : "not_planned" : "open")}");
                return Task.FromResult(StateAnswer);
            },
            CreatedBy: (repo, login) =>
            {
                Calls.Add($"created-by {repo} {login}");
                return Task.FromResult(Result.Success<IReadOnlyList<FoundIssue>>(
                    Issues.Where(i => $"{i.Link.Owner}/{i.Link.Repo}".Equals(repo, StringComparison.OrdinalIgnoreCase)).ToArray()));
            },
            Read: link =>
            {
                Calls.Add($"read {link.Key}");
                return Task.FromResult(Issues.FirstOrDefault(i => i.Link.Key == link.Key) is { } found
                    ? Result.Success(found)
                    : Result.Failure<FoundIssue>("Not Found (HTTP 404)"));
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

    // Task 6d442b00: a deploy repository is reached only by pull requests opened from another checkout, so Manage lists the
    // open tasks' pull request repositories too, own and deploy alike, and a finished task's are left out like its folder.
    [Fact]
    public void The_open_tasks_pull_request_repositories_are_listed_own_and_deploy_alike()
    {
        var (board, ids) = Board(Shop, Site);
        var withPrs = board
            .AddPullRequest(ids[0], new PullRequestLink("Octo-Me", "Shop", 12), Made).Value
            .AddDeployPullRequest(ids[0], new PullRequestLink("octo-me", "shop-deploy", 3), Made).Value
            .AddPullRequest(ids[1], new PullRequestLink("octo-me", "old-site", 7), Made).Value
            .MarkDone(ids[1], Made).Value;
        using var rig = new Rig(withPrs);

        Assert.Equal(["octo-me/shop", "octo-me/shop-deploy"], rig.Writer.PullRequestRepos());
        Assert.Empty(rig.GitHub.Calls);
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
        // The one edit is the button's, right after the create (A_new_issue_gets_its_button_in_the_edit_right_after_creation).
        Assert.Equal(["edit octo-me/shop#1 Task 1"], rig.GitHub.Of("edit"));
        Assert.Empty(rig.Lines(ids[0]));
    }

    // THE BUTTON (task issue button): a new issue has no address when it is created, so the edit right after creation
    // writes the body with its own button; once that edit has landed its hash is the stored one and nothing repeats.
    [Fact]
    public void A_new_issue_gets_its_button_in_the_edit_right_after_creation()
    {
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board);

        rig.First();
        rig.Next(3);
        rig.Clock.AdvanceBy(TimeSpan.FromMinutes(30).Ticks);

        var self = new IssueLink("octo-me", "shop", 1);
        var edit = Assert.Single(rig.GitHub.Edits);
        Assert.Equal(self, edit.Link);
        Assert.Contains(TaskLink.StartButton(self), edit.Body);
        Assert.Equal(TaskIssueBody.Hash("Task 1\n" + edit.Body.Replace("\r\n", "\n")), rig.Task(ids[0]).BriefingSync.Value.Hash);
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
        var hub = new Hub { CompanionAnswer = Result.Failure<CompanionGrants>("no right to create repositories") };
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

        // The first edit is the button's, made right after the create; the clock for the next body edit starts there.
        Assert.Equal(["edit octo-me/shop#1 Task 1"], rig.GitHub.Of("edit"));

        rig.Next(9);
        Assert.Single(rig.GitHub.Of("edit"));

        rig.Next();
        Assert.Equal(["edit octo-me/shop#1 Task 1", "edit octo-me/shop#1 Task 1"], rig.GitHub.Of("edit"));
        // Stamped when the edit landed: the tick at ten minutes, give or take the scheduler's hops.
        Assert.InRange(rig.Task(ids[0]).BriefingSync.Value.At, Made.AddMinutes(10), Made.AddMinutes(10).AddSeconds(1));

        rig.Next(12);
        Assert.Equal(2, rig.GitHub.Of("edit").Count);
    }

    [Fact]
    public void A_rename_goes_out_at_once()
    {
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board);
        rig.First();

        Assert.True(rig.Tasks.Rename(ids[0], "Speed up the shop").IsSuccess);
        rig.Next();

        // The button's edit came with the create; the rename is the second.
        Assert.Equal(["edit octo-me/shop#1 Task 1", "edit octo-me/shop#1 Speed up the shop"], rig.GitHub.Of("edit"));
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

        // Only the button's edit, made before the switch went off.
        Assert.Single(rig.GitHub.Of("edit"));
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
        // The first edit is the failed button (traced, no line on the task); the rename is the second and is told once.
        Assert.Equal(2, rig.GitHub.Of("edit").Count);

        Assert.True(rig.Tasks.Rename(ids[0], "Speed up the shop's front page").IsSuccess);
        rig.Next(3);
        Assert.Equal(3, rig.GitHub.Of("edit").Count);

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

    // FINAL REVIEW F1: "mine" for the default is the gh login's own account and nothing else. An organisation's private
    // repository with no switch gets nothing (whatever the login's role there), the login's own private one does, and an
    // owner switch turns the organisation's private repositories on.
    [Fact]
    public void Only_the_logins_own_private_repositories_are_on_by_default()
    {
        var (board, ids) = Board(Client, Shop);
        using var rig = new Rig(board);

        rig.First();
        rig.Next(3);

        Assert.Equal(["create octo-me/shop Task 2"], rig.GitHub.Of("create"));
        Assert.Empty(rig.Task(ids[0]).Issues);
        Assert.False(rig.Writer.OwnerOn("client-org").Value);
        Assert.False(rig.Writer.EffectiveOn("client-org/app").HasValue);

        rig.Switches = IssueRepoSwitches.None with { Owners = new Dictionary<string, bool> { ["client-org"] = true } };
        rig.Next();
        Assert.Equal(["create octo-me/shop Task 2", "create client-org/app Task 1"], rig.GitHub.Of("create"));
    }

    // FINAL REVIEW F2: an owner's switch covers its private repositories only; a public repository needs its own switch.
    [Fact]
    public void An_owner_switch_never_turns_on_a_public_repository()
    {
        var (board, ids) = Board(Site);
        using var rig = new Rig(board, IssueRepoSwitches.None with { Owners = new Dictionary<string, bool> { ["octo-me"] = true } });

        rig.First();
        rig.Next(2);

        Assert.Empty(rig.GitHub.Of("create"));
        Assert.Empty(rig.GitHub.Of("companion"));
        Assert.False(rig.Writer.EffectiveOn("octo-me/site").Value);
        Assert.Empty(rig.Task(ids[0]).Issues);
    }

    // FINAL REVIEW F4: the create's answer was lost (a gh timeout after GitHub made the issue). The "creating" mark stored
    // before the call makes the next try look first, and the issue found is adopted instead of a second being opened.
    [Fact]
    public void A_timeout_after_github_created_the_issue_adopts_it_instead_of_opening_another()
    {
        var hub = new Hub { CreateError = "gh timed out after 20 s", CreateLands = true };
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board, hub: hub);

        rig.First();
        Assert.Single(rig.GitHub.Of("create"));
        Assert.Equal("creating:octo-me/shop", rig.Task(ids[0]).BriefingSync.Value.Hash);
        Assert.Empty(rig.Task(ids[0]).Issues);

        // The failed create is held for ten minutes, then the look finds the issue GitHub did make.
        hub.CreateError = null;
        rig.Next(10);

        Assert.Single(rig.GitHub.Of("create"));
        Assert.Equal(["created-by octo-me/shop octo-me"], rig.GitHub.Of("created-by"));
        var task = rig.Task(ids[0]);
        Assert.Equal([new IssueLink("octo-me", "shop", 1)], task.Issues.Where(i => i.Side == IssueSide.Briefing).Select(i => i.Link));
        Assert.Equal("Task 1", task.BriefingSync.Value.Title);

        // The adopted issue holds a body without the button, so the normal hash-changed edit gives it its button, once.
        rig.Next(12);
        Assert.Single(rig.GitHub.Of("create"));
        var edit = Assert.Single(rig.GitHub.Edits);
        Assert.Contains(TaskLink.StartButton(edit.Link), edit.Body);
    }

    // FINAL REVIEW F4: the same, across a restart, with the issue's body as GitHub would hold it after the task changed.
    // The adopted issue's old comments must not wake anyone: it starts unlooked-at from the adoption, with no LastComment.
    [Fact]
    public void An_adopted_issue_starts_unlooked_at_and_is_brought_up_to_date()
    {
        var (made, ids) = Board(Shop);
        var marked = made.BriefingWritten(ids[0], BriefingSync.Creating("octo-me/shop", "Task 1", Made.AddHours(-2))).Value;
        var hub = new Hub();
        hub.Issues.Add(new FoundIssue(new IssueLink("octo-me", "shop", 41), "An older title", $"Old text\n\n<!-- deskbar:task {ids[0]} -->\n", false));
        using var rig = new Rig(marked, hub: hub);

        rig.First();

        Assert.Empty(rig.GitHub.Of("create"));
        var issue = rig.Task(ids[0]).Issues.Single();
        Assert.Equal(IssueSide.Briefing, issue.Side);
        Assert.Null(issue.LastComment);
        Assert.InRange(issue.Since!.Value, Made, Made.AddSeconds(1));

        // The record is what the issue holds, so the next tick renames it to the task's title at once.
        rig.Next();
        Assert.Equal(["edit octo-me/shop#41 Task 1"], rig.GitHub.Of("edit"));
    }

    // FINAL REVIEW F4: an older build recorded the task's own issue as Filed. Its trailing marker names the task, so the
    // thread is re-sided to Briefing (keeping where the comment watch stood) and no second issue is opened.
    [Fact]
    public void A_filed_thread_carrying_this_tasks_marker_is_resided_not_duplicated()
    {
        var (made, ids) = Board(Shop);
        var link = new IssueLink("octo-me", "shop", 7);
        var filed = made.AddIssue(ids[0], link, IssueSide.Filed, Made).Value;
        var hub = new Hub();
        hub.Issues.Add(new FoundIssue(link, "Task 1", $"_Kept by Deskbar_\n\n## State\n\n- Owner: octo-me\n\n<!-- deskbar:task {ids[0]} -->\n", false));
        using var rig = new Rig(filed, hub: hub);

        rig.First();
        rig.Next(2);

        Assert.Empty(rig.GitHub.Of("create"));
        Assert.Equal(["read octo-me/shop#7"], rig.GitHub.Of("read"));
        var issue = rig.Task(ids[0]).Issues.Single();
        Assert.Equal(IssueSide.Briefing, issue.Side);
        Assert.Equal(0, issue.LastComment);
    }

    // FINAL REVIEW F4: a marker quoted earlier in a body (here a description pasting another issue's text) is not this
    // task's issue: only the trailing hidden lines count, so the writer opens the task's own.
    [Fact]
    public void A_marker_quoted_in_the_body_is_not_adopted()
    {
        var (made, ids) = Board(Shop);
        var marked = made.BriefingWritten(ids[0], BriefingSync.Creating("octo-me/shop", "Task 1", Made.AddHours(-2))).Value;
        var hub = new Hub();
        var other = Guid.NewGuid();
        hub.Issues.Add(new FoundIssue(new IssueLink("octo-me", "shop", 41), "Someone else's",
            $"## Brief\n\nPasted: <!-- deskbar:task {ids[0]} -->\n\n## State\n\n- Owner: octo-me\n\n<!-- deskbar:task {other} -->\n", false));
        using var rig = new Rig(marked, hub: hub);

        rig.First();

        Assert.Single(rig.GitHub.Of("created-by"));
        Assert.Equal(["create octo-me/shop Task 1"], rig.GitHub.Of("create"));
        Assert.DoesNotContain(rig.Task(ids[0]).Issues, i => i.Link.Number == 41);
    }

    // FINAL REVIEW F5: a failed write is retried once EditGap has passed, even when the task did not change.
    [Fact]
    public void A_failed_close_is_retried_after_ten_minutes()
    {
        var hub = new Hub { StateAnswer = Result.Failure("HTTP 502") };
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board, hub: hub);
        rig.First();
        Assert.True(rig.Tasks.MarkDone(ids[0]).IsSuccess);

        rig.Next();
        Assert.Single(rig.GitHub.Of("state"));
        rig.Next(8);
        Assert.Single(rig.GitHub.Of("state"));

        hub.StateAnswer = Result.Success();
        rig.Next(2);
        Assert.Equal(2, rig.GitHub.Of("state").Count);
        Assert.True(rig.Task(ids[0]).BriefingSync.Value.Finished);
        // Said once, folded: it asks nothing of the user.
        Assert.Equal(["Could not close the GitHub issue [shop#1](https://github.com/octo-me/shop/issues/1): HTTP 502"], rig.Lines(ids[0]));
        Assert.All(rig.Task(ids[0]).Comments.Where(c => c.ByDeskbar), c => Assert.True(c.Settled.HasValue));
    }

    // FINAL REVIEW F5: a repository that refuses issues is said once, on the task that found out, and no other task tries.
    [Fact]
    public void A_repository_that_refuses_issues_gives_one_line_and_no_more_creates_this_run()
    {
        var hub = new Hub { CreateError = "Issues are disabled for this repo (HTTP 410)" };
        var (board, ids) = Board(Shop, Shop, Shop);
        using var rig = new Rig(board, hub: hub);

        rig.First();
        rig.Next(15);

        Assert.Single(rig.GitHub.Of("create"));
        Assert.Single(rig.Lines(ids[0]));
        Assert.Contains("octo-me/shop refuses new issues", rig.Lines(ids[0])[0]);
        Assert.Empty(rig.Lines(ids[1]));
        Assert.Empty(rig.Lines(ids[2]));
    }

    // FINAL REVIEW F5: a secondary rate limit is a 403 too, but about the moment, not the repository: the other tasks
    // still get their issues once it passes.
    [Fact]
    public void A_rate_limit_is_not_a_refusing_repository()
    {
        var hub = new Hub { CreateError = "You have exceeded a secondary rate limit (HTTP 403)" };
        var (board, _) = Board(Shop, Shop);
        using var rig = new Rig(board, hub: hub);

        rig.First();
        hub.CreateError = null;
        rig.Next();

        Assert.Equal(["create octo-me/shop Task 1", "create octo-me/shop Task 2"], rig.GitHub.Of("create"));
    }

    // FINAL REVIEW F6: one title, the first line cut to GitHub's 256 characters, for the create and the record alike, so
    // it never reads as a rename on the next tick.
    [Fact]
    public void A_long_two_line_title_is_cut_to_its_first_line_and_256_characters()
    {
        var (made, ids) = Board(Shop);
        var long300 = new string('x', 300);
        var board = made.Rename(ids[0], long300 + "\nsecond line", Made).Value;
        using var rig = new Rig(board);

        rig.First();
        rig.Next(3);

        var created = Assert.Single(rig.GitHub.Of("create"));
        var title = created["create octo-me/shop ".Length..];
        Assert.Equal(256, title.Length);
        Assert.DoesNotContain("second", title);
        Assert.Equal(title, rig.Task(ids[0]).BriefingSync.Value.Title);
        // Only the button's edit: the cut title is not read as a rename.
        Assert.Single(rig.GitHub.Of("edit"));
    }

    // FINAL REVIEW F8: states, renames, the opening, then body edits. With the budget nearly spent by edits that are due,
    // the opening still goes first.
    [Fact]
    public void Under_a_full_budget_the_opening_goes_before_body_edits()
    {
        // 60 tasks with issues whose bodies changed long ago, plus one new task wanting an issue.
        var (made, ids) = Board(Enumerable.Repeat(Shop, 61).ToArray());
        var board = ids.Take(60).Select((id, i) => (id, i)).Aggregate(made, (b, x) =>
        {
            var withIssue = b.AddIssue(x.id, new IssueLink("octo-me", "shop", 100 + x.i), IssueSide.Briefing, Made).Value;
            return withIssue.BriefingWritten(x.id, new BriefingSync("old", $"Task {x.i + 1}", false, Made.AddHours(-1))).Value;
        });
        using var rig = new Rig(board);

        rig.First();

        Assert.Equal(["create octo-me/shop Task 61"], rig.GitHub.Of("create"));
        // 58 body edits, the create and the new issue's own button edit are the 60 writes.
        Assert.Equal(59, rig.GitHub.Of("edit").Count);
        Assert.Equal("create octo-me/shop Task 61", rig.GitHub.Calls.First(c => c.StartsWith("create ") || c.StartsWith("edit ")));
    }

    // Final review, minors: the issue of a task finished on the board and in the record is closed and its body froze at
    // the close, so a later change of the body writes nothing; a rename still goes out.
    [Fact]
    public void A_finished_tasks_body_is_not_edited_but_a_rename_is()
    {
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board);
        rig.First();
        Assert.True(rig.Tasks.MarkDone(ids[0]).IsSuccess);
        rig.Next();
        Assert.Single(rig.GitHub.Of("state"));

        Assert.True(rig.Tasks.Describe(ids[0], "Written after it was done.").IsSuccess);
        rig.Next(15);
        // Only the button's edit, from before it was done.
        Assert.Single(rig.GitHub.Of("edit"));

        Assert.True(rig.Tasks.Rename(ids[0], "Speed up the shop").IsSuccess);
        rig.Next();
        Assert.Equal(["edit octo-me/shop#1 Task 1", "edit octo-me/shop#1 Speed up the shop"], rig.GitHub.Of("edit"));
    }

    // Final review, minors: a companion's grants are writes too, charged against the hour's budget.
    [Fact]
    public void A_companions_grants_count_against_the_budget()
    {
        var hub = new Hub { CompanionAnswer = Result.Success(new CompanionGrants(TaskIssueWriter.HourlyWrites, [])) };
        var (board, ids) = Board(Site);
        using var rig = new Rig(board, RepoSwitch("octo-me/site", true), hub);

        rig.First();

        Assert.Single(rig.GitHub.Of("companion"));
        Assert.Empty(rig.GitHub.Of("create"));
        Assert.Empty(rig.Task(ids[0]).Issues);
    }

    // PR 1 parked minor: the refusal line has its own kind, so a write line an earlier failure left on the task (said once
    // per kind per run) does not swallow it.
    [Fact]
    public void A_refusal_line_is_not_swallowed_by_an_earlier_write_line()
    {
        var hub = new Hub { CreateError = "gh timed out after 20 s" };
        var (board, ids) = Board(Shop);
        using var rig = new Rig(board, hub: hub);
        rig.First();
        Assert.Single(rig.Lines(ids[0]));

        hub.CreateError = "Issues are disabled for this repo (HTTP 410)";
        rig.Next(10);

        Assert.Equal(2, rig.Lines(ids[0]).Count);
        Assert.Contains("octo-me/shop refuses new issues", rig.Lines(ids[0])[1]);
    }

    // PR 1 parked minor: an edit or a state change refused because of the repository (archived, 403, 404, 410) is
    // remembered for the run as a create's refusal is: no task's issue there is written again, and one line is said.
    [Fact]
    public void An_archived_repository_stops_edits_for_the_run()
    {
        var hub = new Hub { EditAnswer = Result.Failure("Repository was archived so is read-only (HTTP 403)") };
        var (made, ids) = Board(Shop, Shop);
        var board = ids.Select((id, i) => (id, i)).Aggregate(made, (b, x) =>
            b.AddIssue(x.id, new IssueLink("octo-me", "shop", 100 + x.i), IssueSide.Briefing, Made).Value
                .BriefingWritten(x.id, new BriefingSync("old", $"Task {x.i + 1}", false, Made.AddHours(-1))).Value);
        using var rig = new Rig(board, hub: hub);

        rig.First();
        rig.Next(30);

        // The first edit found out; the second task's edit, due in the same tick, and every later one are held back.
        Assert.Single(rig.GitHub.Of("edit"));
        Assert.Single(rig.Lines(ids[0]));
        Assert.Contains("octo-me/shop refuses", rig.Lines(ids[0])[0]);
        Assert.Empty(rig.Lines(ids[1]));
    }

    // PR 1 parked minor: a task may hold several Filed threads in the target; every one is read before anything is created.
    [Fact]
    public void Every_filed_thread_in_the_target_is_checked_before_creating()
    {
        var (made, ids) = Board(Shop);
        var first = new IssueLink("octo-me", "shop", 7);
        var second = new IssueLink("octo-me", "shop", 8);
        var board = made.AddIssue(ids[0], first, IssueSide.Filed, Made).Value.AddIssue(ids[0], second, IssueSide.Filed, Made).Value;
        var hub = new Hub();
        hub.Issues.Add(new FoundIssue(first, "Someone else's", "No marker here\n", false));
        hub.Issues.Add(new FoundIssue(second, "Task 1", $"_Kept by Deskbar_\n\n<!-- deskbar:task {ids[0]} -->\n", false));
        using var rig = new Rig(board, hub: hub);

        rig.First();

        Assert.Equal(["read octo-me/shop#7", "read octo-me/shop#8"], rig.GitHub.Of("read"));
        Assert.Empty(rig.GitHub.Of("create"));
        Assert.Contains(rig.Task(ids[0]).Issues, i => i.Link == second && i.Side == IssueSide.Briefing);
    }

    // PR 1 parked minor: the look's reads are gh calls against the same hourly limit, so they are counted, and a look the
    // budget holds waits for a later tick (nothing is created blind).
    [Fact]
    public void Looking_for_an_earlier_issue_counts_against_the_budget()
    {
        // 60 tasks with issues whose bodies changed long ago spend the whole hour in edits; the last task wants a look
        // (it holds a Filed thread) and then an issue. With every read counted the look is held and nothing is created.
        var (made, ids) = Board(Enumerable.Repeat(Shop, 61).ToArray());
        var filed = new IssueLink("octo-me", "shop", 7);
        var board = ids.Take(60).Select((id, i) => (id, i)).Aggregate(made, (b, x) =>
        {
            var withIssue = b.AddIssue(x.id, new IssueLink("octo-me", "shop", 100 + x.i), IssueSide.Briefing, Made).Value;
            return withIssue.BriefingWritten(x.id, new BriefingSync("old", $"Task {x.i + 1}", false, Made.AddHours(-1))).Value;
        }).AddIssue(ids[60], filed, IssueSide.Filed, Made).Value;
        var hub = new Hub();
        hub.Issues.Add(new FoundIssue(filed, "Someone else's", "No marker\n", false));
        using var rig = new Rig(board, hub: hub);

        rig.First();

        // The opening goes first in the tick: its read takes write number 1, its create number 2, its button edit 3, and
        // the body edits fill the rest of the 60; the read being counted leaves one fewer edit than without it.
        Assert.Single(rig.GitHub.Of("read"));
        Assert.Equal(58, rig.GitHub.Of("edit").Count);
        Assert.Single(rig.GitHub.Of("create"));
    }

    // Review of task 7: a look is started only when the budget has room for its reads AND the create after it. With one
    // unit free the look would take it and the create be held, again every tick (a clean look is not remembered): so
    // nothing is read, and the create lands once the hour frees room.
    [Fact]
    public void A_look_the_budget_cannot_finish_is_not_started_and_the_create_still_lands()
    {
        var (made, ids) = Board(Enumerable.Repeat(Shop, 59).ToArray());
        var board = ids.Select((id, i) => (id, i)).Aggregate(made, (b, x) =>
            b.AddIssue(x.id, new IssueLink("octo-me", "shop", 100 + x.i), IssueSide.Briefing, Made).Value
                .BriefingWritten(x.id, new BriefingSync("old", $"Task {x.i + 1}", false, Made.AddHours(-1))).Value);
        var hub = new Hub();
        using var rig = new Rig(board, hub: hub);
        rig.First();
        Assert.Equal(59, rig.GitHub.Of("edit").Count);

        var late = rig.Tasks.Create("Late task", Maybe<Guid>.None, new TaskSession("sx", Shop, Made, Maybe<DateTimeOffset>.None)).Value;
        var filed = new IssueLink("octo-me", "shop", 7);
        hub.Issues.Add(new FoundIssue(filed, "Someone else's", "No marker\n", false));
        Assert.True(rig.Tasks.AddIssue(late.Id, filed, IssueSide.Filed, Made).IsSuccess);

        rig.Next(5);
        Assert.Empty(rig.GitHub.Of("read"));
        Assert.Empty(rig.GitHub.Of("create"));

        rig.Next(62);
        Assert.Single(rig.GitHub.Of("create"));
    }

    // Review of task 7: a refused create marks the repository, which also stops edits of an existing issue there.
    [Fact]
    public void A_refused_create_stops_edits_of_an_existing_issue_in_the_same_repository()
    {
        var hub = new Hub { CreateError = "Issues are disabled for this repo (HTTP 410)" };
        var (made, ids) = Board(Shop, Shop);
        // The first task holds an issue whose body is due an edit; the second wants one created.
        var board = made.AddIssue(ids[0], new IssueLink("octo-me", "shop", 100), IssueSide.Briefing, Made).Value
            .BriefingWritten(ids[0], new BriefingSync("old", "Task 1", false, Made.AddHours(-1))).Value;
        using var rig = new Rig(board, hub: hub);

        rig.First();
        var before = rig.GitHub.Of("edit").Count;
        Assert.Single(rig.GitHub.Of("create"));

        // Change the first task so that its body would be due again: the refusal holds it back.
        Assert.True(rig.Tasks.Describe(ids[0], "New words.").IsSuccess);
        rig.Next(15);

        Assert.Equal(before, rig.GitHub.Of("edit").Count);
    }
}
