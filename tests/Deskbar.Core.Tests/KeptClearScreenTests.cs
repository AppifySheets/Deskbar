using Deskbar.Core.Abstractions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// THE KEPT-CLEAR SCREENS (task c32c28bc, WorkspaceManager.KeptClear.cs). Petre: "i don't want any windows opening on
// the spacedesk by default ... it's my teleprompter and should only hold what i want there", and of the two reaches
// he picked A: everywhere, with the apps he puts there allowed. Screen 1 is the main screen on the left, screen 2 the
// teleprompter on the right; the monitor ids are the shape EnumDisplayDevices reports (measured 2026-12-04).
public class KeptClearScreenTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly FakeScreenLayout screen = new();

    const string MainId = @"\\?\DISPLAY#DELD107#5&2b778957&0&UID4354#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    const string PrompterId = @"\\?\DISPLAY#SPD0001#7&1a2b3c4d&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";

    static readonly MonitorBounds Main = new(0, 0, 1920, 1080);
    static readonly MonitorBounds Prompter = new(1920, 0, 3200, 800);

    // Somewhere in the middle of each screen.
    static readonly WindowRect OnMain = new(200, 200, 1000, 800);
    static readonly WindowRect OnPrompter = new(2000, 100, 3000, 700);

    static WindowInfo Window(nint handle, string process) =>
        new(new WindowHandle(handle), (int)handle, process, $@"C:\{process}.exe", $"{process} window", $@"""C:\{process}.exe""");

    readonly WindowInfo code = Window(0x1, "Code");
    readonly WindowInfo prompter = Window(0x2, "Teleprompter");

    Guid work;

    WorkspaceManager Started(params WindowInfo[] open) => StartedWith(state => state, open);

    // `adjust` changes the saved state the manager starts from (a tiled workspace, entries already stored).
    WorkspaceManager StartedWith(Func<AppState, AppState> adjust, params WindowInfo[] open)
    {
        var here = new Workspace(Guid.NewGuid(), "Work", Guid.NewGuid());
        desktops.Desktops.Add(new DesktopInfo(here.DesktopId!.Value, here.Name));
        store.Stored = adjust(AppState.Empty with { Workspaces = [here] });
        work = here.DesktopId!.Value;
        desktops.CurrentDesktopId = work;

        open.ToList().ForEach(w =>
        {
            monitor.InitialWindows.Add(w);
            desktops.WindowPlacements[w.Handle] = work;
        });
        screen.Facts = ScreenFacts.Empty with
        {
            PrimaryMonitor = 1,
            MonitorPlacement = new Dictionary<int, MonitorBounds> { [1] = Main, [2] = Prompter },
        };
        screen.Ids[1] = MainId;
        screen.Ids[2] = PrompterId;

        var manager = new WorkspaceManager(desktops, monitor, titles, store, screenLayout: screen);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    // A window opens: it is known on the current desktop at `rect`, and the Appeared event goes out.
    void Opens(WindowInfo window, WindowRect rect)
    {
        desktops.WindowPlacements[window.Handle] = work;
        screen.Rects[window.Handle] = rect;
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
    }

    // Where a window is now, by screen.
    int ScreenOf(WindowInfo window) =>
        MonitorMove.MonitorOf(screen.Rects[window.Handle], screen.Facts.MonitorPlacement!)!.Value;

    [Fact]
    public void A_new_window_on_a_kept_clear_screen_moves_to_the_main_screen()
    {
        var manager = Started(code);
        screen.Rects[code.Handle] = OnMain;
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);

        var browser = Window(0x3, "msedge");
        Opens(browser, OnPrompter);

        Assert.Equal(1, ScreenOf(browser));
    }

    // It goes to the screen of the window used last, not simply the primary one.
    [Fact]
    public void A_new_window_goes_to_the_screen_of_the_window_used_last()
    {
        screen.Facts = ScreenFacts.Empty;
        var manager = Started(code);
        // A third screen to the left, where Code is and was used last; the primary is screen 1.
        var third = new MonitorBounds(-1920, 0, 0, 1080);
        screen.Facts = screen.Facts with
        {
            MonitorPlacement = new Dictionary<int, MonitorBounds> { [1] = Main, [2] = Prompter, [3] = third },
        };
        screen.Ids[3] = @"\\?\DISPLAY#DELD106#5&2b778957&0&UID4353#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
        screen.Rects[code.Handle] = new WindowRect(-1700, 200, -900, 800);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Activated, code));
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);

        var browser = Window(0x3, "msedge");
        Opens(browser, OnPrompter);

        Assert.Equal(3, ScreenOf(browser));
    }

    // Marking the screen allows what is already on it: the teleprompter that was there opens there again.
    [Fact]
    public void Marking_a_screen_allows_the_apps_already_on_it()
    {
        var manager = Started(prompter);
        screen.Rects[prompter.Handle] = OnPrompter;

        Assert.True(manager.SetKeptClear(2, true).IsSuccess);

        Assert.Equal(["Teleprompter"], manager.AllowedOnScreen(2));
        var second = Window(0x4, "Teleprompter");
        Opens(second, OnPrompter);
        Assert.Equal(2, ScreenOf(second));
        Assert.DoesNotContain(screen.Moved, m => m.Window == second.Handle);
    }

    [Fact]
    public void A_window_dragged_there_by_hand_allows_its_app()
    {
        var manager = Started(code);
        screen.Rects[code.Handle] = OnMain;
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);

        screen.Rects[code.Handle] = OnPrompter;
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Moved, code));

        Assert.Equal(["Code"], manager.AllowedOnScreen(2));
    }

    [Fact]
    public void A_window_dropped_on_that_screen_from_the_bar_allows_its_app()
    {
        var manager = Started(code);
        screen.Rects[code.Handle] = OnMain;
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);
        var home = manager.State.Workspaces[0].Id;

        Assert.True(manager.AssignWindow(code.Handle, home, monitor: 2).IsSuccess);

        Assert.Equal(["Code"], manager.AllowedOnScreen(2));
        Assert.Equal(2, ScreenOf(code));
    }

    // With nothing marked, a window opening on screen 2 stays there: no screen is kept clear until one is marked.
    [Fact]
    public void Nothing_moves_while_no_screen_is_kept_clear()
    {
        Started(code);
        screen.Rects[code.Handle] = OnMain;

        var browser = Window(0x3, "msedge");
        Opens(browser, OnPrompter);

        Assert.Equal(2, ScreenOf(browser));
        Assert.Empty(screen.Moved);
    }

    [Fact]
    public void Unmarking_a_screen_forgets_it()
    {
        var manager = Started(code);
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);

        Assert.True(manager.SetKeptClear(2, false).IsSuccess);

        Assert.Empty(store.Stored.KeptClearScreens);
        Assert.Empty(manager.KeptClearScreenNumbers());
    }

    // The screen is remembered by its monitor: plugged back in under another display number, it is still kept clear.
    [Fact]
    public void A_kept_clear_monitor_is_found_under_another_number()
    {
        var manager = Started(code);
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);

        screen.Ids.Remove(2);
        screen.Ids[4] = PrompterId;

        Assert.Equal([4], manager.KeptClearScreenNumbers());
    }

    [Fact]
    public void A_screen_with_no_monitor_identity_is_refused()
    {
        var manager = Started(code);

        Assert.True(manager.SetKeptClear(5, true).IsFailure);
    }

    // The pipe twin: on, allow, list and off.
    [Fact]
    public void The_pipe_marks_a_screen_and_edits_its_allowed_apps()
    {
        var manager = Started(code);
        var control = new RemoteControl(manager);

        Assert.Equal(ControlReply.Ok, control.Execute(["keep-clear", "2", "on"]).ExitCode);
        Assert.Equal(ControlReply.Ok, control.Execute(["keep-clear", "2", "allow", "OBS"]).ExitCode);
        Assert.Equal(["OBS"], manager.AllowedOnScreen(2));
        Assert.Contains("\"keptClear\":true", control.Execute(["keep-clear"]).Output.Replace(" ", ""));
        Assert.Equal(ControlReply.Ok, control.Execute(["keep-clear", "2", "disallow", "obs"]).ExitCode);
        Assert.Empty(manager.AllowedOnScreen(2));
        Assert.Equal(ControlReply.Ok, control.Execute(["keep-clear", "2", "off"]).ExitCode);
        Assert.Empty(manager.KeptClearScreenNumbers());
        Assert.NotEqual(ControlReply.Ok, control.Execute(["keep-clear", "two", "on"]).ExitCode);
    }

    // A window back from the tray raises Appeared again; it is not new, so it is not moved (review, 2026-12-04).
    [Fact]
    public void A_window_shown_again_from_the_tray_is_not_moved()
    {
        var manager = Started(code);
        screen.Rects[code.Handle] = OnMain;
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);
        var chat = Window(0x5, "Chat");
        screen.Rects[chat.Handle] = OnPrompter;
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Hidden, chat));

        Opens(chat, OnPrompter);

        Assert.Equal(2, ScreenOf(chat));
        Assert.Empty(screen.Moved);
    }

    // Every drop on a screen goes through the public MoveWindowToMonitor (the drop across a row's hairline, a pinned row,
    // a strip on an unnamed desktop), and each one allows the app, not only Assign's.
    [Fact]
    public void A_window_moved_there_by_a_drop_allows_its_app()
    {
        var manager = Started(code);
        screen.Rects[code.Handle] = OnMain;
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);

        Assert.True(manager.MoveWindowToMonitor(code.Handle, 2).IsSuccess);

        Assert.Equal(["Code"], manager.AllowedOnScreen(2));
    }

    // In the tiled workspace you are on, the Tiler places a new window (its fewest-windows rule never picks a kept-clear
    // screen); the manager moving it too made it jump twice, possibly to two different screens.
    [Fact]
    public void In_a_tiled_workspace_you_are_on_the_manager_leaves_the_window_to_the_tiler()
    {
        var manager = StartedWith(state => state with { Workspaces = [state.Workspaces[0] with { Tiled = true }] }, code);
        screen.Rects[code.Handle] = OnMain;
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);

        var browser = Window(0x3, "msedge");
        Opens(browser, OnPrompter);

        Assert.DoesNotContain(screen.Moved, m => m.Window == browser.Handle);
    }

    // Unticking takes every entry found on the screen away, so the tick cannot come back from a second entry.
    [Fact]
    public void Unmarking_removes_every_entry_found_on_the_screen()
    {
        var manager = StartedWith(state => state with
        {
            KeptClearScreens =
            [
                new KeptClearScreen(@"\\?\DISPLAY#SPD0001#old1#{g}", ["A"], ModelIsUnique: true),
                new KeptClearScreen(@"\\?\DISPLAY#SPD0001#old2#{g}", ["B"], ModelIsUnique: true),
            ],
        }, code);
        Assert.Equal([2], manager.KeptClearScreenNumbers());

        Assert.True(manager.SetKeptClear(2, false).IsSuccess);

        Assert.Empty(manager.KeptClearScreenNumbers());
    }

    // Marking again a screen found only by its model binds the entry to the monitor's own path, keeping its apps.
    [Fact]
    public void Marking_a_screen_found_by_its_model_binds_it_to_its_own_path()
    {
        var manager = StartedWith(state => state with
        {
            KeptClearScreens = [new KeptClearScreen(@"\\?\DISPLAY#SPD0001#old#{g}", ["Teleprompter"], ModelIsUnique: true)],
        }, code);

        Assert.True(manager.SetKeptClear(2, true).IsSuccess);

        var entry = Assert.Single(store.Stored.KeptClearScreens);
        Assert.Equal(PrompterId, entry.MonitorId);
        Assert.Equal(["Teleprompter"], entry.AllowedApps);
    }
}

// Which connected monitor a kept-clear entry is (KeptClearScreen.ScreenAmong).
public class KeptClearScreenMatchTests
{
    const string Dell7 = @"\\?\DISPLAY#DELD107#5&2b778957&0&UID4354#{e6f07b5f}";
    const string Dell6 = @"\\?\DISPLAY#DELD106#5&2b778957&0&UID4353#{e6f07b5f}";

    [Fact]
    public void The_exact_monitor_is_found()
    {
        var entry = new KeptClearScreen(Dell7, []);

        Assert.Equal(1, entry.ScreenAmong(new Dictionary<int, string> { [1] = Dell7, [2] = Dell6 }).Value);
    }

    // A virtual monitor may return with another instance part; the only monitor of its model is it.
    [Fact]
    public void The_only_monitor_of_the_same_model_is_found()
    {
        var entry = new KeptClearScreen(@"\\?\DISPLAY#SPD0001#7&aaaa&0&UID256#{e6f07b5f}", [], ModelIsUnique: true);

        Assert.Equal(3, entry.ScreenAmong(new Dictionary<int, string> { [1] = Dell7, [3] = @"\\?\DISPLAY#SPD0001#7&bbbb&0&UID257#{e6f07b5f}" }).Value);
    }

    // Two identical monitors when the screen was marked: the one left after the marked one is unplugged is the OTHER
    // monitor, so the entry is not found by its model (review, 2026-12-04).
    [Fact]
    public void An_entry_marked_beside_a_twin_is_not_found_by_model()
    {
        var entry = new KeptClearScreen(Dell7, [], ModelIsUnique: false);

        Assert.True(entry.ScreenAmong(new Dictionary<int, string> { [1] = @"\\?\DISPLAY#DELD107#5&2b778957&0&UID9999#{e6f07b5f}" }).HasNoValue);
    }

    [Fact]
    public void Two_monitors_of_one_model_find_nothing_by_model()
    {
        var entry = new KeptClearScreen(@"\\?\DISPLAY#DELD107#other#{e6f07b5f}", [], ModelIsUnique: true);

        Assert.True(entry.ScreenAmong(new Dictionary<int, string>
        {
            [1] = Dell7, [2] = @"\\?\DISPLAY#DELD107#5&2b778957&0&UID9999#{e6f07b5f}",
        }).HasNoValue);
    }
}
