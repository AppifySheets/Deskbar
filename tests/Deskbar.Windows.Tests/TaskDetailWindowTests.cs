using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;
using WindowHandle = Deskbar.Core.Domain.WindowHandle;

namespace Deskbar.Windows.Tests;

// A task in a window of its own (task dca4ebeb; TaskDetailWindow, TasksBoard.OpenWindow). Built over the same harness as
// the board's tests (TasksBoardTests): a real TaskService on an in-memory store, the panel behind a TasksPanelRig whose
// seams are all faked. The task windows are real windows, so run these on the hidden desktop (scripts/test-hidden.ps1).
public class TaskDetailWindowTests
{
    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    static readonly DateTimeOffset Start = new(2026, 11, 25, 9, 0, 0, TimeSpan.Zero);

    sealed class Rig : IDisposable
    {
        public required Harness Harness { get; init; }
        public required TasksWindow Panel { get; init; }
        public required TasksBoard Board { get; init; }
        public required TaskService Tasks { get; init; }
        public required List<(nint Window, Maybe<Guid> Workspace)> Brought { get; init; }
        // The windows shown without activation (Deskbar task 2d3ccb8d, TasksBoard.ShowTaskWindowHere).
        public required List<(nint Window, Maybe<Guid> Workspace)> ShownQuietly { get; init; }
        public required List<Uri> Opened { get; init; }
        // Whether each window handed to BringTaskWindowForward was already on screen then (Deskbar task 610dfa99: it must
        // be, so the App moves a window the shell has placed and then switches with it).
        public required List<bool> BroughtShown { get; init; }
        // The pictures a click asked the lightbox for (task f8325b75): by path for a saved one, by bytes for a waiting one.
        public required List<string> OpenedPaths { get; init; }
        public required List<byte[]> OpenedPending { get; init; }

        public void Dispose()
        {
            Board.Shutdown();
        }
    }

    // `newThrowaway` stands in for the App's WorkspaceManager.NewThrowawayBesideCurrent (Deskbar task fdbc8832).
    static Rig Build(Func<string, Result<Guid>>? newThrowaway = null)
    {
        var harness = Harness.Build();
        var minutes = 0;
        var tasks = new TaskService(new MemoryStore(), () => Start.AddMinutes(minutes++));
        var scratch = Path.Combine(Path.GetTempPath(), "deskbar-task-window-tests");
#pragma warning disable WPF0001 // ThemeMode is experimental: the app runs under ThemeMode="System" (App.xaml), so the window tests do too
        var panel = new TasksWindow { ThemeMode = ThemeMode.System, Quiet = true, Now = () => Start.AddHours(1), StateDir = scratch, OpenImage = _ => { } };
#pragma warning restore WPF0001
        Assert.True(harness.Manager.SaveTasksPanel(new TasksPanelState(false, 1000) { Inbox = false }).IsSuccess);
        var rig = new TasksPanelRig(panel).Docked("right", null);
        var brought = new List<(nint Window, Maybe<Guid> Workspace)>();
        var shownQuietly = new List<(nint Window, Maybe<Guid> Workspace)>();
        var opened = new List<Uri>();
        var broughtShown = new List<bool>();
        var openedPaths = new List<string>();
        var openedPending = new List<byte[]>();
        var board = new TasksBoard(panel, rig.Panel, tasks, harness.Manager, _ => Result.Success(), now: () => Start.AddHours(1))
        {
            // A scratch picture folder, and a click on a picture recorded rather than opening a viewer.
            NewTaskWindow = () => new TaskDetailWindow { StateDir = scratch, OpenImage = openedPaths.Add, OpenPendingImage = openedPending.Add, Now = () => Start.AddHours(1) },
            // Recorded instead of moved between desktops and activated: the App's seam.
            BringTaskWindowForward = (window, workspace) =>
            {
                brought.Add((window, workspace));
                broughtShown.Add(System.Windows.Interop.HwndSource.FromHwnd(window)?.RootVisual is Window { IsVisible: true });
            },
            // The same for an add box's start, which shows the window without activating it (task 2d3ccb8d).
            ShowTaskWindowHere = (window, workspace) => shownQuietly.Add((window, workspace)),
            NewThrowawayWorkspace = newThrowaway,
            // A link's final open (task 26f15d70) recorded, never a real browser.
            OpenUri = opened.Add,
        };
        return new Rig { Harness = harness, Panel = panel, Board = board, Tasks = tasks, Brought = brought, ShownQuietly = shownQuietly, Opened = opened, BroughtShown = broughtShown, OpenedPaths = openedPaths, OpenedPending = openedPending };
    }

    static IEnumerable<object> Inside(object node) =>
        new[] { node }.Concat(node is DependencyObject d ? LogicalTreeHelper.GetChildren(d).Cast<object>().SelectMany(Inside) : []);

    static int CommentsShown(TaskDetailWindow window) =>
        Inside(window).OfType<FrameworkElement>().Count(e => Equals(e.Tag, TaskDetailWindow.CommentTag));

    // The whole task, in a window titled after it: the description and EVERY comment, where the panel shows the latest
    // three, each cut to three lines.
    [Fact]
    public void Open_in_window_shows_the_whole_task() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Store listing refresh", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Tasks.Describe(id, "New screenshots and copy.\n\n### What we know\n- free for personal use").IsSuccess);
        Enumerable.Range(1, 5).ToList().ForEach(i => Assert.True(t.Tasks.Comment(id, Maybe<string>.None, $"Comment {i}").IsSuccess));

        Assert.True(t.Board.OpenWindow(id).IsSuccess);

        var window = t.Board.WindowOf(id);
        Assert.NotNull(window);
        Assert.True(window.IsVisible);
        Assert.StartsWith("Store listing refresh", window.Title);
        Assert.Equal(5, CommentsShown(window));
        Assert.Contains(Inside(window).OfType<RichTextBox>(), box => Equals(box.Tag, TaskDetailWindow.DescriptionTag));
        Assert.Single(t.Brought);
    });

    // Deskbar task 2d3ccb8d (Petre: "when i add a new task and if i want it to start immediately, open its window
    // separately, even if it's going to hold due to limits"): an add box's start opens the task window with activate:
    // false. It is shown, never activated: it goes through ShowTaskWindowHere, not BringTaskWindowForward, and its first
    // Show does not take the foreground. A second quiet open of the same task reuses the one window.
    // Task fdbc8832: "Open in a new workspace" asks for the workspace by the task's title, then sends the task's window
    // there rather than to the task's own workspace, opening it when it has none and taking the open one when it has.
    [Fact]
    public void Open_in_a_new_workspace_sends_the_window_to_the_new_workspace() => StaThread.Run(() =>
    {
        var asked = new List<string>();
        var made = new[] { Guid.NewGuid(), Guid.NewGuid() };
        using var t = Build(newThrowaway: title =>
        {
            asked.Add(title);
            return Result.Success(made[asked.Count - 1]);
        });
        var id = t.Tasks.AddNote("Store listing refresh", Maybe<Guid>.None).Value.Id;

        Assert.True(t.Board.OpenInNewWorkspace(id).IsSuccess);

        Assert.Equal(["Store listing refresh"], asked);
        var window = t.Board.WindowOf(id);
        Assert.NotNull(window);
        var (first, into) = Assert.Single(t.Brought);
        Assert.Equal(made[0], into.Value);

        // Open already: the same window goes to the second new workspace.
        Assert.True(t.Board.OpenInNewWorkspace(id).IsSuccess);
        Assert.Same(window, t.Board.WindowOf(id));
        Assert.Equal((first, Maybe.From(made[1])), t.Brought[1]);
    });

    // A workspace that cannot be made opens nothing, and says so.
    [Fact]
    public void Open_in_a_new_workspace_opens_nothing_when_the_workspace_cannot_be_made() => StaThread.Run(() =>
    {
        using var t = Build(newThrowaway: _ => Result.Failure<Guid>("no desktop"));
        var id = t.Tasks.AddNote("Store listing refresh", Maybe<Guid>.None).Value.Id;

        var opened = t.Board.OpenInNewWorkspace(id);

        Assert.True(opened.IsFailure);
        Assert.Equal("no desktop", opened.Error);
        Assert.Null(t.Board.WindowOf(id));
        Assert.Empty(t.Brought);
    });

    [Fact]
    public void A_quiet_open_shows_the_window_without_activating_it() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Start me now", Maybe<Guid>.None).Value.Id;

        Assert.True(t.Board.OpenWindow(id, activate: false).IsSuccess);

        var window = t.Board.WindowOf(id);
        Assert.NotNull(window);
        Assert.True(window.IsVisible);
        Assert.False(window.ShowActivated);
        Assert.Empty(t.Brought);
        Assert.Single(t.ShownQuietly);

        Assert.True(t.Board.OpenWindow(id, activate: false).IsSuccess);
        Assert.Same(window, t.Board.WindowOf(id));
        Assert.Equal(2, t.ShownQuietly.Count);
        Assert.Empty(t.Brought);
    });

    // Deskbar task 6fd73502 (Petre: "when opening tasks in their own windows, open them in their own workspaces"): the
    // board hands the App the task's workspace with the window, on a click and on a quiet open alike, and none for a task
    // on no workspace, which the App then opens on the desktop in front. Read from the board at each open, so a task
    // moved to another workspace since its window opened takes the window there on the next open.
    [Fact]
    public void A_task_window_goes_to_its_tasks_workspace() => StaThread.Run(() =>
    {
        using var t = Build();
        var sparrow = t.Harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow");
        var onSparrow = t.Tasks.AddNote("Services ticket", sparrow.Id).Value.Id;
        var free = t.Tasks.AddNote("Store listing refresh", Maybe<Guid>.None).Value.Id;

        Assert.True(t.Board.OpenWindow(onSparrow).IsSuccess);
        Assert.True(t.Board.OpenWindow(free).IsSuccess);
        Assert.True(t.Board.OpenWindow(onSparrow, activate: false).IsSuccess);

        var sparrowWindow = t.Board.WindowOf(onSparrow)!.EnsureHandle();
        Assert.Equal([(sparrowWindow, Maybe<Guid>.From(sparrow.Id)), (t.Board.WindowOf(free)!.EnsureHandle(), Maybe<Guid>.None)], t.Brought);
        Assert.Equal([(sparrowWindow, Maybe<Guid>.From(sparrow.Id))], t.ShownQuietly);

        // Moved to no workspace while its window is open: the next open hands none, so it comes to the desktop in front.
        Assert.True(t.Tasks.MoveTo(onSparrow, Maybe<Guid>.None).IsSuccess);
        Assert.True(t.Board.OpenWindow(onSparrow).IsSuccess);
        Assert.Equal((sparrowWindow, Maybe<Guid>.None), t.Brought[^1]);
    });

    // Deskbar task 610dfa99 ("opening a task does open it in a separate window but doesn't always follow it"): a click on
    // a task whose window is NEW shows the window first, on the desktop in front, and only then hands it to the App to be
    // moved to the task's workspace and switched to. Switching before the first show never placed the window (its desktop
    // is settled when its handle is made) and sent Windows back to the old desktop; nothing switches before the show now.
    [Fact]
    public void A_new_window_is_shown_before_it_is_taken_to_its_workspace() => StaThread.Run(() =>
    {
        using var t = Build();
        var sparrow = t.Harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow");
        var clicked = t.Tasks.AddNote("Services ticket", sparrow.Id).Value.Id;
        var quiet = t.Tasks.AddNote("Start me now", sparrow.Id).Value.Id;

        // A first click and a second on the same, now open, window: both handed over, the window on screen each time.
        Assert.True(t.Board.OpenWindow(clicked).IsSuccess);
        Assert.True(t.Board.OpenWindow(clicked).IsSuccess);
        // A quiet open (an add box's start) goes the quiet way and never through the activating one.
        Assert.True(t.Board.OpenWindow(quiet, activate: false).IsSuccess);

        var window = t.Board.WindowOf(clicked)!.EnsureHandle();
        Assert.Equal([(window, Maybe<Guid>.From(sparrow.Id)), (window, Maybe<Guid>.From(sparrow.Id))], t.Brought);
        Assert.Equal([true, true], t.BroughtShown);
        Assert.Equal((t.Board.WindowOf(quiet)!.EnsureHandle(), Maybe<Guid>.From(sparrow.Id)), Assert.Single(t.ShownQuietly));
        // The board itself never switches desktops for a task window; the App does, after the move.
        Assert.Empty(t.Harness.Desktops.Switched);
    });

    // Task 26f15d70 sent a link in the task window to the task's workspace first, as in the panel; task ffb4737e keeps it
    // where the window is. Here the window is on no named workspace (the fake desktops do not know it, as an unnamed
    // desktop), and still nothing switches: Petre is looking at the window, so the link opens beside it.
    [Fact]
    public void A_link_in_the_window_opens_where_the_window_is_even_off_any_workspace() => StaThread.Run(() =>
    {
        using var t = Build();
        var sparrow = t.Harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow");
        var id = t.Tasks.AddNote("Services ticket", sparrow.Id).Value.Id;
        Assert.True(t.Tasks.Describe(id, "The [ticket](https://example.com/browse/SHAR-13).").IsSuccess);
        Assert.True(t.Board.OpenWindow(id).IsSuccess);

        var description = Inside(t.Board.WindowOf(id)!).OfType<RichTextBox>().Single(box => Equals(box.Tag, TaskDetailWindow.DescriptionTag));
        var link = Assert.Single(description.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<Hyperlink>()));
        var switchedBefore = t.Harness.Desktops.Switched.Count;
        link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));

        Assert.Equal(switchedBefore, t.Harness.Desktops.Switched.Count);
        Assert.Equal([new Uri("https://example.com/browse/SHAR-13")], t.Opened);
    });

    // Deskbar task ffb4737e: a task window broken out to a workspace of its own (here: on GEPHA, where Petre stands, while
    // the task is Sparrow's) opens its links where the window is, with no switch back to the task's workspace.
    [Fact]
    public void A_link_in_a_window_on_another_workspace_opens_where_the_window_is() => StaThread.Run(() =>
    {
        using var t = Build();
        var sparrow = t.Harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow");
        var gepha = t.Harness.Manager.State.Workspaces.Single(w => w.Name == "GEPHA");
        var id = t.Tasks.AddNote("Services ticket", sparrow.Id).Value.Id;
        Assert.True(t.Tasks.Describe(id, "The [ticket](https://example.com/browse/SHAR-13).").IsSuccess);
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;
        t.Harness.Desktops.Placements[new WindowHandle(window.EnsureHandle())] = gepha.DesktopId!.Value;
        t.Harness.Desktops.CurrentId = gepha.DesktopId!.Value;
        var switchedBefore = t.Harness.Desktops.Switched.Count;

        var description = Inside(window).OfType<RichTextBox>().Single(box => Equals(box.Tag, TaskDetailWindow.DescriptionTag));
        var link = Assert.Single(description.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<Hyperlink>()));
        link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));

        Assert.Equal(switchedBefore, t.Harness.Desktops.Switched.Count);
        Assert.Equal([new Uri("https://example.com/browse/SHAR-13")], t.Opened);
    });

    // A task window pinned to every desktop has no workspace of its own, so its link goes to the task's workspace, as a
    // link in the panel (pinned the same way) does.
    [Fact]
    public void A_link_in_a_pinned_window_opens_in_the_tasks_workspace() => StaThread.Run(() =>
    {
        using var t = Build();
        var sparrow = t.Harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow");
        var gepha = t.Harness.Manager.State.Workspaces.Single(w => w.Name == "GEPHA");
        var id = t.Tasks.AddNote("Services ticket", sparrow.Id).Value.Id;
        Assert.True(t.Tasks.Describe(id, "The [ticket](https://example.com/browse/SHAR-13).").IsSuccess);
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;
        var handle = new WindowHandle(window.EnsureHandle());
        t.Harness.Desktops.Placements[handle] = gepha.DesktopId!.Value;
        t.Harness.Desktops.PinnedWindows.Add(handle);
        t.Harness.Desktops.CurrentId = gepha.DesktopId!.Value;

        var description = Inside(window).OfType<RichTextBox>().Single(box => Equals(box.Tag, TaskDetailWindow.DescriptionTag));
        var link = Assert.Single(description.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<Hyperlink>()));
        link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));

        Assert.Equal(sparrow.DesktopId!.Value, t.Harness.Desktops.Switched.Last());
        Assert.Equal([new Uri("https://example.com/browse/SHAR-13")], t.Opened);
    });

    // Task 3757a3e1: the window's workspace chip offers the move, the compact workspace menu under the chip, and a pick
    // moves the task.
    [Fact]
    public void The_windows_workspace_chip_moves_the_task() => StaThread.Run(() =>
    {
        using var t = Build();
        var sparrow = t.Harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow");
        var id = t.Tasks.AddNote("Services ticket", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;

        var chip = Inside(window).OfType<Button>().Single(b => AutomationProperties.GetName(b) == TaskDetailWindow.PlaceChipName);
        chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var move = Assert.IsAssignableFrom<ContextMenu>(window.MoveMenu);
        Assert.Same(chip, move.PlacementTarget);
        WorkspaceChipMenu.Chips(move).Single(c => AutomationProperties.GetName(c) == "Sparrow").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(sparrow.Id, t.Tasks.Board.Tasks.Single(x => x.Id == id).WorkspaceId.Value);
    });

    // One window per task: asking again brings the same window forward, and an unknown task opens nothing.
    [Fact]
    public void Opening_a_task_again_brings_its_window_forward() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Long brief", Maybe<Guid>.None).Value.Id;

        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var first = t.Board.WindowOf(id);
        Assert.True(t.Board.OpenWindow(id).IsSuccess);

        Assert.Same(first, t.Board.WindowOf(id));
        Assert.Equal(2, t.Brought.Count);
        Assert.Equal(t.Brought[0], t.Brought[1]);
        Assert.True(t.Board.OpenWindow(Guid.NewGuid()).IsFailure);
    });

    // The window follows the task (a comment from a session shows at once, panel closed or not) and closes when the task
    // is deleted; the board lets go of it.
    [Fact]
    public void The_window_follows_its_task_and_closes_when_it_is_deleted() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Long brief", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;

        Assert.True(t.Tasks.Comment(id, Maybe<string>.None, "A new finding", wakes: false).IsSuccess);
        Assert.Equal(1, CommentsShown(window));

        Assert.True(t.Tasks.Delete(id).IsSuccess);
        Assert.False(window.IsVisible);
        Assert.False(t.Board.HasWindow(id));
    });

    // Task 36e8f75c (Petre: "strikethrough for done tasks"): the header said "Closed" beside a title that read like an open
    // one. A closed task's title is struck through in its window, and an open one's is not; reopening takes the strike off.
    [Fact]
    public void A_closed_tasks_window_strikes_its_title_through() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Confirm symptoms still present", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;
        Assert.Null(window.TitleText.TextDecorations);

        Assert.True(t.Tasks.Close(id).IsSuccess);
        Assert.Equal(TextDecorations.Strikethrough, window.TitleText.TextDecorations);

        Assert.True(t.Tasks.Reopen(id).IsSuccess);
        Assert.Null(window.TitleText.TextDecorations);
    });

    // Edit in the window (Petre's pick): the title and the description saved together through the panel's own Edit.
    [Fact]
    public void Editing_in_the_window_saves_the_title_and_description() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Short title", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;

        window.BeginEdit();
        Assert.True(window.IsEditing);
        window.TitleBox.Text = "A better title";
        window.DescriptionBox.Text = "A long brief.\n\n1. first\n2. second";
        Assert.True(window.SaveEdit());

        var task = t.Tasks.Board.Tasks.Single(x => x.Id == id);
        Assert.Equal("A better title", task.Title);
        Assert.Equal("A long brief.\n\n1. first\n2. second", task.Description);
        Assert.False(window.IsEditing);
    });

    // Esc in the editor keeps nothing.
    [Fact]
    public void Escape_in_the_editor_keeps_nothing() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Keep me", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;

        Assert.True(window.Press(System.Windows.Input.Key.F2, System.Windows.Input.ModifierKeys.None));
        window.TitleBox.Text = "Changed";
        Assert.True(window.Press(System.Windows.Input.Key.Escape, System.Windows.Input.ModifierKeys.None));

        Assert.False(window.IsEditing);
        Assert.Equal("Keep me", t.Tasks.Board.Tasks.Single(x => x.Id == id).Title);
    });

    static System.Windows.Media.Imaging.BitmapSource Picture(int width)
    {
        var pixels = Enumerable.Repeat((byte)0x80, width * 30 * 4).ToArray();
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(width, 30, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    static IEnumerable<Button> WaitingPictures(object scope) =>
        Inside(scope).OfType<Button>().Where(b => Equals(b.Tag, TaskImageRow.WaitingTag));

    // Task f8325b75: the task's own window draws its waiting pictures itself, so a click on one opens it large there too:
    // a picture with no file by its bytes (the comment box's and the editor's new ones), a kept one in the editor by its
    // path. The x only removes, and the comment draft and the open editor are as they were.
    [Fact]
    public void A_click_on_a_waiting_picture_opens_it_and_keeps_the_box() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Long brief", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;
        window.CommentDraft = "half a thought";
        Assert.True(window.PasteIntoComment(new DataObject(DataFormats.Bitmap, Picture(40))));
        Assert.True(window.PasteIntoComment(new DataObject(DataFormats.Bitmap, Picture(50))));
        var comment = WaitingPictures(window.CommentPictures).ToList();
        Assert.Equal(2, comment.Count);
        Assert.False(comment[0].Focusable);

        Click(comment[1]);

        var second = Assert.Single(t.OpenedPending);
        Assert.Equal(50, System.Windows.Media.Imaging.BitmapFrame.Create(new MemoryStream(second)).PixelWidth);
        Assert.Equal("half a thought", window.CommentDraft);
        Assert.Equal(2, WaitingPictures(window.CommentPictures).Count());

        var cross = Inside(window.CommentPictures).OfType<Button>().First(b => AutomationProperties.GetName(b) == "Remove picture");
        Click(cross);
        Assert.Single(WaitingPictures(window.CommentPictures));
        Assert.Single(t.OpenedPending);

        window.BeginEdit();
        Assert.True(window.PasteIntoDescription(new DataObject(DataFormats.Bitmap, Picture(60))));
        Click(WaitingPictures(window.EditorPictures).Single());
        Assert.Equal(2, t.OpenedPending.Count);
        Assert.True(window.IsEditing);
        Assert.Empty(t.OpenedPaths);
    });

    // A kept picture in the task window's editor is a file already: its click opens it by its path.
    [Fact]
    public void A_click_on_a_kept_picture_in_the_editor_opens_it_by_its_path() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Long brief", Maybe<Guid>.None).Value.Id;
        var scratch = Path.Combine(Path.GetTempPath(), "deskbar-task-window-tests");
        try
        {
            var kept = TaskImageFiles.Save(scratch, id, [TaskImageFiles.FromBitmap(Picture(40)).Value], Start).Value.Single();
            Assert.True(t.Tasks.Describe(id, TaskImages.Join("The plan", [kept])).IsSuccess);
            Assert.True(t.Board.OpenWindow(id).IsSuccess);
            var window = t.Board.WindowOf(id)!;

            window.BeginEdit();
            Click(WaitingPictures(window.EditorPictures).Single());

            Assert.Equal([TaskImages.Resolve(kept, scratch).Value], t.OpenedPaths);
            Assert.Empty(t.OpenedPending);
            Assert.True(window.IsEditing);
        }
        finally { Directory.Delete(Path.Combine(scratch, TaskImages.Folder, id.ToString()), true); }
    });

    // The comment box posts as Petre and empties; Ctrl+Enter is the key, a plain Enter is a new line.
    [Fact]
    public void The_comment_box_posts_and_empties() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Long brief", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;

        window.CommentDraft = "Looks right to me";
        Assert.True(window.Post());

        var comment = Assert.Single(t.Tasks.Board.Tasks.Single(x => x.Id == id).Comments);
        Assert.Equal("Looks right to me", comment.Markdown);
        Assert.True(comment.SessionId.HasNoValue);
        Assert.Equal("", window.CommentDraft);
        Assert.Equal(1, CommentsShown(window));
    });

    // The one shared place (Petre: "remember size and position") is saved when a task window closes, and the next task
    // window opens there.
    [Fact]
    public void A_closed_window_saves_the_place_the_next_one_opens_at() => StaThread.Run(() =>
    {
        using var t = Build();
        var first = t.Tasks.AddNote("First", Maybe<Guid>.None).Value.Id;
        var second = t.Tasks.AddNote("Second", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Board.OpenWindow(first).IsSuccess);
        var window = t.Board.WindowOf(first)!;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = 140;
        window.Top = 120;
        window.Width = 700;
        window.Height = 500;
        window.Close();

        var saved = t.Harness.Manager.State.TaskWindow;
        Assert.NotNull(saved);
        Assert.False(t.Board.HasWindow(first));

        Assert.True(t.Board.OpenWindow(second).IsSuccess);
        var next = t.Board.WindowOf(second)!;
        var hwnd = next.EnsureHandle();
        var placement = new Monitoring.NativeMethods.WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<Monitoring.NativeMethods.WINDOWPLACEMENT>() };
        Assert.True(Monitoring.NativeMethods.GetWindowPlacement(hwnd, ref placement));
        Assert.Equal(saved.Left, placement.rcNormalPosition.Left);
        Assert.Equal(saved.Top, placement.rcNormalPosition.Top);
        Assert.Equal(saved.Right - saved.Left, placement.rcNormalPosition.Right - placement.rcNormalPosition.Left);
    });

    // A subtask in the side column opens in a window of its own.
    [Fact]
    public void A_subtask_opens_in_its_own_window() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.AddNote("Parent", Maybe<Guid>.None).Value.Id;
        var child = t.Tasks.AddNote("Child", Maybe<Guid>.None, parent: parent).Value.Id;
        Assert.True(t.Board.OpenWindow(parent).IsSuccess);
        var window = t.Board.WindowOf(parent)!;

        var entry = Inside(window).OfType<Button>().First(b => AutomationProperties.GetName(b) == "Child");
        entry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.True(t.Board.HasWindow(child));
        Assert.NotSame(window, t.Board.WindowOf(child));
    });

    // Task 54b39c4c (Petre: "subtask should show its parent and have a way to open the parent easily"): a subtask's side
    // column has a Parent section, a button that opens the parent in a window of its own. A task with no parent has none.
    [Fact]
    public void A_subtasks_parent_opens_in_its_own_window() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.AddNote("Parent", Maybe<Guid>.None).Value.Id;
        var child = t.Tasks.AddNote("Child", Maybe<Guid>.None, parent: parent).Value.Id;
        Assert.True(t.Board.OpenWindow(child).IsSuccess);
        var window = t.Board.WindowOf(child)!;

        var entry = Inside(window).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Parent Parent");
        entry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.True(t.Board.HasWindow(parent));
        Assert.NotSame(window, t.Board.WindowOf(parent));
        Assert.DoesNotContain(Inside(t.Board.WindowOf(parent)!).OfType<Button>(),
            b => AutomationProperties.GetName(b)?.StartsWith("Parent ") == true);
    });

    // Recurring tasks (task 0b78269e, Task 8): the window's "⋯" menu carries the same Repeat submenu as the panel's.
    [Fact]
    public void The_window_menu_has_Repeat_too() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Weekly look", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Board.OpenWindow(id).IsSuccess);
        var window = t.Board.WindowOf(id)!;

        var menu = window.OpenMenu();
        var heads = menu.Items.OfType<MenuItem>().ToDictionary(i => (i.Header as TextBlock)?.Text ?? "", i => i);
        menu.IsOpen = false;

        Assert.Equal([.. TaskRepeats.MenuChoices.Select(c => c.Label), "Custom…"],
            heads["Repeat"].Items.OfType<MenuItem>().Select(i => ((TextBlock)i.Header).Text));
    });

    // "Open in window" sits right after Edit on the panel's line menu.
    [Fact]
    public void The_panels_line_menu_offers_open_in_window() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Long brief", Maybe<Guid>.None).Value.Id;
        t.Board.Show();

        var menu = t.Panel.OpenMenuFor(id);
        var headers = menu.Items.OfType<MenuItem>().Select(i => (i.Header as TextBlock)?.Text ?? i.Header?.ToString()).ToArray();
        menu.IsOpen = false;

        Assert.Equal("Edit", headers[0]);
        Assert.Equal(TasksWindow.OpenInWindowText, headers[1]);
    });
}
