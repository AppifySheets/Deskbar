using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// A BREAK-OUT'S WORKSPACE IS A THROWAWAY UNTIL IT IS RENAMED (Deskbar task 8299224a, WorkspaceManager.BreakOut.cs,
// RemoveEmptiedBreakOuts). Petre: "when i close the last window in the broken-out workspace, it should remove the
// workspace with it; unless i've renamed the workspace and made it a proper thing, not a throwaway".
//
// The same two-workspace machine BreakOutTests starts, Work in front and Other after it, with an activator (so an app
// restart can be asked for) and a clock a test can move.
public class BreakOutThrowawayTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeStore store = new();
    readonly FakeScreenLayout screen = new();
    readonly FakeActivator activator = new();
    DateTimeOffset time = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    // Deskbar's own pid as the manager sees it, for the test that breaks out one of its windows.
    const int OwnPid = 4242;

    static readonly WindowRect OnLeft = new(100, 100, 900, 700);

    static WindowInfo Window(nint handle, string process, string title) =>
        new(new WindowHandle(handle), (int)handle, process, $@"C:\{process}.exe", title, $@"""C:\{process}.exe""");

    readonly WindowInfo code = Window(0x1, "Code", "TaskSpaces");
    readonly WindowInfo edge = Window(0x2, "msedge", "Pull request 1011 - Microsoft Edge");
    readonly WindowInfo mail = Window(0x3, "olk", "Inbox");

    readonly Workspace work = new(Guid.NewGuid(), "Work", Guid.NewGuid());
    readonly Workspace other = new(Guid.NewGuid(), "Other", Guid.NewGuid());

    Guid Here => work.DesktopId!.Value;

    WorkspaceManager Started(params (WindowInfo Window, Guid Desktop)[] placed)
    {
        desktops.Desktops.Add(new DesktopInfo(work.DesktopId!.Value, work.Name));
        desktops.Desktops.Add(new DesktopInfo(other.DesktopId!.Value, other.Name));
        store.Stored = AppState.Empty with { Workspaces = [work, other] };
        desktops.CurrentDesktopId = Here;

        placed.ToList().ForEach(p =>
        {
            monitor.InitialWindows.Add(p.Window);
            desktops.WindowPlacements[p.Window.Handle] = p.Desktop;
            screen.Rects[p.Window.Handle] = OnLeft;
        });
        screen.Facts = ScreenFacts.Empty with
        {
            PrimaryMonitor = 1,
            MonitorPlacement = new Dictionary<int, MonitorBounds> { [1] = new(0, 0, 1920, 1080) },
        };

        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store,
            clock: () => time, ownProcessId: OwnPid, activator: activator, screenLayout: screen);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    // The window is gone for real: the OS says so, and the monitor reports it.
    void Closes(WindowInfo window)
    {
        monitor.Dead.Add(window.Handle);
        monitor.InitialWindows.RemoveAll(w => w.Handle == window.Handle);
        desktops.WindowPlacements.Remove(window.Handle);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Disappeared, window));
    }

    Workspace BrokenOut(WorkspaceManager manager, WindowInfo window)
    {
        var made = manager.BreakOutWindow(window.Handle);
        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        return made.Value;
    }

    [Fact]
    public void A_break_out_is_marked_as_a_throwaway()
    {
        var manager = Started((code, Here), (edge, Here));

        var made = BrokenOut(manager, code);

        Assert.True(made.BrokenOut);
        Assert.True(manager.State.Workspaces.Single(w => w.Id == made.Id).BrokenOut);
        Assert.True(store.Stored.Workspaces.Single(w => w.Id == made.Id).BrokenOut);
    }

    [Fact]
    public void Closing_the_last_window_of_a_break_out_removes_its_workspace_and_takes_you_back()
    {
        var manager = Started((code, Here), (edge, Here));
        var made = BrokenOut(manager, code);

        Closes(code);

        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.DoesNotContain(desktops.Desktops, d => d.Id == made.DesktopId);
        // Standing on it, you land where you were before the break-out.
        Assert.Equal(Here, desktops.CurrentDesktopId);
    }

    [Fact]
    public void A_break_out_with_a_window_left_in_it_stays()
    {
        var manager = Started((code, Here), (mail, Here), (edge, other.DesktopId!.Value));
        Assert.True(manager.BreakOutScreen(1, code.Handle).IsSuccess);
        var made = manager.State.Workspaces.Single(w => w.BrokenOut);

        Closes(code);

        Assert.Contains(manager.State.Workspaces, w => w.Id == made.Id);

        Closes(mail);

        Assert.DoesNotContain(manager.State.Workspaces, w => w.Id == made.Id);
    }

    [Fact]
    public void A_renamed_break_out_is_kept_when_its_last_window_closes()
    {
        var manager = Started((code, Here), (edge, Here));
        var made = BrokenOut(manager, code);

        Assert.True(manager.RenameWorkspace(made.Id, "Review").IsSuccess);
        Closes(code);

        var kept = manager.State.Workspaces.Single(w => w.Id == made.Id);
        Assert.Equal("Review", kept.Name);
        Assert.False(kept.BrokenOut);
        Assert.Contains(desktops.Desktops, d => d.Id == made.DesktopId);
    }

    [Fact]
    public void A_workspace_that_is_not_a_break_out_is_kept_when_its_last_window_closes()
    {
        var manager = Started((code, Here), (mail, other.DesktopId!.Value));

        Closes(mail);

        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Empty(desktops.Removed);
    }

    [Fact]
    public void Moving_the_last_window_out_of_a_break_out_removes_it()
    {
        var manager = Started((code, Here), (edge, Here));
        var made = BrokenOut(manager, code);

        Assert.True(manager.AssignWindow(code.Handle, work.Id).IsSuccess);

        Assert.DoesNotContain(manager.State.Workspaces, w => w.Id == made.Id);
        Assert.Equal(Here, desktops.WindowPlacements[code.Handle]);
    }

    [Fact]
    public void Breaking_out_the_last_window_of_a_break_out_removes_the_one_it_left()
    {
        var manager = Started((code, Here), (edge, Here));
        var first = BrokenOut(manager, code);

        var second = BrokenOut(manager, code);

        Assert.DoesNotContain(manager.State.Workspaces, w => w.Id == first.Id);
        Assert.Contains(manager.State.Workspaces, w => w.Id == second.Id);
    }

    // An app restart closes every window of the app and starts it again; the windows come back as new ones that the
    // folder tier puts back into their workspace, which has to still be there.
    [Fact]
    public void An_app_restart_does_not_remove_the_break_out_its_windows_come_back_to()
    {
        var manager = Started((code, Here), (edge, Here));
        var made = BrokenOut(manager, code);
        activator.WhenEnded = () => Closes(code);

        Assert.True(manager.RestartApp(code.Handle, _ => Result.Success<int?>(1)).IsSuccess);

        Assert.Contains(manager.State.Workspaces, w => w.Id == made.Id);

        // Long after, the restarted app never came back here: the next close anywhere takes the empty one away.
        time += TimeSpan.FromMinutes(2);
        Closes(edge);

        Assert.DoesNotContain(manager.State.Workspaces, w => w.Id == made.Id);
    }

    // Breaking out one of Deskbar's own windows (a task window) must not undo itself: its window counts here, although
    // a by-hand Delete leaves Deskbar's windows out.
    [Fact]
    public void A_break_out_of_a_deskbar_window_keeps_its_workspace()
    {
        var own = Window(0x7, "Deskbar", "Task") with { ProcessId = OwnPid };
        var manager = Started((code, Here), (edge, Here), (own, Here));

        var made = manager.BreakOutWindow(own.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Closes(edge);
        Assert.Contains(manager.State.Workspaces, w => w.Id == made.Value.Id);
    }

    // A window Windows lists but the list has not taken in yet (its show event dropped) may be in the break-out: the
    // close does not decide, and the sweep that adopts the window does.
    [Fact]
    public void A_window_not_in_the_list_yet_holds_the_decision_for_the_sweep()
    {
        var manager = Started((code, Here), (edge, Here));
        var made = BrokenOut(manager, code);
        var late = Window(0x9, "Code", "Welcome");
        monitor.InitialWindows.Add(late);
        desktops.WindowPlacements[late.Handle] = made.DesktopId!.Value;

        Closes(code);

        Assert.Contains(manager.State.Workspaces, w => w.Id == made.Id);

        manager.RepairWindowList();

        Assert.Contains(manager.State.Workspaces, w => w.Id == made.Id);
    }

    // After a reboot the break-out's desktop is made again, empty, and it waits for its windows instead of going at
    // the first close anywhere.
    [Fact]
    public void A_break_out_that_has_not_held_a_window_in_this_run_is_kept()
    {
        var restored = new Workspace(Guid.NewGuid(), "TaskSpaces", Guid.NewGuid()) { BrokenOut = true };
        desktops.Desktops.Add(new DesktopInfo(restored.DesktopId!.Value, restored.Name));
        var manager = Started((code, Here), (edge, Here));
        Assert.True(manager.State.Workspaces.Count == 2);
        // Started wrote its own state; add the restored break-out the way a load would have.
        store.Stored = store.Stored with { Workspaces = [.. store.Stored.Workspaces, restored] };
        manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store,
            clock: () => time, ownProcessId: OwnPid, activator: activator, screenLayout: screen);
        Assert.True(manager.Start().IsSuccess);

        Closes(edge);

        Assert.Contains(manager.State.Workspaces, w => w.Id == restored.Id);
    }

    // Task e8344117, Petre: "throwaway workspaces that are still there after deskbar restart may not be deleted". A
    // restored throwaway whose windows never came back goes once the run is a few minutes old, at the next sweep.
    [Fact]
    public void A_restored_throwaway_that_stays_empty_goes_a_few_minutes_after_the_start()
    {
        var restored = new Workspace(Guid.NewGuid(), "Claude-to-Claude questions", Guid.NewGuid()) { BrokenOut = true };
        desktops.Desktops.Add(new DesktopInfo(restored.DesktopId!.Value, restored.Name));
        Started((code, Here), (edge, Here));
        store.Stored = store.Stored with { Workspaces = [.. store.Stored.Workspaces, restored] };
        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store,
            clock: () => time, ownProcessId: OwnPid, activator: activator, screenLayout: screen);
        Assert.True(manager.Start().IsSuccess);

        // Still inside the grace: its windows may yet come back.
        time += TimeSpan.FromMinutes(1);
        manager.RepairWindowList();
        Assert.Contains(manager.State.Workspaces, w => w.Id == restored.Id);

        time += TimeSpan.FromMinutes(3);
        manager.RepairWindowList();
        Assert.DoesNotContain(manager.State.Workspaces, w => w.Id == restored.Id);
    }

    // The grace is only a wait: a restored throwaway whose window did come back stays while it has it.
    [Fact]
    public void A_restored_throwaway_with_its_window_back_stays_past_the_grace()
    {
        var restored = new Workspace(Guid.NewGuid(), "TaskSpaces", Guid.NewGuid()) { BrokenOut = true };
        desktops.Desktops.Add(new DesktopInfo(restored.DesktopId!.Value, restored.Name));
        Started((code, Here), (edge, Here));
        store.Stored = store.Stored with { Workspaces = [.. store.Stored.Workspaces, restored] };
        desktops.WindowPlacements[code.Handle] = restored.DesktopId!.Value;
        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store,
            clock: () => time, ownProcessId: OwnPid, activator: activator, screenLayout: screen);
        Assert.True(manager.Start().IsSuccess);

        time += TimeSpan.FromMinutes(10);
        manager.RepairWindowList();

        Assert.Contains(manager.State.Workspaces, w => w.Id == restored.Id);
    }

    // A renamed one is not a throwaway any more, restored or not.
    [Fact]
    public void A_restored_workspace_without_the_mark_stays_empty_past_the_grace()
    {
        var kept = new Workspace(Guid.NewGuid(), "Named by hand", Guid.NewGuid());
        desktops.Desktops.Add(new DesktopInfo(kept.DesktopId!.Value, kept.Name));
        Started((code, Here), (edge, Here));
        store.Stored = store.Stored with { Workspaces = [.. store.Stored.Workspaces, kept] };
        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store,
            clock: () => time, ownProcessId: OwnPid, activator: activator, screenLayout: screen);
        Assert.True(manager.Start().IsSuccess);

        time += TimeSpan.FromMinutes(10);
        manager.RepairWindowList();

        Assert.Contains(manager.State.Workspaces, w => w.Id == kept.Id);
    }

    [Fact]
    public void A_state_without_the_mark_loads_with_every_workspace_kept() =>
        Assert.False(new Workspace(Guid.NewGuid(), "Old break-out", Guid.NewGuid()).BrokenOut);
}
