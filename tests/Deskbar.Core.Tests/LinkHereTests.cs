using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tests;

// A task's link opened on the desktop in front (Deskbar task 18f7e775, WorkspaceManager.LinkHere.cs). Petre clicked a
// mockup link while standing in Deskbar, which had no Edge window; Edge put the link in its window on iam.ge and Windows
// took him there. Now a web link gets a new browser window when the default browser has plain windows only elsewhere,
// and the usual open otherwise. The launch is a fake that records what it was asked to start, as in LinkWorkspaceTests.
[Trait("Category", "WindowsOnly")]
public class LinkHereTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly List<ProgramLaunch> launched = [];
    readonly List<Uri> openedAsUsual = [];

    const string Edge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
    static readonly Uri Mockup = new("https://claude.ai/artifact/5QRWagDYoE66fNVi4EDvHH");

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        manager.AddWorkspace("Deskbar");
        manager.AddWorkspace("iam.ge");
        StandOn(manager, "Deskbar");
        return manager;
    }

    LinkHereOpen Open(Uri link, string? browser = Edge, bool launchFails = false, Func<WindowInfo, bool>? isAppWindow = null,
        string? fileOpensIn = null) =>
        new(link, browser is null ? Maybe<string>.None : browser,
            program =>
            {
                launched.Add(program);
                return launchFails ? Result.Failure<int?>("no browser") : Result.Success<int?>(null);
            },
            isAppWindow ?? (_ => false),
            uri =>
            {
                openedAsUsual.Add(uri);
                return Result.Success();
            },
            fileOpensIn is null ? null : _ => fileOpensIn);

    void Appear(WorkspaceManager manager, WindowInfo window, string onWorkspace)
    {
        desktops.WindowPlacements[window.Handle] = DesktopOf(manager, onWorkspace);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
    }

    void StandOn(WorkspaceManager manager, string workspace)
    {
        desktops.CurrentDesktopId = DesktopOf(manager, workspace);
        desktops.CurrentChangedSubject.OnNext(desktops.CurrentDesktopId);
    }

    static Guid DesktopOf(WorkspaceManager manager, string workspace) =>
        manager.State.Workspaces.Single(w => w.Name == workspace).DesktopId!.Value;

    static WindowInfo EdgeWindow(nint hwnd) => new(new WindowHandle(hwnd), 300, "msedge", Edge, "Claude - Work - Microsoft Edge", null);

    // The reported case: Edge's only window is on iam.ge, Petre is on Deskbar. A new Edge window is started, and Edge's
    // next new plain window is expected in Deskbar, so it cannot land on iam.ge.
    [Fact]
    public void With_the_browser_only_on_another_desktop_the_link_gets_a_new_window_here()
    {
        var manager = Started();
        Appear(manager, EdgeWindow(0x3611060), "iam.ge");

        var opened = manager.OpenLinkHere(Open(Mockup));

        Assert.True(opened.IsSuccess, opened.IsFailure ? opened.Error : "");
        Assert.Equal(Edge, launched.Single().Program);
        Assert.Equal(["--new-window", Mockup.AbsoluteUri], launched.Single().Arguments);
        Assert.Empty(openedAsUsual);

        var newWindow = EdgeWindow(0x20);
        Appear(manager, newWindow, "iam.ge");
        Assert.Equal(DesktopOf(manager, "Deskbar"), desktops.WindowPlacements[newWindow.Handle]);
    }

    // The panel's switch-then-open (TasksBoard.OpenLink): the switch to the task's workspace has returned, but Windows'
    // notice of it has not arrived yet. The new window is expected in the workspace switched to, not the one left.
    [Fact]
    public void Right_after_a_switch_the_new_window_is_expected_where_the_switch_went()
    {
        var manager = Started();
        manager.AddWorkspace("Services");
        Appear(manager, EdgeWindow(0x3611060), "iam.ge");
        Assert.True(manager.Switch(manager.State.Workspaces.Single(w => w.Name == "Services").Id).IsSuccess);
        // In the app the placement cache answers the switched-to desktop at once (PlacementCache.Switch); the fake has
        // no cache, so it is told directly. The change notice is NOT raised: CurrentWorkspaceId still says Deskbar.
        desktops.CurrentDesktopId = DesktopOf(manager, "Services");

        manager.OpenLinkHere(Open(Mockup));

        Assert.Single(launched);
        var newWindow = EdgeWindow(0x20);
        Appear(manager, newWindow, "iam.ge");
        Assert.Equal(DesktopOf(manager, "Services"), desktops.WindowPlacements[newWindow.Handle]);
    }

    // The click two minutes earlier that went right: an Edge window was on Deskbar, so the link is a tab in it.
    [Fact]
    public void With_a_browser_window_here_the_link_opens_as_usual()
    {
        var manager = Started();
        Appear(manager, EdgeWindow(0x3611060), "iam.ge");
        Appear(manager, EdgeWindow(0xEE19B8), "Deskbar");

        var opened = manager.OpenLinkHere(Open(Mockup));

        Assert.Equal([Mockup], openedAsUsual);
        Assert.Empty(launched);
        Assert.Contains("is here", opened.Value);
    }

    // Edge not running: a cold start opens on the desktop in front anyway, and must not be told to make an extra window.
    [Fact]
    public void With_the_browser_not_running_the_link_opens_as_usual()
    {
        var manager = Started();

        manager.OpenLinkHere(Open(Mockup));

        Assert.Equal([Mockup], openedAsUsual);
        Assert.Empty(launched);
    }

    // A PWA here never takes a link the shell hands to Edge, and a window pinned to every desktop is not this desktop's
    // to Edge: neither counts as a browser window here.
    [Fact]
    public void A_pwa_or_a_pinned_browser_window_here_does_not_count()
    {
        var manager = Started();
        Appear(manager, EdgeWindow(0x3611060), "iam.ge");
        var pwa = EdgeWindow(0x30);
        var pinned = EdgeWindow(0x40);
        Appear(manager, pwa, "Deskbar");
        Appear(manager, pinned, "Deskbar");
        desktops.PinnedWindows.Add(pinned.Handle);

        manager.OpenLinkHere(Open(Mockup, isAppWindow: w => w.Handle == pwa.Handle));

        Assert.Single(launched);
        Assert.Empty(openedAsUsual);
    }

    // A file link, or a default browser that is not known to take --new-window, is the shell's.
    [Theory]
    [InlineData("file:///C:/repos/mockup.html", Edge)]
    [InlineData("https://example.com/page", @"C:\Program Files\Opera\opera_unknown.exe")]
    [InlineData("https://example.com/page", null)]
    public void Other_links_and_browsers_open_as_usual(string link, string? browser)
    {
        var manager = Started();
        Appear(manager, EdgeWindow(0x3611060), "iam.ge");

        manager.OpenLinkHere(Open(new Uri(link), browser));

        Assert.Single(openedAsUsual);
        Assert.Empty(launched);
    }

    // A start that fails says so, so the App can fall back to the plain open, and leaves no expectation behind to take
    // a browser window Petre opens by hand later.
    [Fact]
    public void A_failed_start_is_a_failure_and_expects_nothing()
    {
        var manager = Started();
        Appear(manager, EdgeWindow(0x3611060), "iam.ge");

        var opened = manager.OpenLinkHere(Open(Mockup, launchFails: true));

        Assert.True(opened.IsFailure);
        var later = EdgeWindow(0x50);
        Appear(manager, later, "iam.ge");
        Assert.Equal(DesktopOf(manager, "iam.ge"), desktops.WindowPlacements[later.Handle]);
    }

    // A FILE LINK A BROWSER OPENS (Deskbar task d0c4530a): a signed PDF's file:/// link clicked on LLC, the PDF type's
    // program Edge, and Edge's only window on another desktop. It gets a new Edge window here, as a web link does.
    static readonly Uri SignedPdf = new("file:///E:/repos/LLC/founding-agreements/filled/DIGY%20404970019-signed.pdf");

    [Fact]
    public void A_file_a_browser_opens_gets_a_new_window_here_like_a_web_link()
    {
        var manager = Started();
        Appear(manager, EdgeWindow(0x3611060), "iam.ge");

        var opened = manager.OpenLinkHere(Open(SignedPdf, fileOpensIn: Edge));

        Assert.True(opened.IsSuccess, opened.IsFailure ? opened.Error : "");
        Assert.Equal(Edge, launched.Single().Program);
        Assert.Equal(["--new-window", SignedPdf.AbsoluteUri], launched.Single().Arguments);
        Assert.Empty(openedAsUsual);
    }

    // The file's own browser is used, not the https default: a PDF can open in Edge while the default browser is Chrome.
    [Fact]
    public void A_file_link_starts_the_browser_its_type_opens_in()
    {
        var manager = Started();
        Appear(manager, EdgeWindow(0x3611060), "iam.ge");

        manager.OpenLinkHere(Open(SignedPdf, browser: @"C:\Program Files\Google\Chrome\Application\chrome.exe", fileOpensIn: Edge));

        Assert.Equal(Edge, launched.Single().Program);
    }

    // A file whose program is not a browser (an editor) opens on the desktop in front by itself; one a browser opens
    // while that browser already has a window here becomes a tab in it, as a web link does.
    [Fact]
    public void A_file_for_another_program_or_with_the_browser_here_opens_as_usual()
    {
        var manager = Started();
        Appear(manager, EdgeWindow(0x3611060), "iam.ge");
        manager.OpenLinkHere(Open(new Uri("file:///C:/repos/notes.txt"), fileOpensIn: @"C:\Program Files\Microsoft VS Code\Code.exe"));

        Appear(manager, EdgeWindow(0x20), "Deskbar");
        manager.OpenLinkHere(Open(SignedPdf, fileOpensIn: Edge));

        Assert.Equal(2, openedAsUsual.Count);
        Assert.Empty(launched);
    }
}
