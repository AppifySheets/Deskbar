using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// SPILL-OVER PAST A LIMIT (Deskbar task ee23c798, WorkspaceManager.SpillOver.cs). Petre picked "A: new window goes to
// iam.ge 2": a new window that lands in a workspace already holding the limit's number of windows goes to "<name> 2",
// made beside it in its group and removed once empty, and you go with it when you were standing there.
//
// The machine: Work (two Code windows, so full at a limit of 2) and Other, with Work in front unless a test says not.
public class SpillOverTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeStore store = new();

    static WindowInfo Window(nint handle, string process, string title) =>
        new(new WindowHandle(handle), (int)handle, process, $@"C:\{process}.exe", title, $@"""C:\{process}.exe""");

    readonly WindowInfo one = Window(0x1, "Code", "one");
    readonly WindowInfo two = Window(0x2, "Code", "two");

    readonly Workspace work = new(Guid.NewGuid(), "Work", Guid.NewGuid()) { Folder = @"E:\repos\Work" };
    readonly Workspace other = new(Guid.NewGuid(), "Other", Guid.NewGuid());

    Guid WorkDesk => work.DesktopId!.Value;

    // The pid the manager takes as Deskbar's own, so a window of it is one of Deskbar's.
    const int Own = 4242;

    WorkspaceManager Started(int? limit = 2, AppState? state = null)
    {
        desktops.Desktops.Add(new DesktopInfo(work.DesktopId!.Value, work.Name));
        desktops.Desktops.Add(new DesktopInfo(other.DesktopId!.Value, other.Name));
        store.Stored = (state ?? AppState.Empty with { Workspaces = [work, other] }) with { SpillLimit = limit };
        desktops.CurrentDesktopId = WorkDesk;
        new[] { one, two }.ToList().ForEach(w =>
        {
            monitor.InitialWindows.Add(w);
            desktops.WindowPlacements[w.Handle] = WorkDesk;
        });
        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store, ownProcessId: Own);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    // A new window opening on `desk`, as Windows puts it on the desktop in front.
    void Opens(WindowInfo window, Guid desk)
    {
        monitor.InitialWindows.Add(window);
        desktops.WindowPlacements[window.Handle] = desk;
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
    }

    void Closes(WindowInfo window)
    {
        monitor.Dead.Add(window.Handle);
        monitor.InitialWindows.RemoveAll(w => w.Handle == window.Handle);
        desktops.WindowPlacements.Remove(window.Handle);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Disappeared, window));
    }

    Workspace Named(WorkspaceManager manager, string name) => manager.State.Workspaces.Single(w => w.Name == name);

    [Fact]
    public void A_window_under_the_limit_stays_where_it_opened()
    {
        var manager = Started(limit: 3);

        Opens(Window(0x3, "Edge", "three"), WorkDesk);

        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Equal(WorkDesk, desktops.WindowPlacements[new WindowHandle(0x3)]);
    }

    [Fact]
    public void A_window_past_the_limit_opens_in_name_2_grouped_below_and_you_go_with_it()
    {
        var manager = Started();
        var three = Window(0x3, "Edge", "three");

        Opens(three, WorkDesk);

        Assert.Equal(["Work", "Work 2", "Other"], manager.State.Workspaces.Select(w => w.Name));
        var spill = Named(manager, "Work 2");
        Assert.True(spill.Spill);
        Assert.True(spill.BrokenOut);
        Assert.Equal(work.Id, spill.BrokenOutFrom);
        // The group made for the pair, named after the full workspace, and the settings copied.
        var group = Assert.Single(manager.State.Groups);
        Assert.Equal("Work", group.Name);
        Assert.Equal([group.Id, group.Id, null], manager.State.Workspaces.Select(w => w.GroupId));
        Assert.Equal(work.Folder, spill.Folder);
        // The window is there, and so are you.
        Assert.Equal(spill.DesktopId, desktops.WindowPlacements[three.Handle]);
        Assert.Equal([spill.DesktopId!.Value], desktops.Switches);
    }

    [Fact]
    public void A_full_workspace_you_are_not_on_spills_without_moving_you()
    {
        var manager = Started();
        desktops.CurrentDesktopId = other.DesktopId!.Value;

        Opens(Window(0x3, "Edge", "three"), WorkDesk);

        var spill = Named(manager, "Work 2");
        Assert.Equal(spill.DesktopId, desktops.WindowPlacements[new WindowHandle(0x3)]);
        Assert.Empty(desktops.Switches);
    }

    [Fact]
    public void The_next_window_fills_the_spill_before_a_third_is_made()
    {
        var manager = Started();
        Opens(Window(0x3, "Edge", "three"), WorkDesk);
        desktops.CurrentDesktopId = WorkDesk;

        Opens(Window(0x4, "Edge", "four"), WorkDesk);

        Assert.Equal(["Work", "Work 2", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Equal(Named(manager, "Work 2").DesktopId, desktops.WindowPlacements[new WindowHandle(0x4)]);

        // Work 2 now holds two as well: the next one makes Work 3, right below Work 2, in the same group.
        desktops.CurrentDesktopId = WorkDesk;
        Opens(Window(0x5, "Edge", "five"), WorkDesk);

        Assert.Equal(["Work", "Work 2", "Work 3", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Equal(work.Id, Named(manager, "Work 3").BrokenOutFrom);
        Assert.Equal(Named(manager, "Work 2").GroupId, Named(manager, "Work 3").GroupId);
    }

    [Fact]
    public void Off_at_zero()
    {
        var manager = Started(limit: 0);

        Opens(Window(0x3, "Edge", "three"), WorkDesk);

        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
    }

    [Fact]
    public void Unset_means_ten()
    {
        Assert.Equal(10, AppState.Empty.SpillLimitInEffect);
        Assert.Equal(0, (AppState.Empty with { SpillLimit = 0 }).SpillLimitInEffect);
    }

    [Fact]
    public void Deskbars_own_windows_do_not_count()
    {
        var manager = Started(limit: 3);

        // Deskbar's own process: one more window in Work, and still under the limit of 3 once it is left out.
        Opens(new WindowInfo(new WindowHandle(0x3), Own, "Deskbar", @"C:\Deskbar.exe", "task", "Deskbar.exe"), WorkDesk);
        Opens(Window(0x4, "Edge", "four"), WorkDesk);

        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
    }

    [Fact]
    public void The_spill_goes_with_its_last_window_and_its_group_with_it()
    {
        var manager = Started();
        var three = Window(0x3, "Edge", "three");
        Opens(three, WorkDesk);
        var spill = Named(manager, "Work 2");

        Closes(three);

        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Empty(manager.State.Groups);
        Assert.DoesNotContain(desktops.Desktops, d => d.Id == spill.DesktopId);
    }

    [Fact]
    public void A_window_moved_into_the_spill_by_hand_is_remembered_for_the_full_workspace()
    {
        var manager = Started();
        Opens(Window(0x3, "Edge", "three"), WorkDesk);
        var spill = Named(manager, "Work 2");
        var notes = Window(0x6, "Notes", "notes");
        Opens(notes, other.DesktopId!.Value);

        Assert.True(manager.AssignWindow(notes.Handle, spill.Id, allowFollow: false).IsSuccess);

        Assert.Equal(spill.DesktopId, desktops.WindowPlacements[notes.Handle]);
        Assert.Contains(manager.State.Inventory[work.Id], e => e.ProcessPath == notes.ProcessPath);
        Assert.False(manager.State.Inventory.TryGetValue(spill.Id, out var there) && there.Count > 0);
    }

    [Fact]
    public void A_rename_makes_the_spill_a_workspace_of_its_own()
    {
        var manager = Started();
        Opens(Window(0x3, "Edge", "three"), WorkDesk);
        var spill = Named(manager, "Work 2");

        Assert.True(manager.RenameWorkspace(spill.Id, "Reading").IsSuccess);

        var renamed = Named(manager, "Reading");
        Assert.False(renamed.Spill);
        Assert.False(renamed.BrokenOut);
        Assert.Equal(renamed.Id, manager.SpillHome(renamed.Id));
    }

    [Theory]
    [InlineData(new[] { "Work" }, "Work 2")]
    [InlineData(new[] { "Work", "Work 2" }, "Work 3")]
    [InlineData(new[] { "Work", "work 2", "Work 3" }, "Work 4")]
    public void Spill_names_take_the_first_free_number(string[] taken, string expected) =>
        Assert.Equal(expected, WorkspaceManager.SpillName("Work", taken));

    [Fact]
    public void The_setting_refuses_out_of_range_and_accepts_off()
    {
        var manager = Started();

        Assert.True(manager.SetSpillLimit(-1).IsFailure);
        Assert.True(manager.SetSpillLimit(101).IsFailure);
        Assert.True(manager.SetSpillLimit(0).IsSuccess);
        Assert.Equal(0, manager.State.SpillLimitInEffect);
    }
}
