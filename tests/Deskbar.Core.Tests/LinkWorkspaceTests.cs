using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tests;

// "Open in a new workspace" on a chat link (Deskbar task 05724df6, WorkspaceManager.LinkWorkspace.cs): a new workspace
// named after the task, right below the one in front, the task's window moved in, a switch into it, and the link in a new
// window of the default browser there. The launch is a fake that records what it was asked to start, and the default
// browser is a fixed path, as in RemoteControlOpenTests.
[Trait("Category", "WindowsOnly")]
public class LinkWorkspaceTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly List<ProgramLaunch> launched = [];
    readonly List<Uri> openedAsUsual = [];

    const string Edge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
    static readonly Uri Link = new("https://example.com/page");
    static readonly WindowHandle TaskWindow = new(0x10);

    DateTimeOffset time = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, clock: () => time, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    // How many switches had been asked for when the browser was started: the switch must come first.
    readonly List<int> switchesAtLaunch = [];

    LinkWorkspaceOpen Open(string name, Maybe<WindowHandle> companion, string? browser = Edge, bool launchFails = false,
        Func<WindowInfo, bool>? isAppWindow = null) =>
        new(name, companion, Link, browser is null ? Maybe<string>.None : browser,
            program =>
            {
                launched.Add(program);
                switchesAtLaunch.Add(desktops.Switches.Count);
                return launchFails ? Result.Failure<int?>("no browser") : Result.Success<int?>(null);
            },
            isAppWindow ?? (_ => false),
            uri =>
            {
                openedAsUsual.Add(uri);
                return Result.Success();
            });

    void Appear(WorkspaceManager manager, WindowInfo window, string onWorkspace)
    {
        desktops.WindowPlacements[window.Handle] = DesktopOf(manager, onWorkspace);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
    }

    // The manager follows the current desktop from Windows' change notification, so a switch is both halves.
    void StandOn(WorkspaceManager manager, string workspace)
    {
        desktops.CurrentDesktopId = DesktopOf(manager, workspace);
        desktops.CurrentChangedSubject.OnNext(desktops.CurrentDesktopId);
    }

    static Guid DesktopOf(WorkspaceManager manager, string workspace) =>
        manager.State.Workspaces.Single(w => w.Name == workspace).DesktopId!.Value;

    static WindowInfo TaskWindowInfo => new(TaskWindow, 4242, "Deskbar", @"C:\Deskbar\Deskbar.exe", "Fix the login page", null);

    static WindowInfo EdgeWindow(nint hwnd) => new(new WindowHandle(hwnd), 300, "msedge", Edge, "Example - Microsoft Edge", null);

    // The whole move: the workspace below the one in front, the task's window in it, the switch, the browser started
    // with --new-window and the link.
    [Fact]
    public void The_link_gets_a_new_workspace_below_the_one_in_front_with_the_task_window_and_a_new_browser_window()
    {
        var manager = Started();
        manager.AddWorkspace("Deskbar");
        manager.AddWorkspace("Other");
        StandOn(manager, "Deskbar");
        Appear(manager, TaskWindowInfo, "Deskbar");

        var made = manager.OpenLinkInNewWorkspace(Open("Fix the login page", TaskWindow));

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.Equal(["Deskbar", "Fix the login page", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Equal(made.Value.DesktopId, desktops.WindowPlacements[TaskWindow]);
        Assert.Equal(made.Value.DesktopId, desktops.Switches.Last());
        Assert.Equal(Edge, launched.Single().Program);
        Assert.Equal(["--new-window", Link.AbsoluteUri], launched.Single().Arguments);
        Assert.Empty(openedAsUsual);
        // The browser starts AFTER the switch, so a window it opens on the desktop in front opens in the new workspace.
        Assert.True(switchesAtLaunch.Single() > 0 && desktops.Switches[switchesAtLaunch.Single() - 1] == made.Value.DesktopId);
    }

    // A PWA of the same browser is neither "the browser is running" nor the window the link opens in.
    [Fact]
    public void A_pwa_window_of_the_browser_is_not_taken_for_the_links_window()
    {
        var manager = Started();
        manager.AddWorkspace("Deskbar");
        manager.AddWorkspace("Browsing");
        StandOn(manager, "Deskbar");
        Appear(manager, EdgeWindow(0x30), "Browsing");
        var pwa = EdgeWindow(0x40);

        var made = manager.OpenLinkInNewWorkspace(Open("Fix the login page", Maybe<WindowHandle>.None, isAppWindow: w => w.Handle == pwa.Handle));
        Appear(manager, pwa, "Browsing");
        Appear(manager, EdgeWindow(0x31), "Browsing");

        Assert.Equal(DesktopOf(manager, "Browsing"), desktops.WindowPlacements[pwa.Handle]);
        Assert.Equal(made.Value.DesktopId, desktops.WindowPlacements[new WindowHandle(0x31)]);
    }

    // A browser already running somewhere opens its new window wherever it likes; the expectation takes it into the new
    // workspace when it appears.
    [Fact]
    public void A_running_browsers_new_window_is_taken_into_the_new_workspace()
    {
        var manager = Started();
        manager.AddWorkspace("Deskbar");
        manager.AddWorkspace("Browsing");
        StandOn(manager, "Deskbar");
        Appear(manager, EdgeWindow(0x30), "Browsing");

        var made = manager.OpenLinkInNewWorkspace(Open("Fix the login page", Maybe<WindowHandle>.None));
        Appear(manager, EdgeWindow(0x31), "Browsing");

        Assert.True(made.IsSuccess);
        Assert.Equal(made.Value.DesktopId, desktops.WindowPlacements[new WindowHandle(0x31)]);
        // The window it already had stays where it was.
        Assert.Equal(DesktopOf(manager, "Browsing"), desktops.WindowPlacements[new WindowHandle(0x30)]);
    }

    // A browser that is not running starts cold on the desktop in front, the new workspace by then; no expectation, so
    // the windows a cold start restores are not herded.
    [Fact]
    public void A_browser_that_is_not_running_is_started_without_an_expectation()
    {
        var manager = Started();
        manager.AddWorkspace("Deskbar");
        manager.AddWorkspace("Browsing");
        StandOn(manager, "Deskbar");

        var made = manager.OpenLinkInNewWorkspace(Open("Fix the login page", Maybe<WindowHandle>.None));
        Appear(manager, EdgeWindow(0x31), "Browsing");

        Assert.True(made.IsSuccess);
        Assert.Single(launched);
        Assert.Equal(DesktopOf(manager, "Browsing"), desktops.WindowPlacements[new WindowHandle(0x31)]);
    }

    // A browser that does not take --new-window (not Chromium or Firefox), or none that can be read: the plain open,
    // after the switch.
    [Theory]
    [InlineData(@"C:\Program Files\Opera\launcher.exe")]
    [InlineData(null)]
    public void A_browser_without_a_new_window_flag_opens_the_link_as_usual(string? browser)
    {
        var manager = Started();
        manager.AddWorkspace("Deskbar");
        StandOn(manager, "Deskbar");

        var made = manager.OpenLinkInNewWorkspace(Open("Fix the login page", Maybe<WindowHandle>.None, browser));

        Assert.True(made.IsSuccess);
        Assert.Empty(launched);
        Assert.Equal([Link], openedAsUsual);
        Assert.Equal(made.Value.DesktopId, desktops.Switches.Last());
    }

    // A link's workspace is a throwaway (task e8344117): marked at once, and gone once the windows in it have closed.
    [Fact]
    public void The_links_workspace_is_a_throwaway_that_goes_with_its_last_window()
    {
        var manager = Started();
        manager.AddWorkspace("Deskbar");
        StandOn(manager, "Deskbar");
        Appear(manager, TaskWindowInfo, "Deskbar");

        var made = manager.OpenLinkInNewWorkspace(Open("Fix the login page", TaskWindow));

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.True(manager.State.Workspaces.Single(w => w.Id == made.Value.Id).BrokenOut);

        monitor.Dead.Add(TaskWindow);
        desktops.WindowPlacements.Remove(TaskWindow);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Disappeared, TaskWindowInfo));

        // The browser's window may still be on its way: the grace holds the workspace although the task window has left.
        Assert.Contains(manager.State.Workspaces, w => w.Id == made.Value.Id);

        time += TimeSpan.FromSeconds(31);
        manager.RepairWindowList();
        Assert.DoesNotContain(manager.State.Workspaces, w => w.Id == made.Value.Id);
    }

    // A task window that closed in the meantime does not stop the link: a plain switch into the new workspace.
    [Fact]
    public void A_companion_that_is_gone_still_opens_the_link_in_the_new_workspace()
    {
        var manager = Started();
        manager.AddWorkspace("Deskbar");
        StandOn(manager, "Deskbar");

        var made = manager.OpenLinkInNewWorkspace(Open("Fix the login page", new WindowHandle(0x99)));

        Assert.True(made.IsSuccess);
        Assert.Equal(made.Value.DesktopId, desktops.Switches.Last());
        Assert.Single(launched);
    }

    // A browser that cannot be started is said; the workspace and the move stand.
    [Fact]
    public void A_launch_that_fails_is_reported_and_the_workspace_stays()
    {
        var manager = Started();
        manager.AddWorkspace("Deskbar");
        StandOn(manager, "Deskbar");
        Appear(manager, TaskWindowInfo, "Deskbar");

        Appear(manager, EdgeWindow(0x30), "Deskbar");

        var made = manager.OpenLinkInNewWorkspace(Open("Fix the login page", TaskWindow, launchFails: true));
        // The expectation was withdrawn with the failed start: a browser window opened by hand later stays where it opens.
        Appear(manager, EdgeWindow(0x31), "Deskbar");

        Assert.True(made.IsFailure);
        var workspace = manager.State.Workspaces.Single(w => w.Name == "Fix the login page");
        Assert.Equal(workspace.DesktopId, desktops.WindowPlacements[TaskWindow]);
        Assert.Equal(DesktopOf(manager, "Deskbar"), desktops.WindowPlacements[new WindowHandle(0x31)]);
    }

    // The name: the task's title made free among the taken names (BreakOutName, whose own tests pin the cut), and "Link"
    // for a blank title.
    [Fact]
    public void The_name_is_the_task_title_made_free_or_Link_when_blank()
    {
        var manager = Started();
        manager.AddWorkspace("Deskbar");
        manager.AddWorkspace("Fix the login page");
        StandOn(manager, "Deskbar");

        Assert.Equal("Fix the login page 2", manager.OpenLinkInNewWorkspace(Open("Fix the login page", Maybe<WindowHandle>.None)).Value.Name);
        Assert.Equal("Link", manager.OpenLinkInNewWorkspace(Open("  ", Maybe<WindowHandle>.None)).Value.Name);
    }

    // The new workspace goes right below the one in front, in its group, where the eye already is.
    [Fact]
    public void The_new_workspace_joins_the_group_of_the_one_in_front()
    {
        var manager = Started();
        var first = manager.AddWorkspace("Deskbar").Value;
        manager.AddWorkspace("Other");
        var group = manager.CreateGroup("Work", first.Id);
        Assert.True(group.IsSuccess, group.IsFailure ? group.Error : "");
        StandOn(manager, "Deskbar");

        var made = manager.OpenLinkInNewWorkspace(Open("Fix the login page", Maybe<WindowHandle>.None));

        Assert.Equal(group.Value.Id, made.Value.GroupId);
    }
}
