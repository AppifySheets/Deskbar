using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// BREAK OUT TO A NEW WORKSPACE (Deskbar task 5cdf68d4, WorkspaceManager.BreakOut.cs). Petre: "take the current screen
// to a new workspace it creates", "it should only take one of the screens", "the other should be empty on the new
// workspace; layout should follow", and per window, "right clicking on the icon anywhere should give me a break out to
// new workspace". He picked "go with them". Screen 1 is on the left, screen 2 on the right.
public class BreakOutTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeStore store = new();
    readonly FakeScreenLayout screen = new();

    static readonly MonitorBounds Left = new(0, 0, 1920, 1080);
    static readonly MonitorBounds Right = new(1920, 0, 3840, 1080);
    static readonly WindowRect OnLeft = new(100, 100, 900, 700);
    static readonly WindowRect OnRight = new(2000, 100, 3000, 700);

    static WindowInfo Window(nint handle, string process, string title) =>
        new(new WindowHandle(handle), (int)handle, process, $@"C:\{process}.exe", title, $@"""C:\{process}.exe""");

    readonly WindowInfo code = Window(0x1, "Code", "TaskSpaces");
    readonly WindowInfo edge = Window(0x2, "msedge", "Pull request 1011 - Microsoft Edge");
    readonly WindowInfo mail = Window(0x3, "olk", "Inbox");

    // Made up front, so a test can name their desktops while it lists where its windows are.
    readonly Workspace work = new(Guid.NewGuid(), "Work", Guid.NewGuid());
    readonly Workspace other = new(Guid.NewGuid(), "Other", Guid.NewGuid());

    // Two workspaces, Work in front and Other after it; `placed` puts each window on a desktop and a screen.
    WorkspaceManager Started(Func<AppState, AppState>? adjust, params (WindowInfo Window, Guid Desktop, WindowRect Rect)[] placed)
    {
        desktops.Desktops.Add(new DesktopInfo(work.DesktopId!.Value, work.Name));
        desktops.Desktops.Add(new DesktopInfo(other.DesktopId!.Value, other.Name));
        store.Stored = (adjust ?? (s => s))(AppState.Empty with { Workspaces = [work, other] });
        desktops.CurrentDesktopId = work.DesktopId!.Value;

        placed.ToList().ForEach(p =>
        {
            monitor.InitialWindows.Add(p.Window);
            desktops.WindowPlacements[p.Window.Handle] = p.Desktop;
            screen.Rects[p.Window.Handle] = p.Rect;
        });
        screen.Facts = ScreenFacts.Empty with
        {
            PrimaryMonitor = 1,
            MonitorPlacement = new Dictionary<int, MonitorBounds> { [1] = Left, [2] = Right },
        };

        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store, screenLayout: screen);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    WorkspaceManager Started(params (WindowInfo Window, Guid Desktop, WindowRect Rect)[] placed) => Started(null, placed);

    Guid Here => work.DesktopId!.Value;

    [Fact]
    public void A_window_breaks_out_into_a_workspace_named_after_it_right_below_the_one_in_front_and_you_go_with_it()
    {
        var manager = Started((code, Here, OnLeft), (edge, Here, OnRight));

        var made = manager.BreakOutWindow(code.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.Equal(["Work", "TaskSpaces", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Equal(made.Value.DesktopId, desktops.WindowPlacements[code.Handle]);
        Assert.Equal(Here, desktops.WindowPlacements[edge.Handle]);
        Assert.Equal(made.Value.DesktopId, desktops.Switches.Last());
    }

    // Deskbar task 421eec24: a pinned row is drawn at the top but stored where it was, so a plain row stored right after
    // it was drawn near the bottom of the bar, among the rows a full docked bar clips. The break-out keeps that stored
    // place (no row before it changes colour) and is pinned too, so it is drawn in the pinned block right below.
    [Fact]
    public void A_break_out_from_a_pinned_workspace_is_pinned_too_and_drawn_right_below_it()
    {
        var manager = Started(
            s => s with { Workspaces = [other, work with { Pinned = true }] },
            (code, Here, OnLeft), (edge, Here, OnRight));

        var made = manager.BreakOutWindow(code.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.Equal(["Other", "Work", "TaskSpaces"], manager.State.Workspaces.Select(w => w.Name));
        var stored = manager.State.Workspaces.Single(w => w.Id == made.Value.Id);
        Assert.True(stored.Pinned);
        Assert.True(stored.BrokenOut);
        Assert.Null(manager.State.GroupOf(made.Value.Id));
        Assert.Equal(1, manager.RowOf(work.Id).GetValueOrDefault());
        Assert.Equal(2, manager.RowOf(made.Value.Id).GetValueOrDefault());
        Assert.Equal(3, manager.RowOf(other.Id).GetValueOrDefault());
    }

    [Fact]
    public void A_break_out_from_a_plain_workspace_is_not_pinned()
    {
        var manager = Started((code, Here, OnLeft), (edge, Here, OnRight));

        var made = manager.BreakOutWindow(code.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.False(manager.State.Workspaces.Single(w => w.Id == made.Value.Id).Pinned);
    }

    [Fact]
    public void A_screen_breaks_out_alone_and_the_other_screens_windows_stay()
    {
        var manager = Started((code, Here, OnLeft), (mail, Here, OnLeft), (edge, Here, OnRight));

        var made = manager.BreakOutScreen(1, code.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.Equal("TaskSpaces", made.Value.Name);
        Assert.Equal(made.Value.DesktopId, desktops.WindowPlacements[code.Handle]);
        Assert.Equal(made.Value.DesktopId, desktops.WindowPlacements[mail.Handle]);
        Assert.Equal(Here, desktops.WindowPlacements[edge.Handle]);
        Assert.Equal(made.Value.DesktopId, desktops.Switches.Last());
    }

    [Fact]
    public void A_screen_break_out_keeps_each_window_where_it_is_on_its_screen()
    {
        var manager = Started((code, Here, OnLeft), (mail, Here, OnLeft));

        Assert.True(manager.BreakOutScreen(1, code.Handle).IsSuccess);

        Assert.Equal(OnLeft, screen.Rects[code.Handle]);
        Assert.Equal(OnLeft, screen.Rects[mail.Handle]);
    }

    [Fact]
    public void A_screen_break_out_leaves_other_workspaces_windows_on_that_screen_alone()
    {
        var manager = Started((code, Here, OnLeft), (mail, other.DesktopId!.Value, OnLeft));

        var made = manager.BreakOutScreen(1, code.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.Equal(other.DesktopId, desktops.WindowPlacements[mail.Handle]);
    }

    [Fact]
    public void A_screen_break_out_leaves_pinned_windows_pinned_and_where_they_are()
    {
        desktops.PinnedWindows.Add(mail.Handle);
        var manager = Started((code, Here, OnLeft), (mail, Here, OnLeft));

        Assert.True(manager.BreakOutScreen(1, code.Handle).IsSuccess);

        Assert.Contains(mail.Handle, desktops.PinnedWindows);
        Assert.Equal(Here, desktops.WindowPlacements[mail.Handle]);
    }

    [Fact]
    public void A_screen_with_nothing_to_break_out_makes_no_workspace()
    {
        var manager = Started((edge, Here, OnRight));

        var made = manager.BreakOutScreen(1);

        Assert.True(made.IsFailure);
        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Empty(desktops.Switches);
    }

    [Fact]
    public void Without_a_front_the_screen_break_out_names_the_workspace_after_the_window_you_are_in()
    {
        monitor.ForegroundWindow = mail.Handle;
        var manager = Started((code, Here, OnLeft), (mail, Here, OnLeft));

        var made = manager.BreakOutScreen(1);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.Equal("Inbox", made.Value.Name);
    }

    [Fact]
    public void A_break_out_from_a_grouped_workspace_joins_its_group()
    {
        var group = new Group(Guid.NewGuid(), "Clients");
        var manager = Started(s => s with
        {
            Groups = [group],
            Workspaces = s.Workspaces.Select(w => w with { GroupId = group.Id }).ToList(),
        }, (code, Here, OnLeft));

        var made = manager.BreakOutWindow(code.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.Equal(group.Id, made.Value.GroupId);
        Assert.Equal(1, manager.State.Workspaces.ToList().FindIndex(w => w.Id == made.Value.Id));
    }

    // Deskbar task 1c19c921, Petre: "breakout to new workspace should copy the current workspace tiling and folder
    // settings". The tiling switches and the folders come along; the source's split trees do not (they are shaped around
    // windows the new workspace does not have), and the repos folder new workspaces are offered stays where it was.
    [Fact]
    public void A_break_out_copies_the_tiling_and_folder_settings_of_the_workspace_it_comes_from()
    {
        var manager = Started(s => s with
        {
            ReposFolder = @"D:\elsewhere",
            Workspaces = s.Workspaces.Select(w => w.Id == work.Id
                ? w with
                {
                    Tiled = true,
                    TileKeepsSpace = true,
                    Folder = @"E:\repos\TaskSpaces",
                    HiddenFolders = [@"C:\Users\me\AppData\Roaming\Deskbar"],
                    TileLayouts = [new ScreenTileLayout("0,0,1920,1080", Deskbar.Core.Tiling.TileLayout.Automatic(2))],
                }
                : w).ToList(),
        }, (code, Here, OnLeft), (mail, Here, OnLeft), (edge, Here, OnRight));

        var made = manager.BreakOutScreen(1);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        var stored = manager.State.Workspaces.Single(w => w.Id == made.Value.Id);
        Assert.Equal(stored, made.Value);
        Assert.True(stored.Tiled);
        Assert.True(stored.TileKeepsSpace);
        Assert.Equal(@"E:\repos\TaskSpaces", stored.Folder);
        Assert.Equal([@"C:\Users\me\AppData\Roaming\Deskbar"], stored.HiddenFolders);
        Assert.Empty(stored.TileLayouts);
        Assert.Equal(@"D:\elsewhere", manager.State.ReposFolder);
    }

    // A window's icon menu works on any row: broken out from a row that is not in front, it takes THAT row's settings,
    // even though the new workspace is placed beside the one in front.
    [Fact]
    public void A_window_broken_out_from_another_row_takes_that_rows_settings_not_the_ones_in_front()
    {
        var manager = Started(s => s with
        {
            Workspaces = s.Workspaces.Select(w => w.Id == work.Id
                ? w with { Tiled = true, TileKeepsSpace = true, Folder = @"E:\repos\Front", HiddenFolders = [@"C:\front"] }
                : w with { Folder = @"E:\repos\Other" }).ToList(),
        }, (code, Here, OnLeft), (mail, other.DesktopId!.Value, OnLeft));

        var made = manager.BreakOutWindow(mail.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.False(made.Value.Tiled);
        Assert.False(made.Value.TileKeepsSpace);
        Assert.Equal(@"E:\repos\Other", made.Value.Folder);
        Assert.Empty(made.Value.HiddenFolders);
    }

    // A window pinned to every desktop is in every workspace, so it takes the settings of the one in front.
    [Fact]
    public void A_pinned_window_broken_out_takes_the_settings_of_the_workspace_in_front()
    {
        var manager = Started(s => s with
        {
            Workspaces = s.Workspaces.Select(w => w.Id == work.Id ? w with { Tiled = true, Folder = @"E:\repos\Front" } : w).ToList(),
        }, (code, Here, OnLeft));
        desktops.PinnedWindows.Add(code.Handle);

        var made = manager.BreakOutWindow(code.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.True(made.Value.Tiled);
        Assert.Equal(@"E:\repos\Front", made.Value.Folder);
    }

    // A break-out that moves nothing takes its workspace away again, copied settings and all, and leaves the repos
    // folder where it was.
    [Fact]
    public void A_failed_break_out_from_a_tiled_workspace_with_a_folder_leaves_nothing_behind()
    {
        var manager = Started(s => s with
        {
            ReposFolder = @"D:\elsewhere",
            Workspaces = s.Workspaces.Select(w => w.Id == work.Id ? w with { Tiled = true, Folder = @"E:\repos\TaskSpaces" } : w).ToList(),
        }, (code, Here, OnLeft));
        desktops.RejectMoveFor.Add(code.Handle);

        Assert.True(manager.BreakOutWindow(code.Handle).IsFailure);
        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Equal(@"D:\elsewhere", manager.State.ReposFolder);
    }

    // A plain source (untiled, no folder) gives a plain workspace, as every break-out did before.
    [Fact]
    public void A_break_out_from_a_plain_workspace_is_plain()
    {
        var manager = Started((code, Here, OnLeft));

        var made = manager.BreakOutWindow(code.Handle);

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.False(made.Value.Tiled);
        Assert.Null(made.Value.Folder);
        Assert.Empty(made.Value.HiddenFolders);
    }

    [Fact]
    public void A_second_break_out_of_the_same_name_gets_a_number()
    {
        var manager = Started((code, Here, OnLeft), (Window(0x4, "Code", "TaskSpaces"), Here, OnRight));

        Assert.True(manager.BreakOutWindow(code.Handle).IsSuccess);
        var second = manager.BreakOutWindow(new WindowHandle(0x4));

        Assert.True(second.IsSuccess, second.IsFailure ? second.Error : "");
        Assert.Equal("TaskSpaces 2", second.Value.Name);
    }

    [Fact]
    public void A_window_that_is_gone_breaks_out_nothing()
    {
        var manager = Started((code, Here, OnLeft));

        Assert.True(manager.BreakOutWindow(new WindowHandle(0x99)).IsFailure);
        Assert.Equal(2, manager.State.Workspaces.Count);
    }

    // An elevated window refuses the move: the new workspace would be empty, so it goes again and nothing switches.
    [Fact]
    public void A_break_out_that_moves_nothing_leaves_no_workspace_behind()
    {
        var manager = Started((code, Here, OnLeft));
        desktops.RejectMoveFor.Add(code.Handle);

        var made = manager.BreakOutWindow(code.Handle);

        Assert.True(made.IsFailure);
        Assert.Equal(["Work", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Equal(2, desktops.Desktops.Count);
        Assert.Empty(desktops.Switches);
    }

    // One window refusing does not stop the rest: they land, you go with them, and the reply names the refusal.
    [Fact]
    public void A_screen_break_out_moves_what_it_can_and_says_what_it_could_not()
    {
        var manager = Started((code, Here, OnLeft), (mail, Here, OnLeft));
        desktops.RejectMoveFor.Add(mail.Handle);

        var made = manager.BreakOutScreen(1, code.Handle);

        Assert.True(made.IsFailure);
        var broken = Assert.Single(manager.State.Workspaces, w => w.Name == "TaskSpaces");
        Assert.Equal(broken.DesktopId, desktops.WindowPlacements[code.Handle]);
        Assert.Equal(broken.DesktopId, desktops.Switches.Last());
    }

    [Fact]
    public void A_cut_never_splits_an_emoji()
    {
        // 30 letters, then an emoji (two UTF-16 units) across the cut at 31.
        var name = BreakOutName.For(new string('a', 30) + "\U0001F600 and more", "msedge", []);

        Assert.DoesNotContain(name, char.IsSurrogate);
        Assert.EndsWith("…", name);
    }

    [Theory]
    [InlineData("TaskSpaces", "Code", "TaskSpaces")]
    [InlineData("  padded  ", "Code", "padded")]
    [InlineData("", "Code", "Code")]
    [InlineData(" ", "", "Window")]
    public void The_name_is_the_title_else_the_process(string title, string process, string expected) =>
        Assert.Equal(expected, BreakOutName.For(title, process, []));

    [Fact]
    public void A_long_title_is_cut_with_an_ellipsis()
    {
        var name = BreakOutName.For("FloatingBar.Strips.cs - TaskSpaces - Visual Studio Code", "Code", []);

        Assert.Equal(BreakOutName.MaxLength, name.Length);
        Assert.EndsWith("…", name);
        Assert.StartsWith("FloatingBar.Strips.cs - TaskSpa", name);
    }

    [Fact]
    public void A_taken_name_gets_the_first_free_number_whatever_its_case() =>
        Assert.Equal("Code 3", BreakOutName.For("Code", "Code", ["code", "CODE 2", "Other"]));
}
