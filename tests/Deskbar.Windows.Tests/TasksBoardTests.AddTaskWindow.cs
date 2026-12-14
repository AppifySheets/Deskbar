using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.App.Voice;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// THE NEW-TASK WINDOW (AddTaskWindow, TasksBoard.OpenAddTask): "+ New" in the Inbox, "+ Add" in the List and Shift+N open
// it in place of the panel's old add box. A real window, so run these on the hidden desktop (scripts/test-hidden.ps1);
// the panel's Quiet makes it open off every screen and never activate. The add goes through the panel's own AddNote and
// AddNoteAndStartClaude, so what the board does with a task just added (picked, glowing, Claude started in the background)
// is tested here through the window, as it used to be through the add box.
public partial class TasksBoardTests
{
    // "+ Add" in the List: the window, which the board keeps while it is open.
    static AddTaskWindow OpenNewTask(Board t)
    {
        Click(ButtonNamed(t.Window, "Add"));
        return Assert.IsType<AddTaskWindow>(t.Controller.AddTaskWindowShown);
    }

    // The open window's title typed, then "Add as a note".
    static void AddInOpenWindow(Board t, string title)
    {
        var window = Assert.IsType<AddTaskWindow>(t.Controller.AddTaskWindowShown);
        window.TitleBox.Text = title;
        Click(ButtonNamed(window, AddTaskWindow.AddAsNoteText));
        Assert.Null(t.Controller.AddTaskWindowShown);
    }

    // "+ New" (Inbox), "+ Add" (List) and Shift+N all open the one window; a second open brings the same one forward. It
    // opens with the keyboard's place in the title and, with the panel's defaults, on the workspace in front, no flags.
    [Fact]
    public void New_Add_and_Shift_N_open_the_one_new_task_window() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();

        var window = OpenNewTask(t);
        Assert.True(window.IsVisible);
        Assert.Equal("New task", window.Title);
        Assert.Same(window.TitleBox, FocusManager.GetFocusedElement(window));
        Assert.Equal(t.Gepha, window.Target!.Workspace.Value);
        Assert.Equal(Quadrant.IV, window.QuadrantChosen);

        Click(ButtonNamed(t.Window, "Add"));
        Assert.Same(window, t.Controller.AddTaskWindowShown);
        Assert.True(t.Window.Press(Key.N, ModifierKeys.Shift));
        Assert.Same(window, t.Controller.AddTaskWindowShown);

        window.Close();
        Assert.Null(t.Controller.AddTaskWindowShown);
        Assert.True(t.Window.Press(Key.N, ModifierKeys.Shift));
        Assert.NotNull(t.Controller.AddTaskWindowShown);

        // The Inbox's "+ New" too.
        using var inbox = Build();
        inbox.Controller.Show();
        ChooseInbox(inbox);
        Click(ButtonNamed(inbox.Window.InboxHeaderShown!, "New"));
        Assert.NotNull(inbox.Controller.AddTaskWindowShown);
    });

    // Shift+N is a capital N while a box has the keyboard: nothing opens.
    [Fact]
    public void Shift_N_in_a_box_is_typed_not_taken() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.All);
        selection.Select(k.Asking);
        PressKey(t, Key.Enter);
        t.Window.OpenPageBox!.Focus();

        Assert.False(PressKey(t, Key.N, ModifierKeys.Shift));
        Assert.Null(t.Controller.AddTaskWindowShown);
    });

    // Nothing to add, nothing added: no title and no picture leaves both add buttons off, and Shift+Enter adds nothing. A
    // description alone does not make a title (there was no rule for that), so it still adds nothing, and the problem line
    // says what is missing.
    [Fact]
    public void An_empty_title_without_pictures_cannot_add() => StaThread.Run(() =>
    {
        using var t = Build(startClaude: _ => { });
        t.Controller.Show();
        var window = OpenNewTask(t);

        Assert.False(window.CanAdd);
        Assert.False(ButtonNamed(window, AddTaskWindow.AddAsNoteText).IsEnabled);
        Assert.False(ButtonNamed(window, AddTaskWindow.AddAndStartClaudeText).IsEnabled);
        window.DescriptionBox.Text = "only a description";
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        Assert.False(window.Add(startClaude: false));
        Assert.Empty(t.Tasks.Board.Tasks);
        Assert.Equal("Write a title first.", window.Problem);

        window.TitleBox.Text = "Call the bank";
        Assert.Null(window.Problem);
        Assert.True(ButtonNamed(window, AddTaskWindow.AddAsNoteText).IsEnabled);
        Assert.True(ButtonNamed(window, AddTaskWindow.AddAndStartClaudeText).IsEnabled);
    });

    // Add as a note (the button): the task has the title, the description's text, then the pictures saved under its own
    // id, the flags the toggles say (topping that quadrant) and the workspace the chip says. The window closes.
    [Fact]
    public void Add_as_a_note_makes_the_task_from_every_field() => StaThread.Run(() =>
    {
        var root = ScratchRoot();
        try
        {
            using var t = Build(stateDir: root);
            t.Tasks.AddNote("already there", t.Sparrow, Quadrant.I);
            t.Controller.Show();
            var window = OpenNewTask(t);

            window.TitleBox.Text = "Bar looks wrong";
            window.DescriptionBox.Text = "see the gap on the left\n\n- second screen only";
            Assert.True(window.PastePictures(BitmapData()));
            Assert.Single(RemoveButtons(window));
            Click(ButtonNamed(window, AddTaskWindow.ImportantText));
            Click(ButtonNamed(window, AddTaskWindow.UrgentText));
            Assert.Equal("on", AutomationProperties.GetItemStatus(ButtonNamed(window, AddTaskWindow.ImportantText)));
            Assert.StartsWith("✓", Inside(ButtonNamed(window, AddTaskWindow.ImportantText)).OfType<TextBlock>().Single().Text);
            Click(ButtonNamed(window, AddTaskWindow.WorkspaceChipText));
            Click(WorkspaceChipMenu.Chips(window.PlaceMenu!).First(c => AutomationProperties.GetName(c) == "Sparrow"));
            // The chip is the name (trimmed when long) and its arrow, which is docked right and so comes first in the panel.
            Assert.Equal(["▾", "Sparrow"], Inside(ButtonNamed(window, AddTaskWindow.WorkspaceChipText)).OfType<TextBlock>().Select(x => x.Text));

            Click(ButtonNamed(window, AddTaskWindow.AddAsNoteText));

            var task = t.Tasks.Board.Tasks.Single(x => x.Title == "Bar looks wrong");
            Assert.Equal(t.Sparrow, task.WorkspaceId.Value);
            Assert.Equal((true, true), (task.Important, task.Urgent));
            Assert.Equal(task.Id, t.Tasks.Board.Group(Quadrant.I)[0].Id);
            var parts = TaskImages.Split(task.Description);
            Assert.Equal("see the gap on the left\n\n- second screen only", parts.Text);
            var picture = Assert.Single(parts.Images);
            Assert.StartsWith($"task-images/{task.Id}/", picture);
            Assert.True(File.Exists(TaskImages.Resolve(picture, root).Value));
            Assert.Null(t.Controller.AddTaskWindowShown);
        }
        finally { Directory.Delete(root, true); }
    });

    // A plain note has no description; pictures alone are a task called "Picture", as the add box made it (Petre: "also
    // let me add just the image without a title too"); "Add picture…" takes a file as a drop of it does.
    [Fact]
    public void A_title_alone_has_no_description_and_a_picture_alone_is_called_picture() => StaThread.Run(() =>
    {
        var root = ScratchRoot();
        try
        {
            using var t = Build(stateDir: root);
            t.Controller.Show();
            OpenNewTask(t);
            AddInOpenWindow(t, "Call the bank");
            Assert.Equal("", t.Tasks.Board.Tasks.Single(x => x.Title == "Call the bank").Description);

            var window = OpenNewTask(t);
            var file = Path.Combine(root, "shot.png");
            File.WriteAllBytes(file, TaskImageFiles.FromBitmap(Picture()).Value.Bytes);
            window.PickPictureFiles = () => [file];
            Assert.False(window.PastePictures(new DataObject(DataFormats.UnicodeText, "just words")));
            Click(ButtonNamed(window, AddTaskWindow.AddPictureText));
            Assert.Single(window.WaitingPictures);
            Assert.True(window.CanAdd);
            Click(ButtonNamed(window, AddTaskWindow.AddAsNoteText));

            var task = t.Tasks.Board.Tasks.Single(x => x.Title == "Picture");
            Assert.Single(TaskImages.Split(task.Description).Images);
        }
        finally { Directory.Delete(root, true); }
    });

    // Esc (or the ×) keeps what was written for the next open, flags and workspace with it; nothing is written to disk.
    // Discard drops it, and so does an add.
    [Fact]
    public void A_draft_survives_Esc_and_goes_with_Discard_or_an_add() => StaThread.Run(() =>
    {
        var root = ScratchRoot();
        try
        {
            using var t = Build(stateDir: root);
            t.Controller.Show();
            var window = OpenNewTask(t);
            window.TitleBox.Text = "Plan the release";
            window.DescriptionBox.Text = "three steps";
            window.PastePictures(BitmapData());
            Click(ButtonNamed(window, AddTaskWindow.UrgentText));

            Assert.True(window.Press(Key.Escape, ModifierKeys.None));
            Assert.Null(t.Controller.AddTaskWindowShown);
            Assert.Empty(t.Tasks.Board.Tasks);
            Assert.False(Directory.Exists(Path.Combine(root, "task-images")));

            window = OpenNewTask(t);
            Assert.Equal("Plan the release", window.TitleBox.Text);
            Assert.Equal("three steps", window.DescriptionBox.Text);
            Assert.Single(window.WaitingPictures);
            Assert.Equal(Quadrant.III, window.QuadrantChosen);

            Click(ButtonNamed(window, AddTaskWindow.DiscardText));
            window = OpenNewTask(t);
            Assert.Equal("", window.TitleBox.Text);
            Assert.Empty(window.WaitingPictures);
            Assert.Equal(Quadrant.IV, window.QuadrantChosen);

            window.TitleBox.Text = "Plan the release";
            window.Close();
            AddInOpenWindowAfterOpen(t);
            window = OpenNewTask(t);
            Assert.Equal("", window.TitleBox.Text);
        }
        finally { Directory.Delete(root, true); }

        // The draft reopened, added as it is.
        static void AddInOpenWindowAfterOpen(Board t)
        {
            var reopened = OpenNewTask(t);
            Assert.Equal("Plan the release", reopened.TitleBox.Text);
            Click(ButtonNamed(reopened, AddTaskWindow.AddAsNoteText));
            Assert.Single(t.Tasks.Board.Tasks);
        }
    });

    // Enter in the title moves on to the description, and the Preview side of the Write | Preview switch draws the markdown.
    [Fact]
    public void Enter_in_the_title_moves_to_the_description() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.TitleBox.Text = "Fix the strip";

        Assert.True(window.Press(Key.Enter, ModifierKeys.None));
        Assert.Same(window.DescriptionBox, FocusManager.GetFocusedElement(window));
        Assert.Empty(t.Tasks.Board.Tasks);

        // A held Enter's repeats are used up and type nothing in the description.
        Assert.True(window.Press(Key.Enter, ModifierKeys.None, repeat: true));
        Assert.True(window.Press(Key.Enter, ModifierKeys.None, repeat: true));
        Assert.Empty(t.Tasks.Board.Tasks);
        Assert.NotNull(t.Controller.AddTaskWindowShown);

        window.DescriptionBox.Text = "## Steps\n- one";
        Click(ButtonNamed(window, AddTaskWindow.PreviewText));
        Assert.True(window.Previewing);
        Click(ButtonNamed(window, AddTaskWindow.WriteText));
        Assert.False(window.Previewing);
    });

    // Task ee75f046, option 3 of the mockup: a task added from the panel is picked (in both views, one selection), its line
    // glows, and a search that would hide it is cleared so the line is there to see.
    [Fact]
    public void A_note_added_from_the_window_is_selected_and_glows() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        var earlier = t.Tasks.AddNote("Pay rent", t.Gepha).Value.Id;
        t.Controller.Show();
        t.Controller.Pick(earlier);
        t.Controller.Search("rent");

        OpenNewTask(t);
        AddInOpenWindow(t, "Call the bank");

        var added = t.Tasks.Board.Tasks.Single(x => x.Title == "Call the bank").Id;
        Assert.True(selection.IsSelected(added));
        Assert.Contains(added, t.Window.Keys);
        Assert.True(t.Window.IsSelected(added));
        Assert.False(t.Window.IsSelected(earlier));
        Assert.True(t.Window.IsGlowing(added), "the new line glows, animations on or off");
    });

    // Petre: "actually use the box which is active when adding through the matrix". Opened from the Matrix the window
    // starts with the active cell's flags (quadrant II at first, then the cell last pressed in), and the task lands there.
    [Fact]
    public void From_the_matrix_the_window_starts_with_the_active_cells_flags() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Tasks.AddNote("urgent one", t.Gepha, Quadrant.III);
        Assert.True(t.Harness.Manager.SetTasksMatrix(true).IsSuccess);
        t.Controller.Show();

        Assert.Equal(Quadrant.II, OpenNewTask(t).QuadrantChosen);
        t.Controller.AddTaskWindowShown!.Discard();

        t.Window.PressInCell(Quadrant.III);
        Assert.Equal(Quadrant.III, t.Window.HighlightedCell);
        var window = OpenNewTask(t);
        Assert.Equal("on", AutomationProperties.GetItemStatus(ButtonNamed(window, AddTaskWindow.UrgentText)));
        Assert.Equal("off", AutomationProperties.GetItemStatus(ButtonNamed(window, AddTaskWindow.ImportantText)));
        AddInOpenWindow(t, "next urgent");
        Assert.Equal(t.Tasks.Board.Tasks.Single(x => x.Title == "next urgent").Id, t.Tasks.Board.Group(Quadrant.III)[0].Id);
    });

    // Task 3c40dec9 / 7b17a573: "Add and start Claude" adds the task and hands it to the background start once the click is
    // over, leaving the selection where it was. Without a way to start Claude the button is not there.
    [Fact]
    public void Add_and_start_Claude_starts_in_the_background_and_leaves_the_selection() => StaThread.Run(() =>
    {
        var clicked = new List<Guid>();
        var background = new List<Guid>();
        var selection = new TaskSelection();
        using var t = Build(selection: selection, startClaude: clicked.Add, startClaudeInBackground: background.Add);
        var picked = t.Tasks.AddNote("The thread I am reading", t.Gepha).Value.Id;
        t.Controller.Show();
        selection.Select(picked);

        var window = OpenNewTask(t);
        window.TitleBox.Text = "Fix the build";
        Click(ButtonNamed(window, AddTaskWindow.AddAndStartClaudeText));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        var task = t.Tasks.Board.Tasks.Single(x => x.Title == "Fix the build");
        Assert.Equal([task.Id], background);
        Assert.Empty(clicked);
        Assert.Equal(picked, selection.Current.Value);
        Assert.Null(t.Controller.AddTaskWindowShown);

        using var plain = Build();
        plain.Controller.Show();
        Assert.False(HasButtonNamed(OpenNewTask(plain), AddTaskWindow.AddAndStartClaudeText));
    });

    // Deskbar task 9f8b98d0: with a server paired, "On this PC" sits beside "Add and start Claude"; ticked, the new task is
    // pinned to this PC (StartOn "here") before its start runs, so placement keeps it here. Unticked, no pin. With no
    // server paired the box is not there, since every start is this PC's anyway.
    [Fact]
    public void On_this_PC_pins_the_new_task_here_before_it_starts() => StaThread.Run(() =>
    {
        var started = new List<(Guid Id, string Pin)>();
        Board? board = null;
        using var t = Build(startClaude: id => started.Add((id, board!.Tasks.Board.Tasks.Single(x => x.Id == id).StartOn.GetValueOrDefault(""))),
            pairedServers: TwoServers);
        board = t;
        t.Controller.Show();

        var window = OpenNewTask(t);
        window.TitleBox.Text = "Needs the local database";
        var box = Inside(window).OfType<CheckBox>().Single(b => AutomationProperties.GetName(b) == AddTaskWindow.OnThisPcText);
        Assert.False(box.IsChecked);
        box.IsChecked = true;
        box.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Click(ButtonNamed(window, AddTaskWindow.AddAndStartClaudeText));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        var pinned = t.Tasks.Board.Tasks.Single(x => x.Title == "Needs the local database");
        Assert.Equal([(pinned.Id, "here")], started);

        var plainWindow = OpenNewTask(t);
        plainWindow.TitleBox.Text = "Anywhere is fine";
        Click(ButtonNamed(plainWindow, AddTaskWindow.AddAndStartClaudeText));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var free = t.Tasks.Board.Tasks.Single(x => x.Title == "Anywhere is fine");
        Assert.Equal((free.Id, ""), started[1]);

        using var alone = Build(startClaude: _ => { }, pairedServers: () => []);
        alone.Controller.Show();
        Assert.DoesNotContain(Inside(OpenNewTask(alone)).OfType<CheckBox>(), b => AutomationProperties.GetName(b) == AddTaskWindow.OnThisPcText);
    });

    // Shift+Enter adds and starts Claude where the panel can start it, from the title, from the description and with the
    // Preview on show; the key is used up.
    [Fact]
    public void Shift_Enter_adds_and_starts_Claude_from_anywhere_in_the_window() => StaThread.Run(() =>
    {
        var background = new List<Guid>();
        using var t = Build(startClaude: _ => { }, startClaudeInBackground: background.Add);
        t.Controller.Show();

        var window = OpenNewTask(t);
        window.TitleBox.Text = "From the title";
        Assert.Same(window.TitleBox, FocusManager.GetFocusedElement(window));
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Null(t.Controller.AddTaskWindowShown);

        window = OpenNewTask(t);
        window.TitleBox.Text = "From the description";
        window.DescriptionBox.Text = "with words";
        window.DescriptionBox.Focus();
        Assert.Same(window.DescriptionBox, FocusManager.GetFocusedElement(window));
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal("with words", t.Tasks.Board.Tasks.Single(x => x.Title == "From the description").Description);

        window = OpenNewTask(t);
        window.TitleBox.Text = "From the preview";
        window.ShowPreview(true);
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        Assert.Equal(["From the title", "From the description", "From the preview"],
            background.Select(id => t.Tasks.Board.Tasks.Single(x => x.Id == id).Title));
        Assert.Equal(3, t.Tasks.Board.Tasks.Count);
    });

    // Without a way to start Claude, Shift+Enter adds a note.
    [Fact]
    public void Shift_Enter_adds_a_note_where_Claude_cannot_start() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.TitleBox.Text = "Only a note";
        window.DescriptionBox.Focus();
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        Assert.Equal("Only a note", t.Tasks.Board.Tasks.Single().Title);
        Assert.Null(t.Controller.AddTaskWindowShown);
    });

    // Enter in the description is the box's own new line (Press leaves it alone and adds nothing), and so are its repeats;
    // Ctrl+Enter and Ctrl+Shift+Enter are not used. The line break is the box's (AcceptsReturn, its EnterParagraphBreak command,
    // run here without the key).
    [Fact]
    public void Enter_in_the_description_is_a_new_line_and_the_Ctrl_keys_are_not_used() => StaThread.Run(() =>
    {
        using var t = Build(startClaude: _ => { });
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.TitleBox.Text = "A title";
        window.DescriptionBox.Text = "line one";
        window.DescriptionBox.Focus();

        Assert.False(window.Press(Key.Enter, ModifierKeys.None));
        Assert.False(window.Press(Key.Enter, ModifierKeys.None, repeat: true));
        Assert.False(window.Press(Key.Enter, ModifierKeys.Control));
        Assert.False(window.Press(Key.Enter, ModifierKeys.Control, repeat: true));
        Assert.False(window.Press(Key.Enter, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.False(window.Press(Key.Enter, ModifierKeys.Control | ModifierKeys.Shift, repeat: true));
        Assert.Empty(t.Tasks.Board.Tasks);
        Assert.NotNull(t.Controller.AddTaskWindowShown);
        Assert.Null(window.Problem);
        Assert.Equal("line one", window.DescriptionBox.Text);

        Assert.True(window.DescriptionBox.AcceptsReturn);
        window.DescriptionBox.CaretIndex = window.DescriptionBox.Text.Length;
        System.Windows.Documents.EditingCommands.EnterParagraphBreak.Execute(null, window.DescriptionBox);
        Assert.Equal("line one" + Environment.NewLine, window.DescriptionBox.Text);
    });

    // A held Enter: the Enter that moves from the title to the description is followed by repeats that type nothing; a fresh
    // Enter in the description, and its repeats, are the box's line breaks. A held Shift+Enter adds once.
    [Fact]
    public void A_held_Enter_moves_once_and_a_held_Shift_Enter_adds_once() => StaThread.Run(() =>
    {
        var background = new List<Guid>();
        using var t = Build(startClaude: _ => { }, startClaudeInBackground: background.Add);
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.TitleBox.Text = "Held";

        Assert.True(window.Press(Key.Enter, ModifierKeys.None));
        Assert.Same(window.DescriptionBox, FocusManager.GetFocusedElement(window));
        Assert.True(window.Press(Key.Enter, ModifierKeys.None, repeat: true));
        Assert.True(window.Press(Key.Enter, ModifierKeys.None, repeat: true));
        Assert.Equal("", window.DescriptionBox.Text);
        Assert.Empty(t.Tasks.Board.Tasks);

        // A fresh Enter in the description, then its repeats: the box's.
        Assert.False(window.Press(Key.Enter, ModifierKeys.None));
        Assert.False(window.Press(Key.Enter, ModifierKeys.None, repeat: true));

        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift, repeat: true));
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift, repeat: true));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal("Held", t.Tasks.Board.Tasks.Single().Title);
        Assert.Single(background);
    });

    // A repeat of Shift+Enter with nothing to add changes nothing either: the first press says what is missing.
    [Fact]
    public void Shift_Enter_with_nothing_to_add_asks_for_a_title() => StaThread.Run(() =>
    {
        using var t = Build(startClaude: _ => { });
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.DescriptionBox.Text = "words but no title";
        window.DescriptionBox.Focus();
        Assert.Null(window.Problem);

        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        Assert.Equal("Write a title first.", window.Problem);
        Assert.Same(window.TitleBox, FocusManager.GetFocusedElement(window));
        Assert.Equal("words but no title", window.DescriptionBox.Text);
        Assert.Empty(t.Tasks.Board.Tasks);
        Assert.NotNull(t.Controller.AddTaskWindowShown);

        window.TitleBox.Text = "A title";
        Assert.Null(window.Problem);

        // From the title too, and a picture is something to add, which takes the line away as well.
        window.TitleBox.Text = "";
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        Assert.Equal("Write a title first.", window.Problem);
        window.PastePictures(BitmapData());
        Assert.Null(window.Problem);
    });

    // The hint line names Shift+Enter: it starts Claude where the panel can start it, and adds a note where it cannot; the
    // tooltips say the same.
    [Fact]
    public void The_hint_and_the_tooltips_name_the_key() => StaThread.Run(() =>
    {
        using var can = Build(startClaude: _ => { });
        can.Controller.Show();
        var window = OpenNewTask(can);
        Assert.Equal("Shift+Enter adds it and starts Claude. Esc closes and keeps what you wrote.", window.HintText.Text);
        Assert.EndsWith("(Shift+Enter)", (string)ButtonNamed(window, AddTaskWindow.AddAndStartClaudeText).ToolTip);
        Assert.Equal("Add the task for you, without starting Claude", (string)ButtonNamed(window, AddTaskWindow.AddAsNoteText).ToolTip);

        using var plain = Build();
        plain.Controller.Show();
        window = OpenNewTask(plain);
        Assert.Equal("Shift+Enter adds it as a note. Esc closes and keeps what you wrote.", window.HintText.Text);
        Assert.EndsWith("(Shift+Enter)", (string)ButtonNamed(window, AddTaskWindow.AddAsNoteText).ToolTip);
    });

    // At the window's smallest width the longer hint wraps onto more lines and the foot's buttons stay inside the window.
    [Fact]
    public void The_hint_wraps_at_the_smallest_width_and_keeps_the_buttons_in() => StaThread.Run(() =>
    {
        using var t = Build(startClaude: _ => { });
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.UpdateLayout();

        var lineHeight = window.HintText.FontSize * 1.4;
        Assert.True(window.HintText.ActualHeight < lineHeight * 4, $"the hint is {window.HintText.ActualHeight} high");
        var note = ButtonNamed(window, AddTaskWindow.AddAsNoteText);
        var main = ButtonNamed(window, AddTaskWindow.AddAndStartClaudeText);
        var inside = new Rect(0, 0, window.ActualWidth, window.ActualHeight);
        foreach (var button in new[] { note, main })
        {
            var box = new Rect(button.TranslatePoint(new Point(0, 0), window), new Size(button.ActualWidth, button.ActualHeight));
            Assert.True(inside.Contains(box), $"{AutomationProperties.GetName(button)} is at {box} in {inside}");
        }
        Assert.True(window.HintText.TranslatePoint(new Point(0, window.HintText.ActualHeight), window).Y
            <= main.TranslatePoint(new Point(0, 0), window).Y, "the hint ends above the buttons");

        // The card's foot: "Add picture…", the microphone and the Write | Preview switch, inside and not overlapping.
        var picture = ButtonNamed(window, AddTaskWindow.AddPictureText);
        var mic = ButtonNamed(window, AddTaskWindow.SpeakText);
        var write = ButtonNamed(window, AddTaskWindow.WriteText);
        Rect At(FrameworkElement e) => new(e.TranslatePoint(new Point(0, 0), window), new Size(e.ActualWidth, e.ActualHeight));
        foreach (var part in new FrameworkElement[] { picture, mic, window.EditTabs })
            Assert.True(inside.Contains(At(part)), $"{part} is at {At(part)} in {inside}");
        Assert.True(At(picture).Right <= At(mic).Left, "the microphone comes after Add picture…");
        Assert.True(At(mic).Right <= At(write).Left, "the microphone ends before the switch");
    });

    // "Add and start Claude" is the main button, the rightmost: blue and after "Add as a note", which is then the plain grey one.
    // Without a way to start Claude, "Add as a note" takes its place as the main one.
    [Fact]
    public void The_main_button_is_the_rightmost_and_Add_as_a_note_is_main_where_Claude_cannot_start() => StaThread.Run(() =>
    {
        using var can = Build(startClaude: _ => { });
        can.Controller.Show();
        var window = OpenNewTask(can);
        var main = ButtonNamed(window, AddTaskWindow.AddAndStartClaudeText);
        var note = ButtonNamed(window, AddTaskWindow.AddAsNoteText);
        Assert.Equal([note, main], window.AddEnd.Children.OfType<Button>());
        Assert.NotEqual(main.Background, note.Background);

        using var plain = Build();
        plain.Controller.Show();
        window = OpenNewTask(plain);
        var only = Assert.Single(window.AddEnd.Children.OfType<Button>());
        Assert.Equal(AddTaskWindow.AddAsNoteText, AutomationProperties.GetName(only));
        Assert.Equal(main.Background, only.Background);
        Assert.DoesNotContain("starts Claude", window.HintText.Text);
    });

    // A click on a waiting picture's thumbnail opens it from its bytes (task f8325b75); its x only removes.
    [Fact]
    public void A_click_on_a_picture_waiting_in_the_window_opens_it() => StaThread.Run(() =>
    {
        var opened = new List<byte[]>();
        using var t = Build(openPendingImage: opened.Add);
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.PastePictures(BitmapOfWidth(40));
        window.PastePictures(BitmapOfWidth(50));

        Click(WaitingPictures(window).ElementAt(1));
        Assert.Equal([window.WaitingPictures[1].Bytes], opened);

        Click(RemoveButtons(window).First());
        Assert.Single(window.WaitingPictures);
        Assert.Single(opened);
    });

    // VOICE NOTES IN THE WINDOW. A test has no microphone, so a recording is put in waiting (VoiceNote.Waits) and a note
    // under way is the writing state (VoiceNote.WritingForTests); listening itself is tried by hand (the manual script).

    // A recording waiting as the bar's would: a file in the scratch folder standing for the WAV in %TEMP%.
    static PendingRecording WaitingRecording(string root)
    {
        var file = Path.Combine(root, $"{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(file, [1, 2, 3]);
        return new PendingRecording(file, TimeSpan.FromSeconds(3));
    }

    static int VoiceChips(AddTaskWindow window) =>
        Inside(window).OfType<FrameworkElement>().Count(e => Equals(e.Tag, VoicePlayChip.ChipTag));

    // The microphone sits in the card's foot right after "Add picture…", never takes the keyboard, and says its keys.
    [Fact]
    public void The_microphone_sits_after_Add_picture_in_the_cards_foot() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);

        var mic = ButtonNamed(window, AddTaskWindow.SpeakText);
        Assert.Equal([ButtonNamed(window, AddTaskWindow.AddPictureText), mic], window.TabsEnd.Children.OfType<Button>());
        Assert.False(mic.Focusable);
        Assert.Equal(VoiceNote.Tooltip, mic.ToolTip);
        Assert.Equal(TasksWindow.MicTag, mic.Tag);
    });

    // A waiting recording shows as a chip and goes with the task, its line after the pictures', copied under the task; its
    // temp file goes once the task is added. A recording alone is not something to add.
    [Fact]
    public void A_waiting_recording_goes_with_the_task_after_its_pictures() => StaThread.Run(() =>
    {
        var root = ScratchRoot();
        try
        {
            using var t = Build(stateDir: root);
            t.Controller.Show();
            var window = OpenNewTask(t);
            var recording = WaitingRecording(root);
            window.Voice.Waits(recording);
            Assert.Equal(1, VoiceChips(window));
            Assert.False(window.CanAdd);

            window.TitleBox.Text = "Said aloud";
            window.PastePictures(BitmapData());
            Click(ButtonNamed(window, AddTaskWindow.AddAsNoteText));

            var task = t.Tasks.Board.Tasks.Single(x => x.Title == "Said aloud");
            var heard = TaskAudio.Split(task.Description);
            var saved = Assert.Single(heard.Recordings);
            Assert.True(File.Exists(TaskAudio.Resolve(saved.Path, root).Value));
            Assert.Single(TaskImages.Split(heard.Text).Images);
            Assert.True(task.Description.IndexOf("task-images/", StringComparison.Ordinal)
                        < task.Description.IndexOf(TaskAudio.Folder, StringComparison.Ordinal), "the recording's line comes after the picture's");
            Assert.False(File.Exists(recording.File));
            Assert.Empty(window.Voice.Pending);
        }
        finally { Directory.Delete(root, true); }
    });

    // Esc keeps a waiting recording in the draft, alone too, and the next open shows it; Discard drops it and its file.
    [Fact]
    public void Esc_keeps_a_waiting_recording_and_Discard_drops_it() => StaThread.Run(() =>
    {
        var root = ScratchRoot();
        try
        {
            using var t = Build(stateDir: root);
            t.Controller.Show();
            var window = OpenNewTask(t);
            var recording = WaitingRecording(root);
            window.Voice.Waits(recording);

            Assert.True(window.Press(Key.Escape, ModifierKeys.None));
            Assert.Null(t.Controller.AddTaskWindowShown);
            window = OpenNewTask(t);
            Assert.Equal([recording], window.Voice.Pending);
            Assert.Equal(1, VoiceChips(window));
            Assert.True(File.Exists(recording.File));

            Click(ButtonNamed(window, AddTaskWindow.DiscardText));
            Assert.False(File.Exists(recording.File));
            window = OpenNewTask(t);
            Assert.Empty(window.Voice.Pending);
            Assert.Equal(0, VoiceChips(window));
        }
        finally { Directory.Delete(root, true); }
    });

    // While a note is under way nothing is added: Shift+Enter is the note's, and both buttons do nothing. Esc then throws
    // the note away and the window stays open; after that Shift+Enter adds.
    [Fact]
    public void Nothing_is_added_while_a_note_is_under_way() => StaThread.Run(() =>
    {
        var background = new List<Guid>();
        using var t = Build(startClaude: _ => { }, startClaudeInBackground: background.Add);
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.TitleBox.Text = "Spoken";
        window.Voice.WritingForTests();

        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        Click(ButtonNamed(window, AddTaskWindow.AddAsNoteText));
        Click(ButtonNamed(window, AddTaskWindow.AddAndStartClaudeText));
        Assert.Empty(t.Tasks.Board.Tasks);
        Assert.Same(window, t.Controller.AddTaskWindowShown);
        // A pressed add button says why nothing was added.
        Assert.Equal(AddTaskWindow.VoiceBusyText, window.Problem);

        Assert.True(window.Press(Key.Escape, ModifierKeys.None));
        Assert.False(window.Voice.Busy);
        Assert.Null(window.Problem);
        Assert.Same(window, t.Controller.AddTaskWindowShown);

        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal("Spoken", t.Tasks.Board.Tasks.Single().Title);
    });

    // The note follows the box that has the keyboard, the title or the description, but not while a note is under way: its
    // words go where it began.
    [Fact]
    public void The_note_follows_the_box_that_has_the_keyboard() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        Assert.Same(window.TitleBox, window.VoiceBox);

        window.DescriptionBox.Focus();
        Assert.Same(window.DescriptionBox, window.VoiceBox);

        window.Voice.WritingForTests();
        window.TitleBox.Focus();
        Assert.Same(window.DescriptionBox, window.VoiceBox);

        Assert.True(window.Press(Key.Escape, ModifierKeys.None));
        window.DescriptionBox.Focus();
        window.TitleBox.Focus();
        Assert.Same(window.TitleBox, window.VoiceBox);
    });

    // Picks a workspace from the window's chip, by hand.
    static void PickWorkspace(AddTaskWindow window, string name)
    {
        Click(ButtonNamed(window, AddTaskWindow.WorkspaceChipText));
        Click(WorkspaceChipMenu.Chips(window.PlaceMenu!).First(c => AutomationProperties.GetName(c) == name));
    }

    // Claude starts only where the App's rule says it can on the chosen workspace (sessions on, Claude Code there, a
    // folder): elsewhere "Add as a note" is the main and only add button, the hint says so, and Shift+Enter adds a note.
    // Picking a workspace where it can brings "Add and start Claude" back.
    [Fact]
    public void Claude_starts_only_where_it_can_on_the_chosen_workspace() => StaThread.Run(() =>
    {
        var yes = new HashSet<Guid>();
        var asked = new List<Maybe<Guid>>();
        var background = new List<Guid>();
        using var t = Build(startClaude: _ => { }, startClaudeInBackground: background.Add, claudeStartsOn: workspace =>
        {
            asked.Add(workspace);
            return workspace.HasValue && yes.Contains(workspace.Value);
        });
        yes.Add(t.Sparrow);
        t.Controller.Show();

        var window = OpenNewTask(t);
        Assert.Contains(Maybe.From(t.Gepha), asked);
        Assert.False(HasButtonNamed(window, AddTaskWindow.AddAndStartClaudeText));
        Assert.Equal(AddTaskWindow.AddAsNoteText, AutomationProperties.GetName(Assert.Single(window.AddEnd.Children.OfType<Button>())));
        Assert.Equal("Shift+Enter adds it as a note. Esc closes and keeps what you wrote.", window.HintText.Text);
        window.TitleBox.Text = "Buy milk";
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal("Buy milk", t.Tasks.Board.Tasks.Single().Title);
        Assert.Empty(background);

        window = OpenNewTask(t);
        PickWorkspace(window, "Sparrow");
        Assert.True(HasButtonNamed(window, AddTaskWindow.AddAndStartClaudeText));
        Assert.Equal("Shift+Enter adds it and starts Claude. Esc closes and keeps what you wrote.", window.HintText.Text);
        window.TitleBox.Text = "Fix the build";
        Assert.True(window.Press(Key.Enter, ModifierKeys.Shift));
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal([t.Tasks.Board.Tasks.Single(x => x.Title == "Fix the build").Id], background);
    });

    // A refused add says why in the window itself (the panel may be closed), and the line goes at the next edit. Here the
    // waiting recording's file is gone, so the description cannot be written and the task is not added.
    [Fact]
    public void A_refused_add_says_why_in_the_window_until_the_next_edit() => StaThread.Run(() =>
    {
        var root = ScratchRoot();
        try
        {
            using var t = Build(stateDir: root);
            t.Controller.Show();
            var window = OpenNewTask(t);
            window.TitleBox.Text = "Said aloud";
            window.Voice.Waits(new PendingRecording(Path.Combine(root, "gone.wav"), TimeSpan.FromSeconds(2)));
            t.Controller.Hide();

            Assert.False(window.Add(startClaude: false));
            Assert.Empty(t.Tasks.Board.Tasks);
            Assert.StartsWith("The task was not added: The recordings could not be saved", window.Problem);
            Assert.Same(window, t.Controller.AddTaskWindowShown);

            Click(ButtonNamed(window, AddTaskWindow.UrgentText));
            Assert.Null(window.Problem);
        }
        finally { Directory.Delete(root, true); }
    });

    // A paste of several lines into the title: the first line goes into the title at the caret, the rest to the end of
    // the description, after a line break. Nothing is lost. One line is the box's own paste.
    [Fact]
    public void A_paste_of_several_lines_into_the_title_puts_the_rest_in_the_description() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.DescriptionBox.Text = "already here";

        DataObjectPastingEventArgs Paste(string text)
        {
            var args = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, text), false, DataFormats.UnicodeText);
            window.TitleBox.RaiseEvent(args);
            return args;
        }

        Assert.False(Paste("one line").CommandCancelled);
        Assert.True(Paste("Fix the bar\r\nsecond line\nthird line").CommandCancelled);
        Assert.Equal("Fix the bar", window.TitleBox.Text);
        Assert.Equal(window.TitleBox.Text.Length, window.TitleBox.CaretIndex);
        Assert.Equal($"already here{Environment.NewLine}second line{Environment.NewLine}third line", window.DescriptionBox.Text);
    });

    // A workspace that was only the default follows the workspace in front: after Esc at the next open, and when "+ Add"
    // brings the open window forward. One picked by hand stays in both cases (task 701c71a8's rule for the bar's box).
    [Fact]
    public void A_default_workspace_follows_the_one_in_front_and_a_picked_one_stays() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();

        var window = OpenNewTask(t);
        Assert.Equal(t.Gepha, window.Target!.Workspace.Value);
        window.TitleBox.Text = "Draft";
        Assert.True(window.Press(Key.Escape, ModifierKeys.None));
        SwitchTo(t, t.Sparrow);
        window = OpenNewTask(t);
        Assert.Equal("Draft", window.TitleBox.Text);
        Assert.Equal(t.Sparrow, window.Target!.Workspace.Value);

        // Brought forward while open: the default follows too.
        SwitchTo(t, t.Gepha);
        Assert.Same(window, OpenNewTask(t));
        Assert.Equal(t.Gepha, window.Target!.Workspace.Value);

        // Picked by hand: it stays, open and through Esc.
        PickWorkspace(window, "Sparrow");
        Assert.True(window.TargetPicked);
        Assert.Same(window, OpenNewTask(t));
        Assert.Equal(t.Sparrow, window.Target!.Workspace.Value);
        Assert.True(window.Press(Key.Escape, ModifierKeys.None));
        window = OpenNewTask(t);
        Assert.Equal(t.Sparrow, window.Target!.Workspace.Value);
    });

    // The chip's menu lists the workspaces as they are when it opens, and an add to a workspace removed meanwhile is
    // refused with a line in the window.
    [Fact]
    public void The_workspace_menu_is_fresh_and_an_add_to_a_removed_workspace_is_refused() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        var sparrow = t.Sparrow;
        Assert.True(t.Harness.Manager.RenameWorkspace(sparrow, "Sparrow two").IsSuccess);
        PickWorkspace(window, "Sparrow two");
        Assert.Equal("Sparrow two", window.Target!.Name);

        Assert.True(t.Harness.Manager.RemoveWorkspace(sparrow).IsSuccess);
        window.TitleBox.Text = "Lost";
        Assert.False(window.Add(startClaude: false));
        Assert.Empty(t.Tasks.Board.Tasks);
        Assert.Equal("The workspace Sparrow two is gone. Pick another one.", window.Problem);
    });

    // The window's own key hook: a real key event reaches Press through PreviewKeyDown and comes back handled when used.
    [Fact]
    public void A_used_key_comes_back_handled_through_the_windows_key_hook() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.TitleBox.Text = "Kept";

        var esc = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        window.TitleBox.RaiseEvent(esc);
        Assert.True(esc.Handled);
        Assert.Null(t.Controller.AddTaskWindowShown);
    });

    // An add from the window while the panel is closed leaves the panel's selection alone: nothing there to show it in.
    [Fact]
    public void An_add_while_the_panel_is_closed_leaves_its_selection_alone() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        var earlier = t.Tasks.AddNote("Pay rent", t.Gepha).Value.Id;
        t.Controller.Show();
        t.Controller.Pick(earlier);
        t.Window.SearchBox.Text = "rent";
        var window = OpenNewTask(t);
        t.Controller.Hide();

        window.TitleBox.Text = "Call the bank";
        Assert.True(window.Add(startClaude: false));
        Assert.Contains(t.Tasks.Board.Tasks, x => x.Title == "Call the bank");
        Assert.Equal(earlier, selection.Current.Value);
        Assert.Equal("rent", t.Window.SearchBox.Text);
    });

    // The Preview is drawn again when the description changes while it is on show: a voice note's words, a paste.
    [Fact]
    public void The_preview_follows_the_description_while_it_is_on_show() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.DescriptionBox.Text = "first words";
        window.ShowPreview(true);
        string Drawn() => new System.Windows.Documents.TextRange(window.PreviewBox.Document.ContentStart, window.PreviewBox.Document.ContentEnd).Text;
        Assert.Contains("first words", Drawn());

        window.DescriptionBox.Text = "first words and the spoken rest";
        Assert.True(window.Previewing);
        Assert.Contains("the spoken rest", Drawn());
    });

    // "A voice note is still under way" stays while the note is busy, even through a swallowed Enter, and goes when the
    // note ends with no text change (nothing heard, an error, its own button), here a reset.
    [Fact]
    public void The_busy_line_goes_when_the_note_ends_however_it_ends() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.TitleBox.Text = "Spoken";
        window.Voice.WritingForTests();
        Click(ButtonNamed(window, AddTaskWindow.AddAsNoteText));
        Assert.Equal(AddTaskWindow.VoiceBusyText, window.Problem);

        Assert.True(window.Press(Key.Enter, ModifierKeys.None));
        Assert.Equal(AddTaskWindow.VoiceBusyText, window.Problem);

        window.Voice.Reset();
        Assert.Null(window.Problem);
    });

    // A close while the words are being made keeps the note bound to the box it began in: at the next open, the
    // description, not the title.
    [Fact]
    public void A_reopen_binds_the_drafts_note_to_the_box_it_began_in() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.DescriptionBox.Focus();
        Assert.Same(window.DescriptionBox, window.VoiceBox);
        window.Voice.WritingForTests();
        window.Close();

        window = OpenNewTask(t);
        Assert.True(window.Voice.Busy);
        Assert.Same(window.DescriptionBox, window.VoiceBox);
        window.TitleBox.Focus();
        Assert.Same(window.DescriptionBox, window.VoiceBox);
        window.Voice.Reset();
    });

    // A close while the microphone is still opening closes it: nothing can start listening after the window is gone.
    // Words still being made are kept for the draft.
    [Fact]
    public void A_close_ends_a_note_still_opening_and_keeps_one_being_written() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        var opening = window.Voice;
        opening.StartingForTests();
        window.Close();
        Assert.False(opening.Busy);

        window = OpenNewTask(t);
        var writing = window.Voice;
        writing.WritingForTests();
        window.Close();
        Assert.True(writing.Busy);
        Assert.Same(writing, OpenNewTask(t).Voice);
        writing.Reset();
    });

    // Claude can stop being able to start on the workspace while the window is open (sessions turned off): the add judges
    // again and adds a note.
    [Fact]
    public void An_add_where_Claude_can_no_longer_start_is_a_note() => StaThread.Run(() =>
    {
        var can = true;
        var background = new List<Guid>();
        using var t = Build(startClaude: _ => { }, startClaudeInBackground: background.Add, claudeStartsOn: _ => can);
        t.Controller.Show();
        var window = OpenNewTask(t);
        var start = ButtonNamed(window, AddTaskWindow.AddAndStartClaudeText);
        window.TitleBox.Text = "Late change";
        can = false;

        Click(start);
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal("Late change", t.Tasks.Board.Tasks.Single().Title);
        Assert.Empty(background);
    });

    // An Esc that takes the voice line's message away is used up; the next Esc closes the window.
    [Fact]
    public void Esc_on_a_voice_message_clears_it_and_the_next_Esc_closes() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Controller.Show();
        var window = OpenNewTask(t);
        window.Voice.Tell("No words were heard.");
        Assert.True(window.Voice.Says);

        Assert.True(window.Press(Key.Escape, ModifierKeys.None));
        Assert.False(window.Voice.Says);
        Assert.Same(window, t.Controller.AddTaskWindowShown);

        Assert.True(window.Press(Key.Escape, ModifierKeys.None));
        Assert.Null(t.Controller.AddTaskWindowShown);
    });
}
