using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// A TASK'S OWN WORKSPACE (Deskbar task 683b662c, Tasks/OwnWorkspace.cs; Petre picked B from the mockup, "you ask, bar
// offers at 3"): the offer's rule, the move's redirect, the board's record and the file's `ownWorkspace`. The workspace's
// making is in TaskWorkspaceTests (NewThrowawayBelow); the pipe's in RemoteControlTaskTests.
public sealed class OwnWorkspaceTests : IDisposable
{
    DateTimeOffset clock = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    TaskBoard board = TaskBoard.Empty;
    readonly Guid project = Guid.NewGuid();
    readonly Guid own = Guid.NewGuid();
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-own-workspace-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    Guid Note(string title, Maybe<Guid> workspace)
    {
        var id = Guid.NewGuid();
        board = board.AddNote(title, workspace, clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    TaskItem Task(Guid id) => board.Tasks.Single(t => t.Id == id);

    bool Exists(Guid id) => id == project || id == own;

    // The mockup's 3: the page, the worktree's VS Code and the browser its session opened.
    [Fact]
    public void The_offer_shows_at_three_windows_and_not_below()
    {
        var task = Task(Note("Portal accounts last seen", project));

        Assert.False(OwnWorkspace.Offers(task, 2, Exists));
        Assert.True(OwnWorkspace.Offers(task, OwnWorkspace.OfferAt, Exists));
        Assert.True(OwnWorkspace.Offers(task, 5, Exists));
    }

    // Deskbar task 56053a5c: a window waiting on a Parked workspace crowds nothing, so it does not count. The mockup's
    // three (page, VS Code, browser) with the page parked are two, and the offer does not show.
    [Fact]
    public void A_parked_window_does_not_count_toward_the_offer()
    {
        var task = Task(Note("Portal accounts last seen", project));
        nint page = 0x101, editor = 0x202, browser = 0x303;
        var windows = new[] { page, editor, browser };

        var none = OwnWorkspace.Counted(windows, _ => false);
        var pageParked = OwnWorkspace.Counted(windows, w => w == page);

        Assert.Equal(3, none);
        Assert.True(OwnWorkspace.Offers(task, none, Exists));
        Assert.Equal(2, pageParked);
        Assert.False(OwnWorkspace.Offers(task, pageParked, Exists));
        // Any own window, not only the page: an editor Petre moved onto the Parked workspace is left out too.
        Assert.Equal(1, OwnWorkspace.Counted(windows, w => w != browser));
    }

    // A window listed twice (the page also noted as a window its session moved) is one window, parked or not.
    [Fact]
    public void A_window_counts_once()
    {
        nint page = 0x101, editor = 0x202;

        Assert.Equal(2, OwnWorkspace.Counted([page, editor, page], _ => false));
        Assert.Equal(1, OwnWorkspace.Counted([page, editor, page], w => w == page));
    }

    // Petre's x on the chip hides it for good, and a task that has one is not offered another.
    [Fact]
    public void The_offer_hides_once_dismissed_and_while_the_task_has_its_own()
    {
        var id = Note("Portal accounts last seen", project);

        board = board.HideOwnWorkspaceOffer(id).Value;
        Assert.False(OwnWorkspace.Offers(Task(id), 4, Exists));

        var other = Note("Stock bump", project);
        board = board.SetOwnWorkspace(other, own).Value;
        Assert.False(OwnWorkspace.Offers(Task(other), 4, Exists));
    }

    // A workspace gone by hand reads as none, so nothing is redirected there.
    [Fact]
    public void An_own_workspace_that_is_gone_reads_as_none()
    {
        var id = Note("Portal accounts last seen", project);
        board = board.SetOwnWorkspace(id, own).Value;

        Assert.Equal(own, OwnWorkspace.Live(Task(id), Exists).Value);
        Assert.True(OwnWorkspace.Live(Task(id), w => w == project).HasNoValue);
    }

    // A session's move aimed at the task's workspace lands in the task's own; any other move goes where it said.
    [Fact]
    public void Only_a_move_to_the_tasks_workspace_is_redirected()
    {
        var id = Note("Portal accounts last seen", project);
        Assert.True(OwnWorkspace.Redirect(Task(id), project, Exists).HasNoValue);

        board = board.SetOwnWorkspace(id, own).Value;

        Assert.Equal(own, OwnWorkspace.Redirect(Task(id), project, Exists).Value);
        Assert.True(OwnWorkspace.Redirect(Task(id), Guid.NewGuid(), Exists).HasNoValue);
        Assert.True(OwnWorkspace.Redirect(Task(id), project, w => w == project).HasNoValue);
    }

    // A closed task has nothing to gather; clearing is always allowed, for the close's clean-up.
    [Fact]
    public void A_closed_task_gets_no_own_workspace_but_can_lose_one()
    {
        var id = Note("Portal accounts last seen", project);
        board = board.SetOwnWorkspace(id, own).Value;
        board = board.Close(id, clock).Value;

        Assert.True(board.SetOwnWorkspace(id, Guid.NewGuid()).IsFailure);
        board = board.SetOwnWorkspace(id, Maybe<Guid>.None).Value;
        Assert.True(Task(id).OwnWorkspace.HasNoValue);
        Assert.False(OwnWorkspace.Offers(Task(id), 5, Exists));
    }

    // Setting what is set returns the same board, so nothing is saved.
    [Fact]
    public void Setting_what_is_set_returns_the_same_board()
    {
        var id = Note("Portal accounts last seen", project);
        board = board.SetOwnWorkspace(id, own).Value;

        Assert.Same(board, board.SetOwnWorkspace(id, own).Value);
        board = board.HideOwnWorkspaceOffer(id).Value;
        Assert.Same(board, board.HideOwnWorkspaceOffer(id).Value);
    }

    // Written only when set, and read back.
    [Fact]
    public void The_file_keeps_the_own_workspace_and_the_hidden_offer()
    {
        var store = new JsonTaskStore(dir);
        var service = new TaskService(store, () => clock);
        var id = service.AddNote("Portal accounts last seen", project).Value.Id;
        var path = Path.Combine(dir, "tasks.json");

        Assert.DoesNotContain("\"ownWorkspace\"", File.ReadAllText(path));
        Assert.DoesNotContain("\"ownWorkspaceOfferHidden\"", File.ReadAllText(path));

        Assert.True(service.SetOwnWorkspace(id, own).IsSuccess);
        Assert.True(service.HideOwnWorkspaceOffer(id).IsSuccess);

        var loaded = store.Load().Value.Tasks.Single(t => t.Id == id);
        Assert.Equal(own, loaded.OwnWorkspace.Value);
        Assert.True(loaded.OwnWorkspaceOfferHidden);
    }
}
