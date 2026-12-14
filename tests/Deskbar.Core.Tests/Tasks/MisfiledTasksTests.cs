using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// MisfiledTasks and its move (Deskbar tasks bfa53bb3 and 19b09bce): which tasks look filed in the wrong workspace, where
// they belong, the move Deskbar makes, and what the two buttons under its line do. The board here mirrors the case that started it: a Gepha task filed in Deskbar
// because its session ran in the Deskbar checkout, with pull requests in gepha-geo repositories.
public class MisfiledTasksTests
{
    // Two groups: Deskbar (Deskbar, Deskbar site) and GPH (GPH, core-api, ecom-briefs); Meta stands alone.
    static readonly Guid DeskbarGroup = Guid.NewGuid();
    static readonly Guid GphGroup = Guid.NewGuid();
    static readonly Guid Deskbar = Guid.NewGuid();
    static readonly Guid DeskbarSite = Guid.NewGuid();
    static readonly Guid Gph = Guid.NewGuid();
    static readonly Guid CoreApi = Guid.NewGuid();
    static readonly Guid EcomBriefs = Guid.NewGuid();
    static readonly Guid Meta = Guid.NewGuid();

    const string DeskbarCheckout = @"E:\repos\TaskSpaces";
    const string CoreApisCheckout = @"E:\repos\gepha\core-apis";
    const string EcomBriefsCheckout = @"E:\repos\gepha\ecom\ecom-briefs";

    DateTimeOffset clock = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
    readonly TaskService tasks;

    public MisfiledTasksTests() => tasks = new TaskService(new MemoryTaskStore(), () => clock);

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // The workspaces as the app hands them over; ecom-briefs has its Folder set to its checkout, the others none.
    static IReadOnlyList<WorkspaceHome> Homes(Maybe<string> ecomBriefsRepo) =>
    [
        new(Deskbar, "Deskbar", DeskbarGroup, Maybe<string>.None, Maybe<string>.None),
        new(DeskbarSite, "Deskbar site", DeskbarGroup, Maybe<string>.None, Maybe<string>.None),
        new(Gph, "GPH", GphGroup, Maybe<string>.None, Maybe<string>.None),
        new(CoreApi, "core-api", GphGroup, Maybe<string>.None, Maybe<string>.None),
        new(EcomBriefs, "ecom-briefs", GphGroup, ecomBriefsRepo, MisfiledTasks.FolderKey(EcomBriefsCheckout)),
        new(Meta, "Meta", Maybe<Guid>.None, Maybe<string>.None, Maybe<string>.None),
    ];

    static readonly IReadOnlyList<WorkspaceHome> Workspaces = Homes("gepha-geo/ecom-briefs");

    // A task worked on in `folder`, on `workspace`, with pull requests in the given repositories.
    TaskItem Worked(string title, Maybe<Guid> workspace, string folder, params string[] pullRequests)
    {
        clock = clock.AddMinutes(1);
        var task = tasks.Create(title, workspace, tasks.NewSession(Guid.NewGuid().ToString(), folder)).Value;
        pullRequests.Select((repo, i) => tasks.AddPullRequest(task.Id, PullRequest(repo, i + 1))).ToList()
            .ForEach(added => Assert.True(added.IsSuccess));
        return tasks.Board.Tasks.Single(t => t.Id == task.Id);
    }

    static PullRequestLink PullRequest(string repo, int number) =>
        repo.Split('/') is [var owner, var name] ? new PullRequestLink(owner, name, number) : throw new ArgumentException(repo);

    IReadOnlyList<MisfiledMove> Moves() => MisfiledTasks.Moves(tasks.Board, Workspaces);

    // The board the Cartu task met: core-apis and stock work filed in GPH and core-api, Deskbar's own in Deskbar.
    void GephaHistory()
    {
        Worked("Stock sync", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Partners cache", CoreApi, CoreApisCheckout, "gepha-geo/core-apis", "gepha-geo/stock");
        Worked("Deploy fix", Gph, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Stock icon", Gph, @"E:\repos\gepha\stock", "gepha-geo/stock");
        Worked("Bar fix", Deskbar, DeskbarCheckout, "AppifySheets/Deskbar");
        Worked("Panel fix", Deskbar, DeskbarCheckout, "AppifySheets/Deskbar");
    }

    [Fact]
    public void A_task_whose_pull_requests_live_in_another_group_is_moved_there()
    {
        GephaHistory();
        var cartu = Worked("Cartu ProductList 500", Deskbar, DeskbarCheckout, "gepha-geo/core-apis", "gepha-geo/stock");

        var offer = Assert.Single(Moves());

        Assert.Equal(cartu.Id, offer.TaskId);
        Assert.Equal(Deskbar, offer.From);
        Assert.Equal(CoreApi, offer.To);
        Assert.StartsWith("Moved here from **Deskbar**", offer.Markdown);
        Assert.Contains("**core-api**", offer.Markdown);
        Assert.Contains("[gepha-geo/core-apis](https://github.com/gepha-geo/core-apis)", offer.Markdown);
    }

    [Fact]
    public void A_move_inside_the_same_group_is_never_made()
    {
        GephaHistory();
        Worked("Gepha work at the group's head", Gph, CoreApisCheckout, "gepha-geo/core-apis");

        Assert.Empty(Moves());
    }

    [Fact]
    public void Pull_requests_in_two_groups_say_nothing()
    {
        GephaHistory();
        Worked("Mixed", Meta, DeskbarCheckout, "gepha-geo/core-apis", "AppifySheets/Deskbar");

        Assert.Empty(Moves());
    }

    [Fact]
    public void A_repository_with_too_few_other_tasks_has_no_home()
    {
        Worked("The only other one", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Filed in Deskbar", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");

        Assert.Empty(Moves());
    }

    [Fact]
    public void A_repository_worked_on_from_everywhere_has_no_home()
    {
        Worked("One", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Two", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Three", Meta, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Four", DeskbarSite, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Filed in Deskbar", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");

        // Two of four other tasks in GPH is under two thirds.
        Assert.Empty(Moves());
    }

    [Fact]
    public void A_workspace_folder_on_the_repository_outweighs_misfiled_history()
    {
        // Eight ecom-briefs tasks were filed in Deskbar before the ecom-briefs workspace existed.
        Enumerable.Range(0, 8).ToList().ForEach(i => Worked($"Brief {i}", Deskbar, DeskbarCheckout, "gepha-geo/ecom-briefs"));
        var brief = Worked("New brief", Deskbar, DeskbarCheckout, "gepha-geo/ecom-briefs");

        var offers = MisfiledTasks.Moves(tasks.Board, Workspaces);
        Assert.Contains(offers, o => o.TaskId == brief.Id && o.To == EcomBriefs);
        // Without the Folder, the vote says Deskbar and nothing is offered.
        Assert.Empty(MisfiledTasks.Moves(tasks.Board, Homes(Maybe<string>.None)));
    }

    [Fact]
    public void Without_pull_requests_a_related_task_alone_is_not_enough()
    {
        GephaHistory();
        var cartu = Worked("Cartu", CoreApi, CoreApisCheckout);
        // This very task: a Deskbar change, related to a Gepha task, its session in the Deskbar checkout.
        var ask = Worked("Ask to move misfiled tasks", Deskbar, DeskbarCheckout);
        Assert.True(tasks.Relate(ask.Id, cartu.Id).IsSuccess);

        Assert.DoesNotContain(Moves(), o => o.TaskId == ask.Id);
    }

    [Fact]
    public void Without_pull_requests_a_related_task_and_the_folder_that_agree_make_a_move()
    {
        GephaHistory();
        var note = Worked("Temo's email", Gph, CoreApisCheckout);
        var misfiled = Worked("Cartu, before any pull request", Deskbar, CoreApisCheckout);
        Assert.True(tasks.Relate(misfiled.Id, note.Id).IsSuccess);

        var offer = Assert.Single(Moves(), o => o.TaskId == misfiled.Id);

        // The folder's home, the most specific: core-apis work is filed in core-api most.
        Assert.Equal(CoreApi, offer.To);
        Assert.Contains("\"Temo's email\"", offer.Markdown);
    }

    [Fact]
    public void Closed_tasks_free_tasks_and_ones_already_moved_are_left_alone()
    {
        GephaHistory();
        var closed = Worked("Closed", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        // Its session still runs, which Close refuses unless it stops Claude too.
        Assert.True(tasks.Close(closed.Id, stoppingClaude: true).IsSuccess);
        Worked("Free", Maybe<Guid>.None, DeskbarCheckout, "gepha-geo/core-apis");
        var offered = Worked("Moved once", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);

        Assert.Empty(Moves());
        Assert.True(tasks.Board.Tasks.Single(t => t.Id == offered.Id).MoveOffered);
    }

    [Fact]
    public void A_misfiled_task_is_moved_with_a_Deskbar_line_and_nothing_else_changes()
    {
        GephaHistory();
        var cartu = Worked("Cartu", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        var before = tasks.Board.Tasks.Single(t => t.Id == cartu.Id);

        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);

        var after = tasks.Board.Tasks.Single(t => t.Id == cartu.Id);
        var line = after.Comments.Last();
        Assert.Equal(CoreApi, after.WorkspaceId.Value);
        Assert.True(after.MoveOffered);
        Assert.True(line.ByDeskbar);
        Assert.False(line.Asks);
        // The line names where it came from, for "Move back to Deskbar".
        Assert.True(line.MovedHere);
        Assert.Equal(Deskbar, line.OffersMove.Value);
        Assert.False(line.Settled.HasValue);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.Assignee, after.Assignee);
        Assert.Equal(before.Question, after.Question);
        // A second sweep moves nothing more.
        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);
        Assert.Single(tasks.Board.Tasks.Single(t => t.Id == cartu.Id).Comments, c => c.OffersMove.HasValue);
    }

    [Fact]
    public void Move_back_returns_the_task_and_it_is_never_moved_again()
    {
        GephaHistory();
        var cartu = Worked("Cartu", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);
        var line = tasks.Board.Tasks.Single(t => t.Id == cartu.Id).Comments.Single(c => c.OffersMove.HasValue);

        Assert.True(tasks.AnswerMoveOffer(line.Id, true, "Deskbar").IsSuccess);

        var back = tasks.Board.Tasks.Single(t => t.Id == cartu.Id);
        Assert.Equal(Deskbar, back.WorkspaceId.Value);
        Assert.True(back.Comments.Single(c => c.Id == line.Id).Settled.HasValue);
        Assert.Equal("Moved back to **Deskbar**.", back.Comments.Last().Markdown);
        Assert.True(back.Comments.Last().Settled.HasValue);
        // The evidence still points at core-api, and the sweep leaves it alone.
        Assert.Empty(Moves());
        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);
        Assert.Equal(Deskbar, tasks.Board.Tasks.Single(t => t.Id == cartu.Id).WorkspaceId.Value);
        // A second click finds the line answered and changes nothing.
        Assert.True(tasks.AnswerMoveOffer(line.Id, false, "Deskbar").IsFailure);
    }

    [Fact]
    public void Keep_it_here_leaves_the_task_where_it_was_moved()
    {
        GephaHistory();
        var cartu = Worked("Cartu", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);
        var line = tasks.Board.Tasks.Single(t => t.Id == cartu.Id).Comments.Single(c => c.OffersMove.HasValue);

        Assert.True(tasks.AnswerMoveOffer(line.Id, false, "Deskbar").IsSuccess);

        var kept = tasks.Board.Tasks.Single(t => t.Id == cartu.Id);
        Assert.Equal(CoreApi, kept.WorkspaceId.Value);
        Assert.True(kept.Comments.Single(c => c.Id == line.Id).Settled.HasValue);
        Assert.Equal("Kept in this workspace.", kept.Comments.Last().Markdown);
        Assert.Empty(Moves());
    }

    // An older build's offer as it was written: a Deskbar line naming the target, the task marked, nothing moved.
    TaskBoard WithOldOffer(Guid task, Guid target, Guid offerId) =>
        new(tasks.Board.Tasks.Select(t => t.Id == task
            ? t with
            {
                MoveOffered = true,
                Comments = [.. t.Comments, new TaskComment(offerId, TaskComment.DeskbarAuthor, clock, "This task's work looks like **Deskbar**'s") { OffersMove = target }],
            }
            : t).ToArray());

    // The task that started 19b09bce: an older build offered to move it to Deskbar, nobody clicked, and it sat in GPH.
    [Fact]
    public void An_offer_an_older_build_left_unanswered_is_carried_out_and_settled()
    {
        GephaHistory();
        var nudge = Worked("Deskbar nudges a session when its CI finishes", Gph, CoreApisCheckout, "AppifySheets/Deskbar");
        var offerId = Guid.NewGuid();
        var board = WithOldOffer(nudge.Id, Deskbar, offerId);

        var move = Assert.Single(MisfiledTasks.Moves(board, Workspaces));
        Assert.Equal((Gph, Deskbar, offerId), (move.From, move.To, move.Offer.Value));
        // The user moved it by hand between the look and the move: refused.
        Assert.True(board.MoveMisfiled(move with { From = CoreApi }, clock, Guid.NewGuid()).IsFailure);

        var moved = board.MoveMisfiled(move, clock, Guid.NewGuid()).Value;

        var after = moved.Tasks.Single(t => t.Id == nudge.Id);
        Assert.Equal(Deskbar, after.WorkspaceId.Value);
        Assert.True(after.Comments.Single(c => c.Id == offerId).Settled.HasValue);
        var line = after.Comments.Last();
        Assert.True(line.MovedHere);
        Assert.Equal(Gph, line.OffersMove.Value);
        Assert.StartsWith("Moved here from **GPH**", line.Markdown);
        Assert.Empty(MisfiledTasks.Moves(moved, Workspaces));
    }

    // Review finding 1: the old line never said where the task was, so its target alone must not move a task the user has
    // placed since; today's evidence decides.
    [Fact]
    public void An_old_offer_whose_evidence_no_longer_holds_moves_nothing()
    {
        GephaHistory();
        var placed = Worked("Placed in Deskbar by hand", Deskbar, DeskbarCheckout, "AppifySheets/Deskbar");

        Assert.Empty(MisfiledTasks.Moves(WithOldOffer(placed.Id, CoreApi, Guid.NewGuid()), Workspaces));
    }

    // Review findings 1 and 2: a hand move answers every open move line, so the sweep never takes the task back and no
    // stale "Move back to …" stays under the line.
    [Fact]
    public void A_hand_move_settles_the_open_move_line()
    {
        GephaHistory();
        var cartu = Worked("Cartu", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);
        var line = tasks.Board.Tasks.Single(t => t.Id == cartu.Id).Comments.Single(c => c.OffersMove.HasValue);

        Assert.True(tasks.MoveTo(cartu.Id, Deskbar).IsSuccess);

        Assert.True(tasks.Board.Tasks.Single(t => t.Id == cartu.Id).Comments.Single(c => c.Id == line.Id).Settled.HasValue);
        Assert.True(tasks.AnswerMoveOffer(line.Id, true, "Deskbar").IsFailure);
        Assert.Empty(Moves());
    }

    [Fact]
    public void A_task_s_own_subtasks_do_not_outvote_its_move_and_move_with_it()
    {
        Worked("One", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Two", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Three", Gph, CoreApisCheckout, "gepha-geo/core-apis");
        var parent = Worked("Misfiled parent", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        var subtasks = new[] { "Step 1", "Step 2" }
            .Select(title => Worked(title, Deskbar, DeskbarCheckout, "gepha-geo/core-apis"))
            .ToArray();
        subtasks.ToList().ForEach(s => Assert.True(tasks.SetParent(s.Id, parent.Id).IsSuccess));

        // Counted with the subtasks, three of five votes is under two thirds; without them it is three of three.
        var offer = Assert.Single(Moves());
        Assert.Equal(parent.Id, offer.TaskId);

        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);
        Assert.All(subtasks, s => Assert.Equal(CoreApi, tasks.Board.Tasks.Single(t => t.Id == s.Id).WorkspaceId.Value));

        // Move back takes them back too.
        var line = tasks.Board.Tasks.Single(t => t.Id == parent.Id).Comments.Single(c => c.OffersMove.HasValue);
        Assert.True(tasks.AnswerMoveOffer(line.Id, true, "Deskbar").IsSuccess);
        Assert.All(subtasks, s => Assert.Equal(Deskbar, tasks.Board.Tasks.Single(t => t.Id == s.Id).WorkspaceId.Value));
    }

    // Deskbar task 1afff19c: a misfiled task's closed subtask went on sitting in the wrong workspace, and its session
    // folder in that workspace's guesses, so the add box there asked for a folder on every start.
    [Fact]
    public void A_move_takes_closed_subtasks_too_and_a_hand_move_takes_them_all()
    {
        Worked("One", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Two", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        var parent = Worked("Misfiled parent", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        var done = Worked("Done step", Deskbar, CoreApisCheckout);
        var open = Worked("Open step", Deskbar, CoreApisCheckout);
        var mine = Worked("Filed elsewhere by hand", Meta, CoreApisCheckout);
        new[] { done, open, mine }.ToList().ForEach(s => Assert.True(tasks.SetParent(s.Id, parent.Id).IsSuccess));
        Assert.True(tasks.Close(done.Id, stoppingClaude: true, anyway: true).IsSuccess);
        Maybe<Guid> WhereIs(TaskItem t) => tasks.Board.Tasks.Single(x => x.Id == t.Id).WorkspaceId;

        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);
        Assert.Equal(CoreApi, WhereIs(done).Value);
        Assert.Equal(CoreApi, WhereIs(open).Value);
        // A subtask the user filed in another workspace himself stays there.
        Assert.Equal(Meta, WhereIs(mine).Value);

        // A move by hand takes them as well, open and closed.
        Assert.True(tasks.MoveTo(parent.Id, Gph).IsSuccess);
        Assert.Equal(Gph, WhereIs(done).Value);
        Assert.Equal(Gph, WhereIs(open).Value);
        Assert.Equal(Meta, WhereIs(mine).Value);
    }

    // Deskbar task 1afff19c: the folder a task filed in the wrong workspace worked in belongs to another group's workspace,
    // so the wrong one leaves it out of its guesses; folders at home there, or used from everywhere, stay.
    [Fact]
    public void A_folder_whose_home_is_another_group_is_foreign_to_a_workspace()
    {
        Worked("One", CoreApi, CoreApisCheckout);
        Worked("Two", Gph, CoreApisCheckout);
        Worked("Bar fix", Deskbar, DeskbarCheckout);
        // Left behind in Deskbar, closed: still a session in core-apis on Deskbar's board.
        var stray = Worked("Stray", Deskbar, CoreApisCheckout);
        Assert.True(tasks.Close(stray.Id, stoppingClaude: true, anyway: true).IsSuccess);
        // A scratch folder used from both groups, once each: no home, so a guess wherever it was used.
        Worked("Scratch A", Deskbar, @"E:\scratch");
        Worked("Scratch B", Gph, @"E:\scratch");

        var foreign = MisfiledTasks.ForeignFolders(tasks.Board, Workspaces, Deskbar);
        Assert.Contains(MisfiledTasks.FolderKey(CoreApisCheckout), foreign);
        Assert.DoesNotContain(MisfiledTasks.FolderKey(DeskbarCheckout), foreign);
        Assert.DoesNotContain(@"E:\scratch", foreign);
        // Inside its own group core-apis is at home, in GPH as much as in core-api.
        Assert.DoesNotContain(MisfiledTasks.FolderKey(CoreApisCheckout), MisfiledTasks.ForeignFolders(tasks.Board, Workspaces, Gph));
        // A workspace's Folder makes the home on its own: ecom-briefs is GPH's even with no task worked there.
        Worked("Brief", Deskbar, EcomBriefsCheckout);
        Assert.Contains(MisfiledTasks.FolderKey(EcomBriefsCheckout), MisfiledTasks.ForeignFolders(tasks.Board, Workspaces, Deskbar));

        // And the guesses leave both out: a new task in Deskbar is offered only what is Deskbar's or nobody's, newest first.
        Assert.Equal([@"E:\scratch", DeskbarCheckout],
            ClaudeStart.NewTaskFolders(Deskbar, Maybe<Guid>.None, tasks.Board, [],
                foreign: MisfiledTasks.ForeignFolders(tasks.Board, Workspaces, Deskbar)));
        // A subtask still gets its parent's repo first, foreign or not: it continues the parent's work.
        Assert.Equal(MisfiledTasks.FolderKey(CoreApisCheckout),
            ClaudeStart.NewTaskFolders(Deskbar, stray.Id, tasks.Board, [],
                foreign: MisfiledTasks.ForeignFolders(tasks.Board, Workspaces, Deskbar))[0]);
    }

    // Review of 1afff19c: a task the user kept in this workspace after a move ("Keep it here") keeps its folder a guess.
    [Fact]
    public void A_folder_of_a_task_kept_here_after_a_move_stays_a_guess()
    {
        Worked("One", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Two", Gph, CoreApisCheckout, "gepha-geo/core-apis");
        var kept = Worked("Kept here", Deskbar, CoreApisCheckout, "gepha-geo/core-apis");
        Assert.Contains(MisfiledTasks.FolderKey(CoreApisCheckout), MisfiledTasks.ForeignFolders(tasks.Board, Workspaces, Deskbar));

        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);
        var line = tasks.Board.Tasks.Single(t => t.Id == kept.Id).Comments.Single(c => c.OffersMove.HasValue);
        Assert.True(tasks.AnswerMoveOffer(line.Id, true, "Deskbar").IsSuccess);

        Assert.DoesNotContain(MisfiledTasks.FolderKey(CoreApisCheckout), MisfiledTasks.ForeignFolders(tasks.Board, Workspaces, Deskbar));
    }

    [Fact]
    public void A_move_leaves_the_task_s_last_change_where_it_was()
    {
        GephaHistory();
        var cartu = Worked("Cartu", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        var before = tasks.Board.Tasks.Single(t => t.Id == cartu.Id).UpdatedAt;
        clock = clock.AddHours(1);

        Assert.True(tasks.MoveMisfiled(Workspaces).IsSuccess);

        Assert.Equal(before, tasks.Board.Tasks.Single(t => t.Id == cartu.Id).UpdatedAt);
    }

    [Theory]
    [InlineData("[core]\n\tbare = false\n[remote \"origin\"]\n\turl = https://github.com/AppifySheets/Deskbar.git\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n", "appifysheets/deskbar")]
    [InlineData("[remote \"origin\"]\n  url = git@github.com:gepha-geo/core-apis.git\n", "gepha-geo/core-apis")]
    [InlineData("[remote \"origin\"]\r\n\turl = https://github.com/gepha-geo/ecom-briefs\r\n", "gepha-geo/ecom-briefs")]
    [InlineData("[remote \"upstream\"]\n\turl = https://github.com/other/repo.git\n[remote \"origin\"]\n\turl = https://github.com/me/fork.git\n", "me/fork")]
    public void GitOrigin_reads_the_origin_remote_as_owner_and_repo(string config, string expected) =>
        Assert.Equal(expected, GitOrigin.RepoOf(config).Value);

    [Theory]
    [InlineData("[core]\n\tbare = false\n")]
    [InlineData("[remote \"upstream\"]\n\turl = https://github.com/other/repo.git\n")]
    [InlineData("[remote \"origin\"]\n\turl = https://dev.azure.com/org/project/_git/repo\n")]
    public void GitOrigin_without_a_GitHub_origin_is_none(string config) =>
        Assert.True(GitOrigin.RepoOf(config).HasNoValue);
}
