using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// InboxPlacement (part 2 of the PR comment watch, spec "The flow" steps 8 and 9; plan Task 4): the workspace and local
// clone a thread the Claude inbox takes goes to. A workspace whose own Folder is a clone of the repository comes first,
// then the newest session folder on the board that is one, then nothing (the task waits for its person).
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

    [Fact]
    public void A_workspace_whose_folder_is_the_repository_gives_the_workspace_and_its_folder()
    {
        Worked(Gph, CoreApisCheckout);

        var place = InboxPlacement.Place("gepha-geo/ecom-briefs", Homes(EcomBriefsCheckout), tasks.Board, OriginOf, _ => true);

        Assert.Equal(EcomBriefs, place.Workspace);
        Assert.Equal(EcomBriefsCheckout, place.Folder);
    }

    [Fact]
    public void A_workspace_folder_that_is_gone_still_gives_the_workspace_but_no_folder()
    {
        var place = InboxPlacement.Place("gepha-geo/ecom-briefs", Homes(EcomBriefsCheckout), tasks.Board, OriginOf, _ => false);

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

        var place = InboxPlacement.Place("gepha-geo/core-apis", Homes(Maybe<string>.None), tasks.Board, OriginOf, _ => true);

        Assert.Equal(Gph, place.Workspace);
        Assert.Equal(CoreApisCheckout, place.Folder);
    }

    [Fact]
    public void A_session_folder_that_is_gone_is_passed_over_for_an_older_one_that_is_there()
    {
        Worked(Deskbar, OldCoreApisCheckout);
        Worked(Gph, CoreApisCheckout);

        var place = InboxPlacement.Place("gepha-geo/core-apis", Homes(Maybe<string>.None), tasks.Board, OriginOf,
            folder => !string.Equals(folder, CoreApisCheckout, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(Deskbar, place.Workspace);
        Assert.Equal(OldCoreApisCheckout, place.Folder);
    }

    [Fact]
    public void A_repository_this_PC_has_no_clone_of_places_nowhere()
    {
        Worked(Deskbar, @"E:\repos\TaskSpaces");

        var place = InboxPlacement.Place("someone/elsewhere", Homes(EcomBriefsCheckout), tasks.Board, OriginOf, _ => true);

        Assert.False(place.Workspace.HasValue);
        Assert.False(place.Folder.HasValue);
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
    public void Each_checkout_s_origin_is_read_once_however_many_sessions_ran_there()
    {
        Worked(Deskbar, @"E:\repos\TaskSpaces");
        Worked(Deskbar, @"E:\repos\TaskSpaces\.claude\worktrees\a");
        Worked(Deskbar, @"E:\repos\TaskSpaces\.claude\worktrees\b");
        var reads = new List<string>();

        InboxPlacement.Place("someone/elsewhere", Homes(Maybe<string>.None), tasks.Board,
            folder => { reads.Add(folder); return OriginOf(folder); }, _ => true);

        Assert.Equal([@"E:\repos\TaskSpaces"], reads);
    }
}
