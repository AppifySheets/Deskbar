using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// InboxPlacement (part 2 of the PR comment watch, spec "The flow" steps 8 and 9; plan Task 4): the workspace and local
// clone a thread the Claude inbox takes goes to. A workspace whose own Folder is a clone of the repository comes first,
// then the newest session folder on the board that is one, each for the thread's own repository before one its body links;
// then a clone beside a known checkout, then the folder holding the newest checkout, and nothing only on a board where no
// session ever ran (Deskbar task 2ee391df: a thread always gets a session).
[Trait("Category", "WindowsOnly")]
public class InboxPlacementTests
{
    static readonly Guid Deskbar = Guid.NewGuid();
    static readonly Guid EcomBriefs = Guid.NewGuid();
    static readonly Guid Gph = Guid.NewGuid();

    const string EcomBriefsCheckout = @"E:\repos\gepha\ecom-briefs";
    const string CoreApisCheckout = @"E:\repos\gepha\core-apis";
    const string OldCoreApisCheckout = @"D:\old\core-apis";

    DateTimeOffset clock = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    readonly TaskService tasks;

    public InboxPlacementTests() => tasks = new TaskService(new MemoryTaskStore(), () => clock);

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // The git origins of the folders this PC has, by folder; a folder not listed has no GitHub origin.
    static readonly Dictionary<string, string> Origins = new(StringComparer.OrdinalIgnoreCase)
    {
        [EcomBriefsCheckout] = "gepha-geo/ecom-briefs",
        [CoreApisCheckout] = "Gepha-Geo/Core-Apis",
        [OldCoreApisCheckout] = "gepha-geo/core-apis",
        [@"E:\repos\TaskSpaces"] = "AppifySheets/Deskbar",
    };

    static Maybe<string> OriginOf(string folder) => Origins.TryGetValue(folder, out var repo) ? repo : Maybe<string>.None;

    static IReadOnlyList<WorkspaceHome> Homes(Maybe<string> ecomBriefsFolder) =>
    [
        new(Deskbar, "Deskbar", Maybe<Guid>.None, Maybe<string>.None, Maybe<string>.None),
        new(EcomBriefs, "ecom-briefs", Maybe<Guid>.None, "gepha-geo/ecom-briefs", ecomBriefsFolder),
        new(Gph, "GPH", Maybe<Guid>.None, Maybe<string>.None, Maybe<string>.None),
    ];

    void Worked(Maybe<Guid> workspace, string folder)
    {
        clock = clock.AddMinutes(1);
        Assert.True(tasks.Create("work", workspace, tasks.NewSession(Guid.NewGuid().ToString(), folder)).IsSuccess);
    }

    // A task with a GitHub thread in a repository whose session ran outside any clone, so only the thread ties it to the repository.
    void Threaded(Maybe<Guid> workspace, string repo, int number, IssueKind kind = IssueKind.PullRequest, IssueSide side = IssueSide.Picked)
    {
        clock = clock.AddMinutes(1);
        var task = tasks.Create("thread", workspace, tasks.NewSession(Guid.NewGuid().ToString(), @"C:\notes"));
        Assert.True(task.IsSuccess);
        Assert.True(tasks.AddIssue(task.Value.Id, new IssueLink(repo.Split('/')[0], repo.Split('/')[1], number, kind), side).IsSuccess);
    }

    [Fact]
    public void A_workspace_whose_folder_is_the_repository_gives_the_workspace_and_its_folder()
    {
        Worked(Gph, CoreApisCheckout);

        var place = InboxPlacement.Place(["gepha-geo/ecom-briefs"], Homes(EcomBriefsCheckout), tasks.Board, OriginOf, _ => true, _ => true);

        Assert.Equal(EcomBriefs, place.Workspace);
        Assert.Equal(EcomBriefsCheckout, place.Folder);
    }

    [Fact]
    public void A_workspace_folder_that_is_gone_still_gives_the_workspace_but_no_folder()
    {
        var place = InboxPlacement.Place(["gepha-geo/ecom-briefs"], Homes(EcomBriefsCheckout), tasks.Board, OriginOf, _ => false, _ => true);

        Assert.Equal(EcomBriefs, place.Workspace);
        Assert.False(place.Folder.HasValue);
    }

    [Fact]
    public void Without_a_workspace_the_newest_session_folder_on_the_repository_gives_both()
    {
        Worked(Deskbar, OldCoreApisCheckout);
        // The newest, in a worktree of the clone: the clone is the folder, the worktree is one topic's.
        Worked(Gph, CoreApisCheckout + @"\.claude\worktrees\fix-login");
        Worked(Deskbar, @"E:\repos\TaskSpaces");

        var place = InboxPlacement.Place(["gepha-geo/core-apis"], Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true, _ => true);

        Assert.Equal(Gph, place.Workspace);
        Assert.Equal(CoreApisCheckout, place.Folder);
    }

    // Deskbar task 5ae73526: stock#716 came in minutes after a one-off task filed in no workspace had a session in the
    // stock clone, and copied its "no workspace". The folder is still the newest session's; the workspace is the newest
    // filed task's in a clone of the repository.
    [Fact]
    public void A_newest_session_whose_task_is_in_no_workspace_leaves_the_workspace_to_the_newest_filed_one()
    {
        Worked(Gph, CoreApisCheckout);
        Worked(Maybe<Guid>.None, CoreApisCheckout + @"\.claude\worktrees\one-off");

        var place = InboxPlacement.Place(["gepha-geo/core-apis"], Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true, _ => true);

        Assert.Equal(Gph, place.Workspace);
        Assert.Equal(CoreApisCheckout, place.Folder);
    }

    [Fact]
    public void A_repository_only_unfiled_tasks_ran_in_still_places_in_no_workspace()
    {
        Worked(Maybe<Guid>.None, CoreApisCheckout);

        var place = InboxPlacement.Place(["gepha-geo/core-apis"], Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true, _ => true);

        Assert.False(place.Workspace.HasValue);
        Assert.Equal(CoreApisCheckout, place.Folder);
    }

    // Deskbar task 86525640: intra-old has no clone here, so the folder is a guess and says nothing about a workspace, but
    // a task filed in one already has a thread in intra-old. An unfiled task's thread there says nothing.
    [Theory]
    [InlineData(IssueKind.PullRequest)]
    [InlineData(IssueKind.Issue)]
    public void A_repository_with_no_clone_takes_the_workspace_of_a_filed_task_with_a_thread_in_it(IssueKind kind)
    {
        Worked(Deskbar, @"E:\repos\TaskSpaces");
        Threaded(Gph, "Gepha-Geo/Intra-Old", 100, kind);
        Threaded(Maybe<Guid>.None, "gepha-geo/intra-old", 102, kind);

        var place = InboxPlacement.Place(["gepha-geo/intra-old"], Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true, _ => true);

        Assert.Equal(Gph, place.Workspace);
        Assert.Equal(@"E:\repos", place.Folder);
        Assert.Equal("gepha-geo/intra-old", place.NoClone);
    }

    [Theory]
    [InlineData(IssueSide.Filed)]
    [InlineData(IssueSide.Asked)]
    public void A_thread_a_task_only_filed_or_asked_on_in_a_colleague_s_repository_is_no_vote(IssueSide side)
    {
        Threaded(Gph, "someone/theirs", 7, side: side);

        Assert.False(InboxPlacement.Place(["someone/theirs"], Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true, _ => true).Workspace.HasValue);
    }

    [Fact]
    public void One_stray_newer_thread_does_not_outvote_the_tasks_that_belong_to_the_repository()
    {
        Threaded(Gph, "gepha-geo/intra-old", 100);
        Threaded(Gph, "gepha-geo/intra-old", 101);
        Threaded(Deskbar, "gepha-geo/intra-old", 102);

        Assert.Equal(Gph, InboxPlacement.Place(["gepha-geo/intra-old"], Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true, _ => true).Workspace);
    }

    // A tracker repository's earlier threads were about other projects: the home of the code this one links says more.
    [Fact]
    public void A_linked_repository_s_known_home_outranks_where_a_tracker_s_earlier_threads_were_filed()
    {
        Worked(Gph, CoreApisCheckout);
        Threaded(Deskbar, "eurocredit/tracker", 4);

        var place = InboxPlacement.Place(["eurocredit/tracker", "gepha-geo/core-apis"], Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true, _ => true);

        Assert.Equal(Gph, place.Workspace);
        Assert.Equal(CoreApisCheckout, place.Folder);
    }

    [Fact]
    public void A_session_folder_that_is_gone_is_passed_over_for_an_older_one_that_is_there()
    {
        Worked(Deskbar, OldCoreApisCheckout);
        Worked(Gph, CoreApisCheckout);

        var place = InboxPlacement.Place(["gepha-geo/core-apis"], Homes(Maybe<string>.None), tasks.Board, OriginOf,
            folder => !string.Equals(folder, CoreApisCheckout, StringComparison.OrdinalIgnoreCase), _ => true);

        Assert.Equal(Deskbar, place.Workspace);
        Assert.Equal(OldCoreApisCheckout, place.Folder);
    }

    [Fact]
    public void A_repository_this_PC_has_no_clone_of_starts_in_the_folder_that_holds_the_newest_checkout()
    {
        Worked(Gph, CoreApisCheckout);
        Worked(Deskbar, @"E:\repos\TaskSpaces");

        var place = InboxPlacement.Place(["someone/elsewhere"], Homes(EcomBriefsCheckout), tasks.Board, OriginOf, _ => true, _ => true);

        Assert.False(place.Workspace.HasValue);
        Assert.Equal(@"E:\repos", place.Folder);
        Assert.Equal("someone/elsewhere", place.NoClone);
    }

    [Fact]
    public void On_a_board_where_no_session_ever_ran_a_repository_with_no_clone_places_nowhere()
    {
        var place = InboxPlacement.Place(["someone/elsewhere"], Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true, _ => true);

        Assert.False(place.Workspace.HasValue);
        Assert.False(place.Folder.HasValue);
    }

    // BackendAPITasks#4 (Deskbar task 2ee391df): a tracker repository whose clone no session ran in, linking the code
    // repository whose sessions ran in the Services workspace.
    const string TrackerClone = @"E:\repos\BackendAPITasks";
    const string CrmCheckout = @"E:\repos\EuroCredit.CRM2Alta.API";
    static readonly Guid Services = Guid.NewGuid();

    static Maybe<string> TrackerOrigins(string folder) =>
        string.Equals(folder, TrackerClone, StringComparison.OrdinalIgnoreCase) ? "EuroCredit/BackendAPITasks"
        : string.Equals(folder, CrmCheckout, StringComparison.OrdinalIgnoreCase) ? "EuroCredit/EuroCredit.CRM2Alta.API"
        : OriginOf(folder);

    [Fact]
    public void A_repository_the_body_links_places_the_thread_when_its_own_has_no_workspace_or_session()
    {
        Worked(Services, CrmCheckout + @"\.claude\worktrees\fix");
        Worked(Deskbar, @"E:\repos\TaskSpaces");

        var place = InboxPlacement.Place(["eurocredit/backendapitasks", "eurocredit/eurocredit.crm2alta.api"],
            Homes(Maybe<string>.None), tasks.Board, TrackerOrigins, _ => true, _ => true);

        Assert.Equal(Services, place.Workspace);
        Assert.Equal(CrmCheckout, place.Folder);
        Assert.Null(place.NoClone);
    }

    [Fact]
    public void The_thread_s_own_repository_outranks_one_its_body_links()
    {
        Worked(Services, CrmCheckout);
        Worked(Gph, TrackerClone);

        var place = InboxPlacement.Place(["eurocredit/backendapitasks", "eurocredit/eurocredit.crm2alta.api"],
            Homes(Maybe<string>.None), tasks.Board, TrackerOrigins, _ => true, _ => true);

        Assert.Equal(Gph, place.Workspace);
        Assert.Equal(TrackerClone, place.Folder);
    }

    [Fact]
    public void A_clone_no_session_ran_in_is_found_beside_the_checkouts_sessions_did_run_in()
    {
        Worked(Deskbar, @"E:\repos\TaskSpaces\.claude\worktrees\a");

        var place = InboxPlacement.Place(["eurocredit/backendapitasks"], Homes(Maybe<string>.None), tasks.Board, TrackerOrigins, _ => true, _ => true);

        Assert.False(place.Workspace.HasValue);
        // The folder is spelt from the lower-case repository name; Windows paths ignore case, so it is the same folder.
        Assert.Equal(TrackerClone, place.Folder.Value, ignoreCase: true);
        Assert.Null(place.NoClone);
    }

    [Fact]
    public void A_folder_beside_a_checkout_with_another_origin_is_not_taken_for_the_clone()
    {
        Worked(Deskbar, @"E:\repos\TaskSpaces");

        // E:\repos\BackendAPITasks exists but its origin is someone else's: the thread starts in E:\repos instead.
        var place = InboxPlacement.Place(["other/backendapitasks"], Homes(Maybe<string>.None), tasks.Board, TrackerOrigins, _ => true, _ => true);

        Assert.Equal(@"E:\repos", place.Folder);
        Assert.Equal("other/backendapitasks", place.NoClone);
    }

    [Fact]
    public void A_guessed_folder_Claude_Code_does_not_trust_is_passed_over_and_the_task_stays_the_person_s()
    {
        Worked(Deskbar, @"E:\repos\TaskSpaces");

        var place = InboxPlacement.Place(["eurocredit/backendapitasks"], Homes(Maybe<string>.None), tasks.Board, TrackerOrigins,
            _ => true, _ => false);

        Assert.False(place.Folder.HasValue);
    }

    [Fact]
    public void A_session_run_in_the_repos_folder_itself_does_not_move_the_next_thread_up_to_the_drive()
    {
        Worked(Deskbar, @"E:\repos\TaskSpaces");
        Worked(Maybe<Guid>.None, @"E:\repos");

        var place = InboxPlacement.Place(["someone/elsewhere"], Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true, _ => true);

        Assert.Equal(@"E:\repos", place.Folder);
    }

    [Fact]
    public void A_workspace_whose_folder_is_gone_keeps_the_workspace_and_takes_the_folder_from_a_session()
    {
        Worked(Gph, OldCoreApisCheckout);

        var place = InboxPlacement.Place(["gepha-geo/ecom-briefs"], Homes(EcomBriefsCheckout), tasks.Board, OriginOf,
            folder => !string.Equals(folder, EcomBriefsCheckout, StringComparison.OrdinalIgnoreCase), _ => true);

        Assert.Equal(EcomBriefs, place.Workspace);
        Assert.Equal(@"D:\old", place.Folder);
        Assert.Equal("gepha-geo/ecom-briefs", place.NoClone);
    }

    // Review of Task 4: a dead network drive must not stall the UI thread, so a UNC path and a drive that is not ready are
    // refused before any disk or git read.
    [Fact]
    public void A_UNC_path_or_a_drive_that_is_not_ready_is_not_reachable()
    {
        Assert.False(InboxPlacement.Reachable(@"\\server\share\clone", _ => true));
        Assert.False(InboxPlacement.Reachable(@"Z:\clone", _ => false));
        Assert.True(InboxPlacement.Reachable(@"E:\repos\clone", root => root == @"E:\"));
    }

    [Fact]
    public void Each_folder_s_origin_is_read_once_however_many_repositories_are_tried()
    {
        Worked(Deskbar, @"E:\repos\TaskSpaces");
        var reads = new List<string>();

        InboxPlacement.Place(["someone/elsewhere", "someone/other", "someone/third"], Homes(Maybe<string>.None), tasks.Board,
            folder => { reads.Add(folder); return OriginOf(folder); }, _ => true, _ => true);

        Assert.Equal(reads.Distinct(StringComparer.OrdinalIgnoreCase).Count(), reads.Count);
    }

    [Fact]
    public void Each_checkout_s_origin_is_read_once_however_many_sessions_ran_there()
    {
        Worked(Deskbar, @"E:\repos\TaskSpaces");
        Worked(Deskbar, @"E:\repos\TaskSpaces\.claude\worktrees\a");
        Worked(Deskbar, @"E:\repos\TaskSpaces\.claude\worktrees\b");
        var reads = new List<string>();

        InboxPlacement.Place(["someone/elsewhere"], Homes(Maybe<string>.None), tasks.Board,
            folder => { reads.Add(folder); return OriginOf(folder); }, _ => true, _ => true);

        Assert.Single(reads, @"E:\repos\TaskSpaces");
    }
}
