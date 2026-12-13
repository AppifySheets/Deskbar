using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// A THROWAWAY IS NOT A HOME FOR TASKS (Deskbar task 81f2c1ae, WorkspaceManager.TaskHome.cs). Petre: "don't add a
// breakout workspace as a workspace selectable for the task; use the same workspace as the one that we broke out from".
//
// The machine TaskWorkspaceTests starts: Work in front holding two windows, Other after it.
public class TaskHomeTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeStore store = new();

    static WindowInfo Window(nint handle, string process, string title) =>
        new(new WindowHandle(handle), (int)handle, process, $@"C:\{process}.exe", title, $@"""C:\{process}.exe""");

    readonly WindowInfo code = Window(0x1, "Code", "TaskSpaces");
    readonly WindowInfo page = Window(0x2, "Deskbar", "A task");

    readonly Workspace work = new(Guid.NewGuid(), "Work", Guid.NewGuid());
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
        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    [Fact]
    public void A_task_workspace_records_the_one_in_front_and_tasks_go_there()
    {
        var manager = Started();

        var made = manager.NewThrowawayBesideCurrent("A task");

        Assert.True(made.IsSuccess);
        Assert.Equal(work.Id, made.Value.BrokenOutFrom);
        Assert.Equal(work.Id, manager.TaskHomeOf(made.Value.Id));
    }

    [Fact]
    public void A_break_out_records_the_workspace_its_window_came_from()
    {
        var manager = Started();

        var made = manager.BreakOutWindow(code.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.Equal(work.Id, made.Value.BrokenOutFrom);
        Assert.Equal(work.Id, manager.TaskHomeOf(made.Value.Id));
    }

    // Breaking out the only window of a break-out removes that one at once, so the new one must not name it.
    [Fact]
    public void A_break_out_of_a_break_out_records_the_first_proper_workspace()
    {
        var manager = Started();
        var first = manager.BreakOutWindow(code.Handle).Value;

        var second = manager.BreakOutWindow(code.Handle);

        Assert.True(second.IsSuccess, second.IsFailure ? second.Error : "");
        Assert.DoesNotContain(manager.State.Workspaces, w => w.Id == first.Id);
        Assert.Equal(work.Id, second.Value.BrokenOutFrom);
        Assert.Equal(work.Id, manager.TaskHomeOf(second.Value.Id));
    }

    [Fact]
    public void A_proper_workspace_is_its_own_home()
    {
        var manager = Started();

        Assert.Equal(work.Id, manager.TaskHomeOf(work.Id));
    }

    [Fact]
    public void A_renamed_throwaway_is_a_proper_workspace_and_its_own_home()
    {
        var manager = Started();
        var made = manager.NewThrowawayBesideCurrent("A task").Value;

        Assert.True(manager.RenameWorkspace(made.Id, "Kept").IsSuccess);

        var kept = manager.State.Workspaces.Single(w => w.Id == made.Id);
        Assert.False(kept.BrokenOut);
        Assert.Null(kept.BrokenOutFrom);
        Assert.Equal(made.Id, manager.TaskHomeOf(made.Id));
    }

    [Fact]
    public void A_throwaway_of_a_throwaway_goes_back_to_the_first_proper_one()
    {
        var first = new Workspace(Guid.NewGuid(), "First", Guid.NewGuid()) { BrokenOut = true, BrokenOutFrom = work.Id };
        var second = new Workspace(Guid.NewGuid(), "Second", Guid.NewGuid()) { BrokenOut = true, BrokenOutFrom = first.Id };
        var manager = Started(AppState.Empty with { Workspaces = [work, first, second, other] });

        Assert.Equal(work.Id, manager.TaskHomeOf(second.Id));
    }

    [Fact]
    public void A_throwaway_with_no_origin_on_record_falls_back_to_the_proper_one_above_it_in_its_group()
    {
        var team = new Group(Guid.NewGuid(), "Team");
        // Made by an older build: marked, no origin. Other sits above it in the stored order but in no group.
        var old = new Workspace(Guid.NewGuid(), "Old", Guid.NewGuid()) { BrokenOut = true, GroupId = team.Id };
        var manager = Started(AppState.Empty with
        {
            Groups = [team],
            Workspaces = [work with { GroupId = team.Id }, other, old],
        });

        Assert.Equal(work.Id, manager.TaskHomeOf(old.Id));
    }

    [Fact]
    public void An_ungrouped_throwaway_with_no_origin_has_no_home()
    {
        var old = new Workspace(Guid.NewGuid(), "Old", Guid.NewGuid()) { BrokenOut = true };
        var manager = Started(AppState.Empty with { Workspaces = [work, other, old] });

        Assert.True(manager.TaskHomeOf(old.Id).HasNoValue);
    }
}
