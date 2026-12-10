using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// OPEN A TASK IN A THROWAWAY WORKSPACE (Deskbar task fdbc8832, WorkspaceManager.TaskWorkspace.cs). Petre: "add a button
// that will open that task in a new, throwaway workspace that doesn't disrupt my current workspace; as a sibling
// workspace, in the group with the current. if curren't isn't grouped, group it".
//
// The machine BreakOutThrowawayTests starts: Work in front, Other after it, and a clock a test can move. The task's page
// is played by an ordinary window moved in the way the App moves a task window (MoveWithoutMemory).
public class TaskWorkspaceTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeStore store = new();
    DateTimeOffset time = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    static WindowInfo Window(nint handle, string process, string title) =>
        new(new WindowHandle(handle), (int)handle, process, $@"C:\{process}.exe", title, $@"""C:\{process}.exe""");

    readonly WindowInfo code = Window(0x1, "Code", "TaskSpaces");
    readonly WindowInfo page = Window(0x2, "Deskbar", "Open task in a throwaway sibling workspace");

    // Tiled with a folder, so the copy of its settings shows.
    readonly Workspace work = new(Guid.NewGuid(), "Work", Guid.NewGuid()) { Tiled = true, Folder = @"E:\repos\TaskSpaces" };
    readonly Workspace other = new(Guid.NewGuid(), "Other", Guid.NewGuid());

    Guid Here => work.DesktopId!.Value;

    WorkspaceManager Started(AppState? state = null)
    {
        desktops.Desktops.Add(new DesktopInfo(work.DesktopId!.Value, work.Name));
        desktops.Desktops.Add(new DesktopInfo(other.DesktopId!.Value, other.Name));
        store.Stored = state ?? AppState.Empty with { Workspaces = [work, other] };
        desktops.CurrentDesktopId = Here;
        new[] { code, page }.ToList().ForEach(w =>
        {
            monitor.InitialWindows.Add(w);
            desktops.WindowPlacements[w.Handle] = Here;
        });
        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store, clock: () => time);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    Workspace Made(WorkspaceManager manager)
    {
        var made = manager.NewThrowawayBesideCurrent("Open task in a throwaway sibling workspace");
        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        return made.Value;
    }

    void Closes(WindowInfo window)
    {
        monitor.Dead.Add(window.Handle);
        monitor.InitialWindows.RemoveAll(w => w.Handle == window.Handle);
        desktops.WindowPlacements.Remove(window.Handle);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Disappeared, window));
    }

    [Fact]
    public void An_ungrouped_workspace_in_front_is_grouped_with_the_new_one_right_below_it()
    {
        var manager = Started();

        var made = Made(manager);

        Assert.Equal(["Work", "Open task in a throwaway siblin…", "Other"], manager.State.Workspaces.Select(w => w.Name));
        var group = Assert.Single(manager.State.Groups);
        Assert.Equal("Work", group.Name);
        Assert.Equal([group.Id, group.Id, null], manager.State.Workspaces.Select(w => w.GroupId));
        Assert.True(manager.State.Workspaces.Single(w => w.Id == made.Id).BrokenOut);
        // The settings of the one in front, and nobody switched: the App brings the page in and goes with it.
        Assert.True(made.Tiled);
        Assert.Equal(work.Folder, made.Folder);
        Assert.Equal(Here, desktops.CurrentDesktopId);
        Assert.Equal(Here, desktops.WindowPlacements[code.Handle]);
    }

    [Fact]
    public void A_grouped_workspace_in_front_takes_the_new_one_into_its_group()
    {
        var team = new Group(Guid.NewGuid(), "Team");
        var manager = Started(AppState.Empty with
        {
            Groups = [team],
            Workspaces = [work with { GroupId = team.Id }, other with { GroupId = team.Id }],
        });

        var made = Made(manager);

        Assert.Equal([team.Id], manager.State.Groups.Select(g => g.Id));
        Assert.Equal(["Work", made.Name, "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Equal(team.Id, made.GroupId);
    }

    [Fact]
    public void Closing_the_page_removes_the_workspace_and_the_group_made_for_it()
    {
        var manager = Started();
        var made = Made(manager);
        Assert.True(manager.MoveWithoutMemory(page.Handle, made.DesktopId!.Value).IsSuccess);
        manager.RepairWindowList();
        Assert.Contains(manager.State.Workspaces, w => w.Id == made.Id);

        Closes(page);

        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Empty(manager.State.Groups);
        Assert.All(manager.State.Workspaces, w => Assert.Null(w.GroupId));
        Assert.DoesNotContain(desktops.Desktops, d => d.Id == made.DesktopId);
    }

    // Review of this change: a group of one Petre made for the workspace in front is his, and outlives the throwaway that
    // joined it.
    [Fact]
    public void A_group_of_one_that_was_there_stays_when_the_workspace_goes()
    {
        var mine = new Group(Guid.NewGuid(), "Mine");
        var manager = Started(AppState.Empty with
        {
            Groups = [mine],
            Workspaces = [work with { GroupId = mine.Id }, other],
        });
        var made = Made(manager);
        Assert.Equal(mine.Id, made.GroupId);
        Assert.True(manager.MoveWithoutMemory(page.Handle, made.DesktopId!.Value).IsSuccess);
        manager.RepairWindowList();

        Closes(page);

        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Equal([mine.Id], manager.State.Groups.Select(g => g.Id));
        Assert.Equal(mine.Id, manager.State.Workspaces.Single(w => w.Id == work.Id).GroupId);
    }

    [Fact]
    public void A_page_that_never_arrives_leaves_the_workspace_only_for_the_grace_period()
    {
        var manager = Started();
        var made = Made(manager);

        // The page is still on its way: the sweep leaves the empty workspace alone.
        time += TimeSpan.FromSeconds(5);
        manager.RepairWindowList();
        Assert.Contains(manager.State.Workspaces, w => w.Id == made.Id);

        // It never came: past the grace period the next sweep takes the workspace, and the group made for it.
        time += TimeSpan.FromSeconds(30);
        manager.RepairWindowList();
        Assert.DoesNotContain(manager.State.Workspaces, w => w.Id == made.Id);
        Assert.Empty(manager.State.Groups);
    }

    [Fact]
    public void A_renamed_one_is_kept_when_the_page_closes()
    {
        var manager = Started();
        var made = Made(manager);
        Assert.True(manager.MoveWithoutMemory(page.Handle, made.DesktopId!.Value).IsSuccess);
        manager.RepairWindowList();
        Assert.True(manager.RenameWorkspace(made.Id, "Review").IsSuccess);

        Closes(page);

        Assert.Equal(["Work", "Review", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Single(manager.State.Groups);
    }

    [Fact]
    public void On_an_unnamed_desktop_the_new_one_goes_at_the_end_ungrouped()
    {
        var manager = Started();
        var unnamed = Guid.NewGuid();
        desktops.Desktops.Add(new DesktopInfo(unnamed, "Desktop 3"));
        desktops.CurrentDesktopId = unnamed;

        var made = Made(manager);

        Assert.Equal(["Work", "Other", made.Name], manager.State.Workspaces.Select(w => w.Name));
        Assert.Null(made.GroupId);
        Assert.Empty(manager.State.Groups);
        Assert.False(made.Tiled);
    }
}
