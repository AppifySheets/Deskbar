using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// The project assistants in windows of their own (Deskbar task 1aae707f, TasksBoard.Assistants.cs): undocked from the
// docked panel, several at once, each reaching its own assistant, remembered, docked again.
public partial class TasksBoardTests
{
    static TasksWindow NewUndocked() =>
#pragma warning disable WPF0001 // ThemeMode is experimental: the app runs under ThemeMode="System", so the tests do too
        new()
        {
            ManagerOnly = true, Undocked = true, ThemeMode = ThemeMode.System, Quiet = true,
            ClickClock = () => ClickStart, Now = () => Start.AddHours(1), StateDir = System.IO.Path.GetTempPath(), OpenImage = _ => { },
        };
#pragma warning restore WPF0001

    // Two projects' assistants, and what each was asked. Open is App.OpenAssistant's choice between window and dock.
    sealed class AssistantsFake
    {
        public readonly Guid Iam = Guid.NewGuid();
        public readonly Guid Gepha = Guid.NewGuid();
        public readonly List<(Guid Project, string Text)> Sent = [];
        public readonly List<Guid> Gone = [];
        public Maybe<Guid> Shown;
        public Func<Guid, ManagerRecord?> Records = _ => null;

        public AssistantSeams Seams => new()
        {
            Shown = () => Shown,
            Show = project => Shown = project,
            Name = project => Gone.Contains(project) ? null : project == Iam ? "iam.ge assistant" : project == Gepha ? "Gepha assistant" : null,
            Record = project => Records(project),
            Pending = _ => [],
            Chat = _ => ChatSource.Nothing,
            Send = (project, text, _) =>
            {
                Sent.Add((project, text));
                return Result.Success();
            },
            Terminal = _ => Result.Success(),
            Compact = _ => Result.Success(),
            Clear = _ => Result.Success(),
            Inspect = _ => Result.Success(),
            Run = (_, _) => Result.Success(),
            Seen = _ => { },
        };

        public void Open(Board t, Guid project)
        {
            if (t.Controller.ShowUndocked(project)) return;
            Shown = project;
            t.Controller.ShowManager();
        }
    }

    static Board BuildWithAssistants(AssistantsFake fake) =>
        Build(sendToManager: (text, task) => fake.Seams.Send(fake.Shown.Value, text, task), openManager: () => Result.Success(), assistants: fake.Seams);

    static void PumpClose(Board t) => t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

    [Fact]
    public void Undock_moves_the_assistant_to_its_own_ordinary_window_and_frees_the_dock_for_another() => StaThread.Run(() =>
    {
        var fake = new AssistantsFake();
        using var t = BuildWithAssistants(fake);
        using var d = DockManager(t);
        fake.Open(t, fake.Iam);

        Click(DockButton(d, TasksWindow.UndockManagerText));

        var iam = t.Controller.AssistantWindowOf(fake.Iam)!;
        Assert.True(iam.IsVisible);
        Assert.Equal("iam.ge assistant", iam.Title);
        Assert.True(iam.ShowInTaskbar);
        Assert.False(iam.Topmost);
        Assert.False(TasksBoard.KeptFromTiling(iam.EnsureHandle()));
        Assert.False(t.Controller.ManagerDockOpen);

        fake.Open(t, fake.Gepha);
        Assert.True(t.Controller.ManagerDockOpen);
        Assert.True(t.Controller.UndockAssistant().IsSuccess);

        // Both on screen at once, each sending to its own assistant.
        var gepha = t.Controller.AssistantWindowOf(fake.Gepha)!;
        Assert.True(iam.IsVisible && gepha.IsVisible);
        Assert.True(iam.TypeComment(ManagerSession.PageId, "to iam", Key.Enter));
        Assert.True(gepha.TypeComment(ManagerSession.PageId, "to gepha", Key.Enter));
        Assert.Equal([(fake.Iam, "to iam"), (fake.Gepha, "to gepha")], fake.Sent);
        t.Controller.Shutdown();
    });

    [Fact]
    public void An_undocked_assistant_closed_by_hand_opens_in_its_window_again_with_its_draft() => StaThread.Run(() =>
    {
        var fake = new AssistantsFake();
        using var t = BuildWithAssistants(fake);
        using var d = DockManager(t);
        fake.Open(t, fake.Iam);
        d.Window.ManagerBox!.Text = "half a thought";
        Assert.True(t.Controller.UndockAssistant().IsSuccess);
        Assert.Equal("half a thought", t.Controller.AssistantWindowOf(fake.Iam)!.ManagerBox!.Text);

        t.Controller.AssistantWindowOf(fake.Iam)!.Close();
        Assert.Null(t.Controller.AssistantWindowOf(fake.Iam));
        var closed = t.Harness.Manager.State.AssistantWindows.Single();
        Assert.False(closed.Open);
        Assert.NotNull(closed.Place);

        fake.Open(t, fake.Iam);
        var again = t.Controller.AssistantWindowOf(fake.Iam)!;
        Assert.Equal("half a thought", again.ManagerBox!.Text);
        Assert.Equal(closed.Place, again.Place()!.Value.Place);
        Assert.False(t.Controller.ManagerDockOpen);
        t.Controller.Shutdown();
    });

    [Fact]
    public void Dock_puts_the_assistant_and_its_draft_back_in_the_panel() => StaThread.Run(() =>
    {
        var fake = new AssistantsFake();
        using var t = BuildWithAssistants(fake);
        using var d = DockManager(t);
        fake.Open(t, fake.Iam);
        Assert.True(t.Controller.UndockAssistant().IsSuccess);
        fake.Open(t, fake.Gepha);
        d.Window.ManagerBox!.Text = "for gepha";
        var window = t.Controller.AssistantWindowOf(fake.Iam)!;
        window.ManagerBox!.Text = "for iam";

        Click(ButtonNamed(window.InboxPageContent!, TasksWindow.DockManagerText));
        PumpClose(t);

        Assert.False(window.IsVisible);
        Assert.Null(t.Controller.AssistantWindowOf(fake.Iam));
        Assert.Empty(t.Harness.Manager.State.AssistantWindows);
        Assert.True(t.Controller.ManagerDockOpen);
        Assert.Equal(fake.Iam, fake.Shown.Value);
        Assert.Equal("for iam", d.Window.ManagerBox!.Text);
        // The words for the other assistant wait for it, never in this one's box.
        fake.Open(t, fake.Gepha);
        Assert.Equal("for gepha", d.Window.ManagerBox!.Text);
        t.Controller.Shutdown();
    });

    [Fact]
    public void Undocked_windows_open_at_shutdown_come_back_at_the_next_start_and_Esc_leaves_them_open() => StaThread.Run(() =>
    {
        var fake = new AssistantsFake();
        // Between two limits: Windows caps a window at about the screen's size (CI's is 768 high), and the window's own
        // minimum height, 360 DIP, is 540 at 150% scaling.
        var place = new TaskWindowState(120, 140, 820, 840, Maximized: false);
        using var t = BuildWithAssistants(fake);
        using var d = DockManager(t);
        Assert.True(t.Harness.Manager.SaveAssistantWindows(
        [
            new AssistantWindow(fake.Iam, place, null, Minimized: false, Open: true),
            new AssistantWindow(fake.Gepha, place, null, Minimized: false, Open: false),
            new AssistantWindow(Guid.NewGuid(), place, null, Minimized: false, Open: true),
        ]).IsSuccess);

        Assert.Equal(1, t.Controller.RestoreAssistantWindows());

        var iam = t.Controller.AssistantWindowOf(fake.Iam)!;
        Assert.Equal(place, iam.Place()!.Value.Place);
        Assert.Null(t.Controller.AssistantWindowOf(fake.Gepha));
        iam.Press(Key.Escape, ModifierKeys.None);
        Assert.True(iam.IsVisible);

        t.Controller.Shutdown();
        Assert.True(t.Harness.Manager.State.AssistantWindows.Single(w => w.Project == fake.Iam).Open);
        Assert.False(iam.IsVisible);
    });

    // Review of the task: a message to an undocked assistant changes only its record's messages, and its window must draw it
    // whichever assistant the dock shows.
    [Fact]
    public void A_message_to_an_undocked_assistant_is_drawn_in_its_window() => StaThread.Run(() =>
    {
        var fake = new AssistantsFake();
        using var t = BuildWithAssistants(fake);
        using var d = DockManager(t);
        fake.Records = project => t.Harness.Manager.State.Assistants?.GetValueOrDefault(project);
        var record = new ManagerRecord("5a1e0c2b-1111-4222-8333-944455556666", DateOnly.FromDateTime(Start.Date));
        t.Harness.Manager.SetAssistant(fake.Iam, record);
        Assert.True(t.Controller.UndockAssistant(fake.Iam).IsSuccess);
        var window = t.Controller.AssistantWindowOf(fake.Iam)!;

        t.Harness.Manager.SetAssistant(fake.Iam, ManagerSession.WithMessage(record, new ManagerMessage(Guid.NewGuid(), Start.AddHours(1), "is it deployed?")));
        PumpClose(t);

        Assert.Contains(Inside(window.InboxPageContent!).OfType<RichTextBox>(), box =>
            new System.Windows.Documents.TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text.Contains("is it deployed?"));
        t.Controller.Shutdown();
    });

    // Review of the task: a voice note cannot be put away or moved, so the dock keeps its assistant and an undocked window
    // stays open until the note is dealt with.
    [Fact]
    public void A_voice_note_keeps_its_page_where_it_is() => StaThread.Run(() =>
    {
        var fake = new AssistantsFake();
        using var t = BuildWithAssistants(fake);
        using var d = DockManager(t);
        fake.Open(t, fake.Iam);
        Assert.True(t.Controller.UndockAssistant().IsSuccess);
        fake.Open(t, fake.Gepha);
        d.Window.CommentVoice(ManagerSession.PageId)!.WritingForTests();

        Assert.Equal(TasksBoard.VoiceNoteWaits, t.Controller.UndockAssistant().Error);
        Assert.Equal(TasksBoard.DockVoiceNoteWaits, t.Controller.DockAssistant(fake.Iam).Error);

        var iam = t.Controller.AssistantWindowOf(fake.Iam)!;
        iam.CommentVoice(ManagerSession.PageId)!.WritingForTests();
        iam.Close();
        Assert.True(iam.IsVisible);
        Assert.Equal(TasksBoard.VoiceNoteStops, iam.Problem);
        t.Controller.Shutdown();
    });

    [Fact]
    public void A_removed_project_closes_its_window_and_nothing_undocks_without_an_assistant() => StaThread.Run(() =>
    {
        var fake = new AssistantsFake();
        using var t = BuildWithAssistants(fake);
        using var d = DockManager(t);
        Assert.Equal(TasksBoard.NoAssistantToUndock, t.Controller.UndockAssistant().Error);
        Assert.True(t.Controller.DockAssistant().IsFailure);
        Assert.True(t.Controller.UndockAssistant(fake.Iam).IsSuccess);

        fake.Gone.Add(fake.Iam);
        t.Controller.KeepAssistantWindows(new HashSet<Guid> { fake.Gepha });

        Assert.Null(t.Controller.AssistantWindowOf(fake.Iam));
        t.Controller.Shutdown();
    });
}
