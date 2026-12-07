using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// MisfiledTasks and its offer (Deskbar task bfa53bb3): which tasks look filed in the wrong workspace, where they belong,
// and what answering the offer does. The board here mirrors the case that started it: a Gepha task filed in Deskbar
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

    IReadOnlyList<MoveOffer> Offers() => MisfiledTasks.Offers(tasks.Board, Workspaces);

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
    public void A_task_whose_pull_requests_live_in_another_group_is_offered_a_move_there()
    {
        GephaHistory();
        var cartu = Worked("Cartu ProductList 500", Deskbar, DeskbarCheckout, "gepha-geo/core-apis", "gepha-geo/stock");

        var offer = Assert.Single(Offers());

        Assert.Equal(cartu.Id, offer.TaskId);
        Assert.Equal(CoreApi, offer.To);
        Assert.Contains("**core-api**", offer.Markdown);
        Assert.Contains("[gepha-geo/core-apis](https://github.com/gepha-geo/core-apis)", offer.Markdown);
    }

    [Fact]
    public void A_move_inside_the_same_group_is_never_offered()
    {
        GephaHistory();
        Worked("Gepha work at the group's head", Gph, CoreApisCheckout, "gepha-geo/core-apis");

        Assert.Empty(Offers());
    }

    [Fact]
    public void Pull_requests_in_two_groups_say_nothing()
    {
        GephaHistory();
        Worked("Mixed", Meta, DeskbarCheckout, "gepha-geo/core-apis", "AppifySheets/Deskbar");

        Assert.Empty(Offers());
    }

    [Fact]
    public void A_repository_with_too_few_other_tasks_has_no_home()
    {
        Worked("The only other one", CoreApi, CoreApisCheckout, "gepha-geo/core-apis");
        Worked("Filed in Deskbar", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");

        Assert.Empty(Offers());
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
        Assert.Empty(Offers());
    }

    [Fact]
    public void A_workspace_folder_on_the_repository_outweighs_misfiled_history()
    {
        // Eight ecom-briefs tasks were filed in Deskbar before the ecom-briefs workspace existed.
        Enumerable.Range(0, 8).ToList().ForEach(i => Worked($"Brief {i}", Deskbar, DeskbarCheckout, "gepha-geo/ecom-briefs"));
        var brief = Worked("New brief", Deskbar, DeskbarCheckout, "gepha-geo/ecom-briefs");

        var offers = MisfiledTasks.Offers(tasks.Board, Workspaces);
        Assert.Contains(offers, o => o.TaskId == brief.Id && o.To == EcomBriefs);
        // Without the Folder, the vote says Deskbar and nothing is offered.
        Assert.Empty(MisfiledTasks.Offers(tasks.Board, Homes(Maybe<string>.None)));
    }

    [Fact]
    public void Without_pull_requests_a_related_task_alone_is_not_enough()
    {
        GephaHistory();
        var cartu = Worked("Cartu", CoreApi, CoreApisCheckout);
        // This very task: a Deskbar change, related to a Gepha task, its session in the Deskbar checkout.
        var ask = Worked("Ask to move misfiled tasks", Deskbar, DeskbarCheckout);
        Assert.True(tasks.Relate(ask.Id, cartu.Id).IsSuccess);

        Assert.DoesNotContain(Offers(), o => o.TaskId == ask.Id);
    }

    [Fact]
    public void Without_pull_requests_a_related_task_and_the_folder_that_agree_make_an_offer()
    {
        GephaHistory();
        var note = Worked("Temo's email", Gph, CoreApisCheckout);
        var misfiled = Worked("Cartu, before any pull request", Deskbar, CoreApisCheckout);
        Assert.True(tasks.Relate(misfiled.Id, note.Id).IsSuccess);

        var offer = Assert.Single(Offers(), o => o.TaskId == misfiled.Id);

        // The folder's home, the most specific: core-apis work is filed in core-api most.
        Assert.Equal(CoreApi, offer.To);
        Assert.Contains("\"Temo's email\"", offer.Markdown);
    }

    [Fact]
    public void Closed_tasks_subtasks_free_tasks_and_ones_already_offered_are_left_alone()
    {
        GephaHistory();
        var closed = Worked("Closed", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        // Its session still runs, which Close refuses unless it stops Claude too.
        Assert.True(tasks.Close(closed.Id, stoppingClaude: true).IsSuccess);
        Worked("Free", Maybe<Guid>.None, DeskbarCheckout, "gepha-geo/core-apis");
        var offered = Worked("Offered", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        Assert.True(tasks.OfferMoves(Workspaces).IsSuccess);

        Assert.Empty(Offers());
        Assert.True(tasks.Board.Tasks.Single(t => t.Id == offered.Id).MoveOffered);
    }

    [Fact]
    public void An_offer_is_a_Deskbar_line_with_the_workspace_and_changes_nothing_else()
    {
        GephaHistory();
        var cartu = Worked("Cartu", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        var before = tasks.Board.Tasks.Single(t => t.Id == cartu.Id);

        Assert.True(tasks.OfferMoves(Workspaces).IsSuccess);

        var after = tasks.Board.Tasks.Single(t => t.Id == cartu.Id);
        var line = after.Comments.Last();
        Assert.True(line.ByDeskbar);
        Assert.False(line.Asks);
        Assert.Equal(CoreApi, line.OffersMove.Value);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.Assignee, after.Assignee);
        Assert.Equal(before.Question, after.Question);
        Assert.Equal(Deskbar, after.WorkspaceId.Value);
        // A second sweep offers nothing more.
        Assert.True(tasks.OfferMoves(Workspaces).IsSuccess);
        Assert.Single(tasks.Board.Tasks.Single(t => t.Id == cartu.Id).Comments, c => c.OffersMove.HasValue);
    }

    [Fact]
    public void Move_moves_the_task_and_settles_the_offer_with_a_folded_line()
    {
        GephaHistory();
        var cartu = Worked("Cartu", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        Assert.True(tasks.OfferMoves(Workspaces).IsSuccess);
        var offer = tasks.Board.Tasks.Single(t => t.Id == cartu.Id).Comments.Single(c => c.OffersMove.HasValue);

        Assert.True(tasks.AnswerMoveOffer(offer.Id, true, "core-api").IsSuccess);

        var moved = tasks.Board.Tasks.Single(t => t.Id == cartu.Id);
        Assert.Equal(CoreApi, moved.WorkspaceId.Value);
        Assert.True(moved.Comments.Single(c => c.Id == offer.Id).Settled.HasValue);
        Assert.Equal("Moved to **core-api**.", moved.Comments.Last().Markdown);
        Assert.True(moved.Comments.Last().Settled.HasValue);
        // A second click finds the offer answered and changes nothing.
        Assert.True(tasks.AnswerMoveOffer(offer.Id, false, "core-api").IsFailure);
        Assert.Equal(CoreApi, tasks.Board.Tasks.Single(t => t.Id == cartu.Id).WorkspaceId.Value);
    }

    [Fact]
    public void Keep_it_here_leaves_the_task_and_the_offer_never_returns()
    {
        GephaHistory();
        var cartu = Worked("Cartu", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        Assert.True(tasks.OfferMoves(Workspaces).IsSuccess);
        var offer = tasks.Board.Tasks.Single(t => t.Id == cartu.Id).Comments.Single(c => c.OffersMove.HasValue);

        Assert.True(tasks.AnswerMoveOffer(offer.Id, false, "core-api").IsSuccess);

        var kept = tasks.Board.Tasks.Single(t => t.Id == cartu.Id);
        Assert.Equal(Deskbar, kept.WorkspaceId.Value);
        Assert.True(kept.Comments.Single(c => c.Id == offer.Id).Settled.HasValue);
        Assert.Empty(Offers());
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
        var offer = Assert.Single(Offers());
        Assert.Equal(parent.Id, offer.TaskId);

        Assert.True(tasks.OfferMoves(Workspaces).IsSuccess);
        var line = tasks.Board.Tasks.Single(t => t.Id == parent.Id).Comments.Single(c => c.OffersMove.HasValue);
        Assert.True(tasks.AnswerMoveOffer(line.Id, true, "core-api").IsSuccess);

        Assert.All(subtasks, s => Assert.Equal(CoreApi, tasks.Board.Tasks.Single(t => t.Id == s.Id).WorkspaceId.Value));
    }

    [Fact]
    public void An_offer_leaves_the_task_s_last_change_where_it_was()
    {
        GephaHistory();
        var cartu = Worked("Cartu", Deskbar, DeskbarCheckout, "gepha-geo/core-apis");
        var before = tasks.Board.Tasks.Single(t => t.Id == cartu.Id).UpdatedAt;
        clock = clock.AddHours(1);

        Assert.True(tasks.OfferMoves(Workspaces).IsSuccess);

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
